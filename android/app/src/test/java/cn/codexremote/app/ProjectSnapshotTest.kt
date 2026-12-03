package cn.codexremote.app

import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import org.json.JSONArray
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test

class ProjectSnapshotTest {
    @Test fun latePageCannotOverwriteANewerRefreshForTheSameComputer() = runBlocking {
        val refreshes = ProjectIndexRefreshes()
        val writes = mutableListOf<String>()
        val old = refreshes.begin("pc")
        val other = refreshes.begin("other")
        val allowOldPageToFinish = CompletableDeferred<Unit>()
        val late = launch {
            allowOldPageToFinish.await()
            refreshes.writeIfCurrent("pc", old) { writes += "late partial page" }
        }
        val current = refreshes.begin("pc")
        refreshes.writeIfCurrent("pc", current) { writes += "new complete index" }
        allowOldPageToFinish.complete(Unit)
        late.join()
        refreshes.writeIfCurrent("other", other) { writes += "other computer" }
        refreshes.forget("pc")
        refreshes.begin("pc")
        refreshes.writeIfCurrent("pc", current) { writes += "removed computer" }
        assertEquals(listOf("new complete index", "other computer"), writes)
    }

    @Test fun keepsRecentNavigationWithoutRestoringLiveState() {
        val rows = (1..220).map { n -> JSONObject().put("id", "$n").put("title", "会话 $n")
            .put("summary", "private body").put("status", "active").put("cwd", "private path")
            .put("projectId", "p").put("updatedAt", n) }
        val saved = ProjectIndex(mapOf("id/p" to "演示项目"), rows, instance = "bridge").snapshot()
        val index = restoreIndex(saved)
        assertEquals("演示项目", index.names["id/p"])
        assertEquals(200, index.threads.size)
        assertEquals("220", index.threads.first().getString("id"))
        assertFalse(saved.contains("private"))
        assertFalse(index.threads.first().has("status"))
        assertEquals("", index.instance)
    }

    @Test fun firstPageCanBeRestoredWhileNamesAndOlderHistoryArePending() = runBlocking {
        fun row(id: String, title: String) = JSONObject().put("id", id).put("title", title).put("projectId", "p")
        val cached = ProjectIndex(mapOf("id/p" to "以前的项目名"), listOf(
            row("recent", "旧标题"), row("removed", "已归档").put("status", "active")
        ), instance = "prior", loadedAt = 90, revision = 1)
        val nextPage = CompletableDeferred<JSONObject>()
        val names = CompletableDeferred<Map<String, String>>()
        val namesRequested = CompletableDeferred<Unit>()
        val partial = CompletableDeferred<ProjectIndex>()
        val allRows = CompletableDeferred<ProjectIndex>()
        val updates = mutableListOf<ProjectIndex>()
        val refresh = launch {
            refreshProjectIndex(cached, "bridge", 2, { 100L },
                historyPage = { cursor ->
                    if (cursor.isEmpty()) JSONObject().put("threads", JSONArray().put(row("recent", "新标题"))).put("nextCursor", "older")
                    else { assertEquals("older", cursor); nextPage.await() }
                },
                projectNames = { namesRequested.complete(Unit); names.await() }
            ) { index ->
                updates += index
                if (index.loading) partial.complete(index) else allRows.complete(index)
            }
        }
        withTimeout(3000) {
            namesRequested.await()
            val first = partial.await()
            assertEquals(-1, first.revision)
            assertEquals(0L, first.loadedAt)
            assertEquals("", first.instance)
            assertFalse(first.threads.last().has("status"))
            val restored = restoreIndex(first.snapshot())
            assertEquals(listOf("新标题", "已归档"), restored.threads.map { it.getString("title") })
            assertEquals(cached.names, restored.names)
            nextPage.complete(JSONObject().put("threads", JSONArray().put(row("older", "较早会话"))))
            assertEquals(listOf("recent", "older"), allRows.await().threads.map { it.getString("id") })
            names.complete(mapOf("id/p" to "当前项目名"))
            refresh.join()
        }
        val last = updates.last()
        assertEquals("当前项目名", last.names["id/p"])
        assertEquals("bridge", last.instance)
        assertEquals(2, last.revision)
        assertEquals(100L, last.loadedAt)
    }

    @Test fun aRepeatedCursorKeepsThePartialNavigationAndDoesNotMarkItFresh() = runBlocking {
        val updates = mutableListOf<ProjectIndex>()
        val cached = ProjectIndex(names = mapOf("id/p" to "原名"))
        val result = runCatching {
            refreshProjectIndex(cached, "bridge", 1, { 100L },
                historyPage = { JSONObject().put("threads", JSONArray().put(JSONObject().put("id", "entry"))).put("nextCursor", "repeated") },
                projectNames = { error("项目名称暂不可用") },
                publish = { updates += it }
            )
        }
        assertEquals("电脑返回了重复的历史页", result.exceptionOrNull()?.message)
        val saved = updates.single()
        assertEquals(cached.names, saved.names)
        assertEquals("entry", restoreIndex(saved.snapshot()).threads.single().getString("id"))
        assertEquals(-1, saved.revision)
    }
}
