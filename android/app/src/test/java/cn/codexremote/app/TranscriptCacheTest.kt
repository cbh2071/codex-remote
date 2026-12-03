package cn.codexremote.app

import org.json.JSONArray
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder

class TranscriptCacheTest {
    @get:Rule val temp = TemporaryFolder()
    private val host = Host("host-a", "", "", "pin-a", "", "")
    private val key = ThreadKey(host.id, "shared-thread")
    private fun view(text: String, key: ThreadKey = this.key) = JSONObject()
        .put("instanceId", "instance-a").put("threadId", key.threadId).put("activeTurnId", "old-turn")
        .put("requests", JSONArray().put("old-request")).put("live", true)
        .put("messages", JSONArray().put(JSONObject().put("id", "row").put("kind", "agentMessage").put("text", text)))

    @Test fun reopensOnlyTheMatchingTrustAndReplacesOldText() {
        fun open() = TranscriptCache(temp.root, { it }, { it })
        val other = host.copy(id = "host-b")
        val otherKey = key.copy(hostId = other.id)
        open().save(host, key, view("old"))
        open().save(other, otherKey, view("other", otherKey))
        assertNull(open().read(host.copy(fingerprint = "new-pin"), key))
        open().save(host, key, view("new"))
        val cached = open().read(host, key)!!
        assertEquals("new", cached.getJSONArray("messages").getJSONObject(0).getString("text"))
        assertTrue(cached.getBoolean(HISTORY_SYNC_PENDING))
        assertFalse(cached.getBoolean("live"))
        assertFalse(cached.has("requests"))
        assertFalse(cached.has("activeTurnId"))
        open().removeHost(host.id)
        assertNull(open().read(host, key))
        assertNotNull(open().read(other, otherKey))
    }

    @Test fun keepsTheRecentTailWithinBudgetAndOmitsExecutionOutput() {
        val data = view("old")
        val messages = data.getJSONArray("messages")
        repeat(32) { n -> messages.put(JSONObject().put("kind", "agentMessage").put("id", "$n").put("text", "字".repeat(64_010))) }
        messages.put(JSONObject().put("kind", "commandExecution").put("output", "private tool output"))
        messages.put(JSONObject().put("kind", "userMessage").put("id", "last").put("images", JSONArray().put("image-data")))
        val cached = transcriptSnapshot(host, key, data)
        assertTrue(cached.toString().toByteArray().size <= 1024 * 1024)
        assertTrue(cached.getBoolean("hasOlder"))
        val rows = cached.getJSONArray("messages").objects()
        assertEquals("last", rows.last().getString("id"))
        assertEquals("31", rows[rows.lastIndex - 1].getString("id"))
        assertTrue(rows.none { it.has("images") || it.optString("kind") == "commandExecution" })
    }

    @Test fun evictsLeastRecentlyUsedAndRetainsPreviousFileWhenEncryptionFails() {
        var failing = false
        val cache = TranscriptCache(temp.root, { check(!failing); it }, { it }, maxChats = 2)
        fun save(id: String) = cache.save(host, key.copy(threadId = id), view(id, key.copy(threadId = id)))
        save("one")
        temp.root.listFiles()!!.single().setLastModified(1L)
        save("two")
        save("three")
        assertNull(cache.read(host, key.copy(threadId = "one")))
        val two = key.copy(threadId = "two")
        failing = true
        assertTrue(runCatching { cache.save(host, two, view("new", two)) }.isFailure)
        assertEquals("two", cache.read(host, two)!!.getJSONArray("messages").getJSONObject(0).getString("text"))
        assertEquals(2, temp.root.listFiles()!!.size)
    }
}
