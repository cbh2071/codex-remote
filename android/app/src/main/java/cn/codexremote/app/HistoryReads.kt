package cn.codexremote.app

import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.Deferred
import kotlinx.coroutines.async
import org.json.JSONObject

internal class HistoryReads(
    private val scope: CoroutineScope,
    private val read: suspend (ThreadKey, Boolean) -> Unit
) {
    private class Batch(var fresh: Boolean) {
        var started = false
        lateinit var result: Deferred<Unit>
    }

    private val latest = mutableMapOf<ThreadKey, Batch>()

    fun request(key: ThreadKey, fresh: Boolean = false) { schedule(key, fresh) }
    suspend fun awaitRead(key: ThreadKey, fresh: Boolean = false) = schedule(key, fresh).await()

    @Synchronized
    private fun schedule(key: ThreadKey, fresh: Boolean): Deferred<Unit> {
        val previous = latest[key]
        if (previous != null && !previous.started && previous.result.isActive) {
            previous.fresh = previous.fresh || fresh
            return previous.result
        }

        // An event arriving during a read must observe a snapshot taken after that event.
        val batch = Batch(fresh)
        batch.result = scope.async(start = CoroutineStart.LAZY) {
            previous?.result?.join()
            val force = synchronized(this@HistoryReads) {
                batch.started = true
                batch.fresh
            }
            read(key, force)
        }
        latest[key] = batch
        batch.result.invokeOnCompletion {
            synchronized(this@HistoryReads) { if (latest[key] === batch) latest.remove(key) }
        }
        batch.result.start()
        return batch.result
    }
}

internal const val HISTORY_SYNC_PENDING = "localSyncPending"

internal fun JSONObject.pendingHistory(): JSONObject =
    if (optBoolean(HISTORY_SYNC_PENDING)) this
    else JSONObject(this, keys().asSequence().toList().toTypedArray()).put(HISTORY_SYNC_PENDING, true)

internal fun historiesToRevalidate(
    histories: Map<ThreadKey, JSONObject>, hostId: String, instance: String
): Map<ThreadKey, JSONObject> = buildMap(histories.size) {
    for ((key, view) in histories) {
        when {
            key.hostId != hostId -> put(key, view)
            view.optString("instanceId") != instance -> continue
            else -> put(key, view.pendingHistory())
        }
    }
}
