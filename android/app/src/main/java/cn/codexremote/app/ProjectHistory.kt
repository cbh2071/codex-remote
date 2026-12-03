package cn.codexremote.app

import androidx.compose.runtime.*
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.async
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.withContext
import org.json.JSONArray
import org.json.JSONObject

internal data class ProjectIndex(
    val names: Map<String, String> = emptyMap(),
    val threads: List<JSONObject> = emptyList(),
    val loading: Boolean = false,
    val error: String = "",
    val instance: String = "",
    val loadedAt: Long = 0,
    val revision: Int = -1
)

internal class ProjectIndexRefreshes {
    class Token
    private val current = mutableMapOf<String, Token>()

    @Synchronized fun begin(hostId: String) = Token().also { current[hostId] = it }
    @Synchronized fun writeIfCurrent(hostId: String, token: Token, write: () -> Unit) {
        if (current[hostId] === token) write()
    }
    @Synchronized fun forget(hostId: String) { current.remove(hostId) }
}

// Cold starts need navigation metadata only. Never retain message bodies or action state here.
private fun JSONObject.navigationRow(): JSONObject {
    val row = JSONObject().put("id", getString("id")).put("title", optString("title").take(200))
        .put("updatedAt", optLong("updatedAt"))
    optString("projectId").takeIf { it.isNotBlank() && it != "null" }?.let { row.put("projectId", it) }
    return row
}

internal fun ProjectIndex.snapshot(): String {
    val rows = JSONArray()
    val projects = JSONObject()
    for (thread in threads.sortedByDescending { it.optLong("updatedAt") }.take(200)) {
        val row = thread.navigationRow()
        val project = threadProject(row)
        names[project]?.let { projects.put(project, it.take(200)) }
        rows.put(row)
    }
    return JSONObject().put("names", projects).put("rows", rows).toString()
}

internal fun restoreIndex(snapshot: String): ProjectIndex {
    val data = JSONObject(snapshot)
    val names = data.getJSONObject("names")
    return ProjectIndex(names.keys().asSequence().associateWith { names.getString(it) }, data.getJSONArray("rows").objects())
}

internal suspend fun refreshProjectIndex(
    cached: ProjectIndex,
    instance: String,
    revision: Int,
    elapsedTime: () -> Long,
    historyPage: suspend (String) -> JSONObject,
    projectNames: suspend () -> Map<String, String>,
    publish: suspend (ProjectIndex) -> Unit
) = coroutineScope {
    val firstPage = async(start = CoroutineStart.UNDISPATCHED) { historyPage("") }
    val names = async {
        try { projectNames() }
        catch (e: CancellationException) { throw e }
        catch (_: Exception) { cached.names }
    }
    val rows = linkedMapOf<String, JSONObject>()
    val seen = mutableSetOf<String>()
    var cursor = ""
    do {
        check(seen.add(cursor)) { "电脑返回了重复的历史页" }
        val first = cursor.isEmpty()
        val page = if (first) firstPage.await() else historyPage(cursor)
        for (thread in page.getJSONArray("threads").objects()) rows[thread.getString("id")] = thread
        cursor = if (page.isNull("nextCursor")) "" else page.getString("nextCursor")
        if (first && cursor.isNotEmpty()) {
            val remaining = cached.threads.filterNot { rows.containsKey(it.getString("id")) }.map { it.navigationRow() }
            val knownNames = if (names.isCompleted) names.await() else cached.names
            publish(ProjectIndex(knownNames, rows.values + remaining, loading = true))
        }
    } while (cursor.isNotEmpty())

    val threads = rows.values.toList()
    if (!names.isCompleted) publish(ProjectIndex(cached.names, threads))
    publish(ProjectIndex(names.await(), threads, instance = instance, loadedAt = elapsedTime(), revision = revision))
}

@Composable
internal fun projectIndex(repo: Repository, host: HostState, retry: Int): ProjectIndex {
    val foreground by repo.inForeground.collectAsState()
    var index by remember(host.host.id, host.host.fingerprint) { mutableStateOf(repo.cachedIndex(host.host.id)) }
    LaunchedEffect(host.host.id, host.host.fingerprint, host.instance, host.online, retry, foreground) {
        if (!foreground || !host.online) { index = index.copy(loading = false); return@LaunchedEffect }
        val refresh = repo.beginIndexRefresh(host.host.id)
        val cached = repo.cachedIndex(host.host.id)
        if (cached.instance == host.instance && cached.revision == retry &&
            android.os.SystemClock.elapsedRealtime() - cached.loadedAt < 30_000) {
            index = cached
            return@LaunchedEffect
        }
        index = index.copy(loading = true, error = "")
        try {
            refreshProjectIndex(cached, host.instance, retry, android.os.SystemClock::elapsedRealtime,
                historyPage = { cursor -> repo.historyPage(host.host.id, host.instance, cursor) },
                projectNames = {
                    val catalog = repo.projects(host.host.id)
                    check(catalog.instanceId == host.instance) { "电脑连接已变化" }
                    catalog.projects.associate { "id/${it.getString("id")}" to it.getString("name") }
                }
            ) { update ->
                val current = repo.states.value[host.host.id]
                if (current?.host?.fingerprint != host.host.fingerprint || current.instance != host.instance)
                    throw CancellationException("电脑连接已变化")
                index = update
                // Keep the first visible page when the user immediately opens a chat.
                withContext(NonCancellable + Dispatchers.IO) { repo.saveIndex(host, update, refresh) }
            }
        } catch (e: CancellationException) { throw e }
        catch (e: Exception) { index = index.copy(loading = false, error = e.message ?: "读取历史失败") }
    }
    return index
}
