package cn.codexremote.app

import org.json.JSONArray
import org.json.JSONObject
import java.io.File
import java.nio.file.Files
import java.nio.file.StandardCopyOption
import java.security.MessageDigest
import java.util.UUID

internal const val CACHED_TRANSCRIPT = "localCachedTranscript"
private const val SNAPSHOT_BYTES = 1024 * 1024

// Persist readable messages only. Live requests, attachments and control state belong to the bridge.
internal fun transcriptSnapshot(host: Host, key: ThreadKey, view: JSONObject): JSONObject {
    val result = JSONObject().put("hostId", host.id).put("fingerprint", host.fingerprint)
        .put("threadId", key.threadId).put("instanceId", view.getString("instanceId"))
        .put("title", view.optString("title").take(512)).put("live", false)
        .put(HISTORY_SYNC_PENDING, true).put(CACHED_TRANSCRIPT, true)
    var remaining = SNAPSHOT_BYTES - result.toString().toByteArray().size - 128
    val messages = view.getJSONArray("messages")
    val recent = ArrayDeque<JSONObject>()
    var hasOlder = view.optBoolean("hasOlder")
    for (i in messages.length() - 1 downTo 0) {
        val item = messages.optJSONObject(i) ?: continue
        val kind = item.optString("kind")
        if (!isConversation(kind)) continue
        val text = item.optString("text").ifBlank {
            if ((item.optJSONArray("images")?.length() ?: 0) > 0) "［图片］" else ""
        }
        if (text.isEmpty()) continue
        val snippet = if (text.length <= 64_000) text else text.take(64_000) + "\n…（联网后可查看完整消息）"
        val row = JSONObject().put("id", item.optString("id").take(256)).put("kind", kind).put("text", snippet)
        val bytes = row.toString().toByteArray().size + 1
        if (bytes > remaining) { hasOlder = true; break }
        recent.addFirst(row)
        remaining -= bytes
    }
    return result.put("hasOlder", hasOlder).put("messages", JSONArray(recent.toList()))
}

// All calls run on one background worker, in the same order that the repository accepted them.
internal class TranscriptCache(
    private val directory: File, private val encrypt: (ByteArray) -> ByteArray,
    private val decrypt: (ByteArray) -> ByteArray, private val maxChats: Int = 32
) {
    private fun tag(value: String) = UUID.nameUUIDFromBytes(value.toByteArray()).toString()
    private fun prefix(id: String) = "${tag(id)}_"
    private fun file(host: Host, key: ThreadKey) =
        File(directory, "${prefix(key.hostId)}${tag(host.fingerprint + "/" + key.threadId)}.chat")
    private val digests = mutableMapOf<String, ByteArray>()

    fun read(host: Host, key: ThreadKey): JSONObject? {
        val file = file(host, key)
        if (!file.isFile || file.length() !in 1L..(SNAPSHOT_BYTES + 28L)) return null
        val json = JSONObject(decrypt(file.readBytes()).toString(Charsets.UTF_8))
        require(json.getString("hostId") == key.hostId && json.getString("fingerprint") == host.fingerprint &&
            json.getString("threadId") == key.threadId && json.getBoolean(CACHED_TRANSCRIPT) && json.getBoolean(HISTORY_SYNC_PENDING))
        file.setLastModified(System.currentTimeMillis())
        return json
    }

    fun save(host: Host, key: ThreadKey, view: JSONObject) {
        val target = file(host, key)
        val bytes = transcriptSnapshot(host, key, view).toString().toByteArray()
        require(bytes.size <= SNAPSHOT_BYTES)
        val digest = MessageDigest.getInstance("SHA-256").digest(bytes)
        if (target.isFile && digests[target.name]?.contentEquals(digest) == true) {
            target.setLastModified(System.currentTimeMillis())
            return
        }
        directory.mkdirs()
        val temp = File(directory, "writing.tmp")
        try {
            temp.writeBytes(encrypt(bytes))
            Files.move(temp.toPath(), target.toPath(), StandardCopyOption.ATOMIC_MOVE, StandardCopyOption.REPLACE_EXISTING)
        } finally { temp.delete() }
        digests[target.name] = digest
        directory.listFiles { f -> f.extension == "chat" && f != target }.orEmpty()
            .sortedByDescending { it.lastModified() }.drop(maxChats - 1).forEach { if (it.delete()) digests.remove(it.name) }
    }

    fun removeHost(id: String) {
        val prefix = prefix(id)
        directory.listFiles { f -> f.name.startsWith(prefix) }.orEmpty().forEach { it.delete() }
        digests.keys.removeAll { it.startsWith(prefix) }
    }
}
