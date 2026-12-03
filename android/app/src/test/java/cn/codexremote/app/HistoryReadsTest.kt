package cn.codexremote.app

import kotlinx.coroutines.*
import kotlinx.coroutines.channels.Channel
import org.json.JSONArray
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test

class HistoryReadsTest {
    private val key = ThreadKey("pc", "chat")

    @Test fun burstCoalescesWithOneTrailingFreshSnapshot() = runBlocking {
        val started = Channel<Boolean>(Channel.UNLIMITED)
        val release = Channel<Unit>(Channel.UNLIMITED)
        val reads = HistoryReads(this) { _, fresh -> started.send(fresh); release.receive() }
        val first = async(start = CoroutineStart.UNDISPATCHED) { reads.awaitRead(key) }
        assertFalse(started.receive())
        val afterEvent = async(start = CoroutineStart.UNDISPATCHED) { reads.awaitRead(key) }
        repeat(64) { reads.request(key, fresh = true) }
        release.send(Unit)
        first.await()
        assertTrue(started.receive())
        assertFalse(afterEvent.isCompleted)
        // Even an event during the trailing read needs a subsequent snapshot.
        val last = async(start = CoroutineStart.UNDISPATCHED) { reads.awaitRead(key) }
        release.send(Unit)
        afterEvent.await()
        assertFalse(started.receive())
        release.send(Unit)
        last.await()
        assertTrue(started.tryReceive().isFailure)
    }

    @Test fun cancellationOfAWaiterDoesNotCancelSharedWorkOrBlockAnotherThread() = runBlocking {
        val entered = CompletableDeferred<Unit>()
        val release = CompletableDeferred<Unit>()
        var calls = 0
        val other = ThreadKey("pc", "other")
        val reads = HistoryReads(this) { current, _ ->
            if (current == key && ++calls == 1) {
                entered.complete(Unit)
                release.await()
            }
        }
        val first = async(start = CoroutineStart.UNDISPATCHED) { reads.awaitRead(key) }
        entered.await()
        val trailing = async(start = CoroutineStart.UNDISPATCHED) { reads.awaitRead(key) }
        val waiter = launch(start = CoroutineStart.UNDISPATCHED) { reads.awaitRead(key) }
        waiter.cancelAndJoin()
        assertFalse(trailing.isCancelled)
        reads.awaitRead(other)
        release.complete(Unit)
        first.await()
        trailing.await()
        assertEquals(2, calls)
    }

    @Test fun failedSnapshotStillAllowsThePendingAndNextRead() = runBlocking {
        supervisorScope {
            val entered = CompletableDeferred<Unit>()
            val release = CompletableDeferred<Unit>()
            var count = 0
            val reads = HistoryReads(this) { _, _ ->
                if (++count == 1) {
                    entered.complete(Unit)
                    release.await()
                    error("interrupted connection")
                }
            }
            val first = async(start = CoroutineStart.UNDISPATCHED) { reads.awaitRead(key) }
            entered.await()
            val next = async(start = CoroutineStart.UNDISPATCHED) { reads.awaitRead(key, fresh = true) }
            release.complete(Unit)
            assertTrue(runCatching { first.await() }.isFailure)
            next.await()
            reads.awaitRead(key)
            assertEquals(3, count)
        }
    }

    @Test fun sameInstanceRetainsReadOnlyTranscriptAndDifferentInstanceEvictsIt() {
        val messages = JSONArray().put("visible")
        val view = JSONObject().put("instanceId", "old").put("messages", messages)
        val otherKey = ThreadKey("other-pc", "chat")
        val otherView = JSONObject().put("instanceId", "other")
        val original = mapOf(key to view, otherKey to otherView)
        val same = historiesToRevalidate(original, "pc", "old")
        assertSame(messages, same.getValue(key).getJSONArray("messages"))
        assertTrue(same.getValue(key).optBoolean(HISTORY_SYNC_PENDING))
        assertFalse(view.has(HISTORY_SYNC_PENDING))
        assertSame(otherView, same[otherKey])
        assertSame(same[key], historiesToRevalidate(same, "pc", "old")[key])
        val changed = historiesToRevalidate(same, "pc", "new")
        assertFalse(changed.containsKey(key))
        assertSame(otherView, changed[otherKey])
    }
}
