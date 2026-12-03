package cn.codexremote.app

import android.app.Application
import android.content.Context
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.update
import okhttp3.*
import org.json.JSONArray
import org.json.JSONObject
import java.util.UUID
import java.util.concurrent.ConcurrentHashMap
import kotlin.coroutines.resume

data class HostState(val host: Host, val online: Boolean = false, val instance: String = "", val compatible: Boolean = false, val error: String = "等待连接", val threads: List<JSONObject> = emptyList(), val catalogLoaded: Boolean = false, val catalogError: String? = null)
data class ThreadKey(val hostId: String, val threadId: String)
data class ProjectCatalog(val hostId: String, val instanceId: String, val projects: List<JSONObject>)
data class Notice(val hostId: String, val threadId: String, val title: String, val text: String)
fun shouldNotify(previous: String?, current: String, previousRequests: String, currentRequests: String): Boolean =
    (current == "needsInput" && (previous != "needsInput" || previousRequests != currentRequests)) ||
    (previous in listOf("active", "needsInput") && current in listOf("completed", "failed", "interrupted"))

class RemoteApplication : Application() { lateinit var repository: Repository; override fun onCreate() { super.onCreate(); repository = Repository(this) } }

class Repository(
    private val context: Context,
    private val bridgeGraceMillis: Long = 30_000,
    private val tailnetGraceMillis: Long = 5 * 60_000
) {
    internal val tailnet = EmbeddedTailnet(context)
    private fun hostApi(host: Host) = HostApi(host, if (tailnet.enabled && connectionKind(host.url) == "Tailscale") tailnet.socketFactory(host.url) else null)
    internal suspend fun fetchAppUpdate(progress: (Float) -> Unit): String? {
        return fetchAndroidUpdate(context, progress)
    }
    internal suspend fun toggleTailnet(enabled: Boolean) = withContext(Dispatchers.IO) {
        tailnet.setEnabled(enabled)
        synchronized(this@Repository) {
            for ((id, state) in states.value) if (connectionKind(state.host.url) == "Tailscale") {
                jobs.remove(id)?.cancel()
                apis.remove(id)?.close()
                states.update { all -> all[id]?.let { all + (id to it.copy(online = false, error = "等待连接")) } ?: all }
            }
            reconcile()
        }
    }
    val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    val store = SecureStore(context).apply { remove("github-release-read-token") }
    private val transcriptCache = TranscriptCache(context.cacheDir.resolve("transcripts-v1"), store::encrypt, store::decrypt)
    private companion object {
        val cacheWorker = java.util.concurrent.Executors.newSingleThreadExecutor()
    }
    private fun onCacheWorker(action: () -> Unit) {
        cacheWorker.execute {
            try { action() } catch (e: Exception) {
                android.util.Log.w("TranscriptCache", "Local transcript cache unavailable (${e.javaClass.simpleName})")
            }
        }
    }
    private val appearance = context.getSharedPreferences("appearance", Context.MODE_PRIVATE)
    internal val themeMode = MutableStateFlow(ThemeMode.entries.find { it.name == appearance.getString("theme", null) } ?: ThemeMode.SYSTEM)
    internal fun selectTheme(mode: ThemeMode) {
        appearance.edit().putString("theme", mode.name).apply()
        themeMode.value = mode
    }
    val imageDrafts = ImageDrafts(context, store)
    val states = MutableStateFlow<Map<String, HostState>>(emptyMap())
    val histories = MutableStateFlow<Map<ThreadKey, JSONObject>>(emptyMap())
    val message = MutableStateFlow("")
    val monitoring = MutableStateFlow(false)
    val homeSelection = MutableStateFlow(HomeSelection())
    val unreadCompletions = MutableStateFlow<Map<ThreadKey, String>>(emptyMap())
    private var readCompletions: Map<ThreadKey, String> = emptyMap()
    private val jobs = ConcurrentHashMap<String, Job>()
    private val apis = ConcurrentHashMap<String, HostApi>()
    private val retryWaiters = mutableMapOf<String, CompletableDeferred<Unit>>()
    private val selected = ConcurrentHashMap<ThreadKey, Any>()
    private val signals = ConcurrentHashMap<ThreadKey, JSONObject>()
    private val operationGate = OperationGate()
    private fun ownsApi(id: String, api: HostApi) = apis[id] === api && states.value[id]?.host?.url == api.host.url
    internal val inForeground = MutableStateFlow(false)
    private var idleTimeout: Job? = null
    private var keepBridgeDuringGrace = false
    private val indexes = ConcurrentHashMap<String, ProjectIndex>()
    private val indexRefreshes = ProjectIndexRefreshes()
    private val cursors = ConcurrentHashMap<String, Pair<String, Long>>()
    internal fun cachedIndex(id: String) = indexes[id] ?: ProjectIndex()
    internal fun beginIndexRefresh(id: String) = indexRefreshes.begin(id)
    internal fun saveIndex(host: HostState, index: ProjectIndex, refresh: ProjectIndexRefreshes.Token = beginIndexRefresh(host.host.id)) {
        val snapshot = index.snapshot()
        indexRefreshes.writeIfCurrent(host.host.id, refresh) {
            val current = states.value[host.host.id] ?: return@writeIfCurrent
            if (current.host.fingerprint != host.host.fingerprint || current.instance != host.instance) return@writeIfCurrent
            if (indexes[host.host.id]?.snapshot() != snapshot) store.put("project-index-${host.host.id}", snapshot)
            indexes[host.host.id] = index
        }
    }
    var notify: ((Notice) -> Unit)? = null
    init {
        try {
            states.value = store.hosts().associate { it.id to HostState(it) }
            for (id in states.value.keys) {
                runCatching { restoreIndex(store.get("project-index-$id", "{}")) }.getOrNull()?.let { indexes[id] = it }
            }
            homeSelection.value = HomeSelection.parse(store.get("home-selection", "{}")).let { if (it.hostId.isEmpty() || states.value[it.hostId]?.host?.followed == true) it else it.copy(hostId = "") }
            unreadCompletions.value = completionMarkers(store.get("unread-completions", "[]")).filterKeys { states.value.containsKey(it.hostId) }
            readCompletions = completionMarkers(store.get("read-completions", "[]")).filterKeys { states.value.containsKey(it.hostId) }
        }
        catch (_: Exception) { message.value = "手机安全存储无法解密。为保护信任关系，请清除应用数据后重新配对。" }
    }
    @Synchronized fun foreground(value: Boolean) {
        if (inForeground.value == value) return
        inForeground.value = value
        idleTimeout?.cancel()
        idleTimeout = null
        keepBridgeDuringGrace = false
        if (!value && !monitoring.value) {
            keepBridgeDuringGrace = true
            val timer = scope.launch(start = CoroutineStart.LAZY) {
                delay(bridgeGraceMillis)
                synchronized(this@Repository) {
                    if (idleTimeout !== coroutineContext[Job]) return@launch
                    keepBridgeDuringGrace = false
                    reconcile()
                }
                // Keep an existing Tailscale node warm after unsubscribing from desktop events.
                delay((tailnetGraceMillis - bridgeGraceMillis).coerceAtLeast(0))
                synchronized(this@Repository) {
                    if (idleTimeout === coroutineContext[Job]) {
                        idleTimeout = null
                        reconcile()
                    }
                }
            }
            idleTimeout = timer
            timer.start()
        }
        reconcile()
        if (value) {
            retryWaiters.values.forEach { it.complete(Unit) }
            for (key in selected.keys) revalidateWatch(key)
        }
    }
    @Synchronized fun monitor(value: Boolean) {
        if (monitoring.value == value) return
        monitoring.value = value
        idleTimeout?.cancel()
        idleTimeout = null
        keepBridgeDuringGrace = false
        reconcile()
    }
    @Synchronized private fun reconcile() {
        val active = inForeground.value || monitoring.value
        tailnet.idle = !active && idleTimeout == null
        if (tailnet.idle) scope.launch { tailnet.closeIfIdle() }
        val wanted = states.value.values.filter { it.host.followed && (active || keepBridgeDuringGrace) }.map { it.host.id }.toSet()
        jobs.keys.filter { it !in wanted }.forEach { jobs.remove(it)?.cancel(); apis.remove(it)?.close(); states.update { old -> old[it]?.let { s -> old + (it to s.copy(online = false, error = "等待连接")) } ?: old } }
        wanted.filter { jobs[it]?.isActive != true }.forEach { id -> jobs[id] = scope.launch { connect(id) } }
    }
    private fun save() = store.save(states.value.values.map { it.host })
    @Synchronized fun rename(id: String, value: String) { if (value.isBlank() || value.length > 60) return; states.update { old -> old + (id to old.getValue(id).copy(host = old.getValue(id).host.copy(name = value.trim()))) }; save() }
    @Synchronized fun selectHome(value: HomeSelection) { require(value.hostId.isEmpty() || states.value[value.hostId]?.host?.followed == true); store.put("home-selection", value.json()); homeSelection.value = value }
    @Synchronized fun follow(id: String, value: Boolean) { states.update { old -> old + (id to old.getValue(id).copy(host = old.getValue(id).host.copy(followed = value))) }; if (!value) selectHome(homeSelection.value.without(id)); save(); reconcile() }
    @Synchronized fun remove(id: String) {
        jobs.remove(id)?.cancel(); apis.remove(id)?.close(); states.update { it - id }
        indexRefreshes.forget(id); indexes.remove(id); store.remove("project-index-$id")
        onCacheWorker { transcriptCache.removeHost(id) }
        cursors.remove(id)
        histories.update { all -> all.filterKeys { it.hostId != id } }; selected.keys.removeAll { it.hostId == id }; signals.keys.removeAll { it.hostId == id }; selectHome(homeSelection.value.without(id)); unreadCompletions.update { all -> all.filterKeys { it.hostId != id } }; readCompletions = readCompletions.filterKeys { it.hostId != id }; store.put("read-completions", completionMarkersJson(readCompletions)); saveUnread(); store.put("pending-$id", "{}"); save()
    }
    @Synchronized private fun saveUnread() = store.put("unread-completions", completionMarkersJson(unreadCompletions.value))
    @Synchronized fun markRead(key: ThreadKey, turnId: String) {
        if (turnId.isEmpty() || !states.value.containsKey(key.hostId)) return
        if (readCompletions[key] != turnId) { readCompletions = readCompletions + (key to turnId); store.put("read-completions", completionMarkersJson(readCompletions)) }
        if (unreadCompletions.value[key] == turnId) { unreadCompletions.update { it - key }; saveUnread() }
    }
    @Synchronized private fun completed(key: ThreadKey, turnId: String) { if (states.value.containsKey(key.hostId) && isUnreadCompletion(key, turnId, readCompletions)) { unreadCompletions.update { it + (key to turnId) }; saveUnread() } }
    suspend fun pair(text: String): String = withContext(Dispatchers.IO) {
        val code = PairCode.parse(text)
        val previous = states.value[code.host.id]
        require(previous == null || previous.host.fingerprint == code.host.fingerprint) { "同一电脑的证书已改变。请先在手机移除旧电脑，再重新核对配对。" }
        val api = hostApi(code.host)
        try {
            val body = JSONObject().put("hostId", code.host.id).put("secret", code.secret).put("deviceName", android.os.Build.MODEL.take(70))
            val result = api.request("/api/v1/pair", body, false)
            require(result.getString("hostId") == code.host.id) { "电脑身份不匹配" }
            val host = code.host.copy(token = result.getString("token"), deviceId = result.getString("deviceId"))
            synchronized(this@Repository) { jobs.remove(host.id)?.cancel(); apis.remove(host.id)?.close(); states.update { it + (host.id to HostState(host)) }; save(); reconcile() }
            host.name
        } finally { api.close() }
    }
    internal suspend fun connectPeer(peer: TailnetPeer): String = withContext(Dispatchers.IO) {
        fun verifyPeer() {
            require(tailnetComputers(tailnet.status(peers = true)).any { it.id == peer.id && it.ip == peer.ip }) { "设备列表已变化，请刷新后重新选择" }
        }
        verifyPeer()
        val sockets = tailnet.socketFactory(peer.url)
        val candidate = discoverBridge(peer, sockets)
        operationGate.run(candidate.id) {
            verifyPeer()
            val known = states.value[candidate.id]?.host
            require(known == null || known.fingerprint == candidate.fingerprint) { "电脑证书已变化，请在电脑核对身份" }
            val api = HostApi(known?.copy(url = peer.url) ?: candidate, sockets)
            try {
                val connected = if (known != null) {
                    hostAtVerifiedAddress(known, peer.url, api.request("/api/v1/status")).copy(followed = true)
                } else {
                    val result = api.request("/api/v1/tailnet-pair", JSONObject().put("hostId", candidate.id), false)
                    require(result.getString("hostId") == candidate.id && result.getString("token").matches(Regex("[0-9a-f]{64}")))
                    candidate.copy(name = result.getString("name"), token = result.getString("token"), deviceId = result.getString("deviceId"))
                }
                synchronized(this@Repository) {
                    require(states.value[candidate.id]?.host == known) { "电脑记录已变化，请重新选择" }
                    jobs.remove(connected.id)?.cancel()
                    apis.remove(connected.id)?.close()
                    states.update { it + (connected.id to HostState(connected)) }; save(); reconcile()
                }
                connected.name
            } finally { api.close() }
        }
    }
    suspend fun changeAddress(id: String, value: String) = withContext(Dispatchers.IO) {
        operationGate.run(id) {
            val original = states.value[id]?.host ?: error("电脑已移除")
            val candidate = original.copy(url = connectionAddress(value))
            val api = hostApi(candidate)
            try {
                val verified = hostAtVerifiedAddress(original, candidate.url, api.request("/api/v1/status"))
                synchronized(this@Repository) {
                    val current = states.value[id]?.host ?: error("电脑已移除")
                    require(current.url == original.url && current.fingerprint == original.fingerprint && current.token == original.token) { "配对或地址已变化，请重新打开设置" }
                    // Persist only the verified URL. Pending operations, drafts and trust stay on this host.
                    val next = current.copy(url = verified.url)
                    store.save(states.value.values.map { if (it.host.id == id) next else it.host })
                    jobs.remove(id)?.cancel(); apis.remove(id)?.close()
                    histories.update { all -> all.filterKeys { it.hostId != id } }
                    states.update { all -> all + (id to HostState(next)) }
                    reconcile()
                }
            } finally { api.close() }
        }
    }
    private suspend fun connect(id: String) {
        val owner = currentCoroutineContext()[Job]
        val previousCursor = cursors[id]
        var backoff = 1000L; var disconnectedAt = 0L; var warned = false
        var sequence = previousCursor?.second ?: 0L; var instance = previousCursor?.first.orEmpty()
        while (currentCoroutineContext().isActive && states.value.containsKey(id)) {
            val host = states.value.getValue(id).host
            val api = hostApi(host)
            val retry = CompletableDeferred<Unit>()
            synchronized(this) {
                if (jobs[id] !== owner) { api.close(); return }
                apis.put(id, api)?.close()
            }
            try {
                val status = api.request("/api/v1/status")
                val next = acceptStatus(id, api, status)?.instance ?: throw CancellationException("连接地址已更改")
                if (next != instance) { instance = next; sequence = 0 }
                requestSelected(id)
                refresh(id, api, checkStatus = false); reconcilePending(id, api)
                backoff = 1000; disconnectedAt = 0; warned = false
                suspendCancellableCoroutine<Unit> { continuation ->
                    val socket = api.events(instance, sequence, object : WebSocketListener() {
                        override fun onMessage(webSocket: WebSocket, text: String) = synchronized(this@Repository) {
                            if (!ownsApi(id, api)) return@synchronized
                            try {
                                val source = historySources[id] ?: return@synchronized
                                if (source.api !== api) return@synchronized
                                val event = JSONObject(text); val eventInstance = event.getString("instanceId")
                                require(eventInstance.isNotBlank())
                                if (eventInstance != source.instance) {
                                    // Reauthenticate through the regular retry loop when the bridge restarts.
                                    historySources.remove(id)
                                    histories.update { all -> all.filterKeys { it.hostId != id } }
                                    states.update { old -> old[id]?.let { old + (id to HostState(it.host)) } ?: old }
                                    cursors.remove(id)
                                    instance = ""; sequence = 0
                                    retry.complete(Unit)
                                    webSocket.cancel()
                                    return@synchronized
                                }
                                if (eventInstance != instance || event.optString("type") == "reset") {
                                    instance = eventInstance; sequence = event.optLong("sequence", 0)
                                    replaceHistorySource(id, api, instance)
                                    requestSelected(id)
                                    scope.launch { refresh(id, api) }
                                } else {
                                    sequence = maxOf(sequence, event.optLong("sequence", 0))
                                    when (event.optString("type")) {
                                        "catalog" -> {
                                            val data = event.getJSONObject("data")
                                            val wasOnline = states.value[id]?.online == true
                                            updateCatalog(id, data.optJSONArray("threads") ?: JSONArray())
                                            if (data.has("desktopConnected")) {
                                                val online = data.optBoolean("desktopConnected")
                                                if (online != wasOnline) replaceHistorySource(id, api, source.instance)
                                                states.update { all -> all[id]?.let { all + (id to it.copy(online = online, compatible = data.optBoolean("compatible"), error = data.optString("error"))) } ?: all }
                                            }
                                            if (!wasOnline || data.optBoolean("desktopTools")) requestSelected(id)
                                        }
                                        "catalogInvalidated" -> scope.launch { refresh(id, api) }
                                        "threadUpdated" -> {
                                            val data = event.getJSONObject("data"); val key = ThreadKey(id, data.getString("threadId")); val taskStatus = data.optString("status")
                                            val previous = signals.put(key, data)
                                            if (taskStatus == "completed" && (previous?.optString("status") != "completed" || previous.optString("turnId") != data.optString("turnId"))) completed(key, data.optString("turnId"))
                                            states.update { all -> all[id]?.let { h -> all + (id to h.copy(threads = h.threads.map { t -> if (t.optString("id") == key.threadId) JSONObject(t.toString()).put("status", taskStatus).put("pendingCount", data.optInt("pendingCount")) else t })) } ?: all }
                                            if (monitoring.value && shouldNotify(previous?.optString("status"), taskStatus, previous?.optString("requestIds").orEmpty(), data.optString("requestIds"))) notify?.invoke(Notice(id, key.threadId, host.name, when(taskStatus) { "needsInput" -> "任务需要你处理"; "failed" -> "任务执行失败"; "interrupted" -> "任务已中断"; else -> "任务已完成" }))
                                            if (inForeground.value && selected.containsKey(key)) requestRead(key)
                                        }
                                    }
                                }
                                cursors[id] = instance to sequence
                            } catch (_: Exception) { webSocket.cancel() }
                            Unit
                        }
                        override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) { if (continuation.isActive) continuation.resume(Unit) }
                        override fun onClosed(webSocket: WebSocket, code: Int, reason: String) { if (continuation.isActive) continuation.resume(Unit) }
                        override fun onClosing(webSocket: WebSocket, code: Int, reason: String) { webSocket.close(code, reason); if (continuation.isActive) continuation.resume(Unit) }
                    })
                    continuation.invokeOnCancellation { socket.cancel() }
                }
                throw IllegalStateException("实时连接断开，正在重连")
            } catch (cancel: CancellationException) { throw cancel }
            catch (e: Exception) {
                if (disconnectedAt == 0L) disconnectedAt = System.currentTimeMillis()
                synchronized(this) {
                    if (!ownsApi(id, api)) throw CancellationException("连接地址已更改")
                    retryWaiters[id] = retry
                    states.update { all -> all[id]?.let { all + (id to it.copy(online = false, error = connectionMessage(e, host.url))) } ?: all }
                }
                if (!warned && monitoring.value && System.currentTimeMillis() - disconnectedAt > 60000) { warned = true; notify?.invoke(Notice(id, "", host.name, "持续断连，请检查电脑和当前网络")) }
            } finally {
                synchronized(this) {
                    apis.remove(id, api)
                    if (historySources[id]?.api === api) historySources.remove(id)
                }
                api.close()
            }
            try {
                val wokeEarly = withTimeoutOrNull(backoff + kotlin.random.Random.nextLong(500)) { retry.await() } != null
                backoff = if (wokeEarly) 1000 else (backoff * 2).coerceAtMost(30_000)
            } finally {
                synchronized(this) { retryWaiters.remove(id, retry) }
            }
        }
    }
    private fun updateCatalog(id: String, threads: JSONArray) { states.update { all -> all[id]?.let { all + (id to it.copy(threads = threads.objects(), catalogLoaded = true, catalogError = null)) } ?: all } }
    private class HistorySource(val api: HostApi, val instance: String)
    private val historySources = ConcurrentHashMap<String, HistorySource>()

    private fun replaceHistorySource(id: String, api: HostApi, instance: String): HistorySource {
        val next = HistorySource(api, instance)
        historySources[id] = next
        histories.update { historiesToRevalidate(it, id, instance) }
        return next
    }

    @Synchronized
    private fun acceptStatus(id: String, api: HostApi, status: JSONObject): HistorySource? {
        if (!ownsApi(id, api)) return null
        require(status.getString("hostId") == id) { "电脑身份不匹配" }
        val instance = status.getString("instanceId")
        require(instance.isNotBlank()) { "电脑实例无效" }
        val previous = historySources[id]
        val online = status.optBoolean("desktopConnected")
        val source = if (previous?.api === api && previous.instance == instance && states.value[id]?.online == online) previous
            else replaceHistorySource(id, api, instance)
        states.update { all -> all[id]?.let {
            val base = if (it.instance == instance) it else HostState(it.host)
            all + (id to base.copy(online = online, compatible = status.optBoolean("compatible"), instance = instance, error = status.optString("error")))
        } ?: all }
        return source
    }

    private suspend fun refresh(id: String, api: HostApi, checkStatus: Boolean = true) {
        var source = historySources[id] ?: return
        if (source.api !== api || !ownsApi(id, api)) return
        try {
            if (checkStatus) {
                val status = api.request("/api/v1/status")
                synchronized(this) {
                    if (historySources[id] !== source) return
                    val wasOnline = states.value[id]?.online == true
                    val updated = acceptStatus(id, api, status) ?: return
                    if (updated !== source || !wasOnline) requestSelected(id)
                    source = updated
                }
            }
            val result = api.request("/api/v1/threads")
            require(result.getString("hostId") == id)
            synchronized(this) {
                if (ownsApi(id, api) && historySources[id] === source && result.optString("instanceId") == source.instance)
                    updateCatalog(id, result.getJSONArray("threads"))
            }
        }
        catch (e: Exception) {
            if (e is CancellationException) throw e
            val detail = e.message ?: "读取失败"
            synchronized(this) {
                if (ownsApi(id, api) && historySources[id] === source)
                    states.update { all -> all[id]?.let { all + (id to it.copy(catalogError = detail)) } ?: all }
            }
        }
    }
    val catalogRefresh = MutableStateFlow(0)
    @Synchronized fun refreshAll() {
        catalogRefresh.update { it + 1 }
        retryWaiters.values.forEach { it.complete(Unit) }
        for ((id, api) in apis) if (id !in retryWaiters) {
            requestSelected(id)
            scope.launch { refresh(id, api) }
        }
    }
    @Synchronized fun watch(key: ThreadKey) = revalidateWatch(key)
    @Synchronized fun unwatch(key: ThreadKey) { selected.remove(key) }

    private fun revalidateWatch(key: ThreadKey) {
        val host = states.value[key.hostId] ?: return
        val watch = Any()
        selected[key] = watch
        if (histories.value[key] == null) onCacheWorker {
            val cached = transcriptCache.read(host.host, key) ?: return@onCacheWorker
            synchronized(this) {
                val current = states.value[key.hostId] ?: return@synchronized
                if (selected[key] === watch && current.host.fingerprint == host.host.fingerprint &&
                    (current.instance.isEmpty() || current.instance == cached.optString("instanceId")))
                    histories.update { if (key in it) it else it + (key to cached) }
            }
        }
        histories.update { all -> all[key]?.let { all + (key to it.pendingHistory()) } ?: all }
        if (host.online) requestRead(key, fresh = true)
    }
    private val historyReads = HistoryReads(scope, ::readView)
    private fun requestRead(key: ThreadKey, fresh: Boolean = false) = historyReads.request(key, fresh)
    private suspend fun load(key: ThreadKey, fresh: Boolean = false) = historyReads.awaitRead(key, fresh)

    private fun requestSelected(id: String) {
        if (inForeground.value && states.value[id]?.online == true)
            for (key in selected.keys) if (key.hostId == id) requestRead(key, fresh = true)
    }

    private fun readView(key: ThreadKey, fresh: Boolean) {
        val source = historySources[key.hostId] ?: return
        val watch = selected[key]
        if (!ownsApi(key.hostId, source.api) || states.value[key.hostId]?.online != true) return
        try {
            val view = source.api.request("/api/v1/threads/${key.threadId}" + if (fresh) "?fresh=true" else "")
            synchronized(this) {
                if (ownsApi(key.hostId, source.api) && historySources[key.hostId] === source && selected[key] === watch &&
                    view.optString("instanceId") == source.instance && view.optString("threadId") == key.threadId) {
                    histories.update { it + (key to view) }
                    if (watch != null && view.optJSONArray("messages") != null)
                        onCacheWorker { transcriptCache.save(source.api.host, key, view) }
                }
            }
        } catch (e: Exception) {
            if (e is CancellationException) throw e
            if (ownsApi(key.hostId, source.api) && historySources[key.hostId] === source && selected[key] === watch && inForeground.value) message.value = e.message ?: "读取失败"
        }
    }
    suspend fun historyPage(id: String, instance: String, cursor: String): JSONObject = withContext(Dispatchers.IO) {
        val api = apis[id] ?: error("电脑未连接")
        val suffix = if (cursor.isEmpty()) "" else "?cursor=" + java.net.URLEncoder.encode(cursor, "UTF-8")
        val result = api.request("/api/v1/thread-index$suffix")
        require(ownsApi(id, api) && result.optString("hostId") == id && result.optString("instanceId") == instance) { "电脑连接已变化，请刷新" }
        result.getJSONObject("page")
    }
    suspend fun operate(key: ThreadKey, type: String, fields: JSONObject = JSONObject(), expectedInstance: String? = null, expectedDesktopTools: Boolean? = null): String = withContext(Dispatchers.IO) {
      operationGate.run(key.hostId) {
        val host = states.value[key.hostId] ?: error("电脑已移除")
        require(host.online && host.compatible) { "电脑离线或原生协议尚未就绪；只保存草稿，不排队执行" }
        val source = historySources[key.hostId]
        require(source != null && source.instance == host.instance && ownsApi(key.hostId, source.api)) { "正在同步会话，请稍后重试" }
        val history = histories.value[key] ?: error("请先刷新会话状态")
        require(!history.optBoolean(HISTORY_SYNC_PENDING)) { "正在同步会话，请稍后重试" }
        require(history.optString("instanceId") == host.instance) { "实例已经改变，请刷新" }
        require(expectedInstance == null || expectedInstance == host.instance) { "电脑连接已变化，请重新确认" }
        require(expectedDesktopTools == null || expectedDesktopTools == history.optBoolean("desktopTools")) { "会话控制方式已变化，请重新确认" }
        if (type == "model") require(fields.optString("catalogInstanceId") == host.instance) { "模型目录所属实例已变化，请重新选择" }
        if (type == "edit") require(fields.optString("editInstanceId") == host.instance) { "编辑所属实例已变化，请重新打开编辑" }
        val turn = history.optString("activeTurnId")
        require(!fields.has("turnId") || fields.getString("turnId") == turn) { "会话轮次已变化，请重新确认" }
        require(type !in setOf("steer", "interrupt") || turn.isNotEmpty() && history.optBoolean("live", true)) { "当前连接无法实时控制这一轮" }
        val body = JSONObject(fields.toString()).put("hostId", key.hostId).put("instanceId", host.instance).put("threadId", key.threadId).put("turnId", turn).put("operationId", UUID.randomUUID().toString()).put("type", type)
        if (type in setOf("send", "steer") && history.optBoolean("desktopTools")) body.put("latestTurnId", history.optString("latestTurnId"))
        val api = source.api
        val pendingName = "pending-${key.hostId}"; val old = JSONObject(store.get(pendingName, "{}"))
        require(old.length() == 0) { "上次发送结果未确认。请先刷新并核对会话，不会重复发送" }
        val draftImages = fields.optJSONArray("draftImageIds")?.let { array -> (0 until array.length()).map { array.getString(it) } }.orEmpty()
        require(draftImages.size <= MAX_IMAGES && draftImages.distinct().size == draftImages.size) { "每条消息最多 5 张不同图片" }
        body.remove("draftImageIds")
        if (draftImages.isNotEmpty()) {
            require(type == "send" || type == "steer") { "此操作不能附带图片" }
            val uploaded = JSONArray()
            for (image in draftImages) {
                val id = imageUploadId(key, host.instance, image)
                api.uploadImage(imageApiPath(key, host.instance, id), imageDrafts.bytes(key, image)); uploaded.put(id)
            }
            body.put("imageIds", uploaded)
        }
        require(ownsApi(key.hostId, api) && historySources[key.hostId] === source) { "连接或电脑实例已变化，请刷新后重新确认" }
        store.put(pendingName, body.toString())
        try {
            val result = api.request("/api/v1/operations", body)
            if (result.optString("status") == "uncertain") error("结果未确认；草稿已保留，请核对电脑会话。操作号：${body.getString("operationId")}")
            store.put(pendingName, "{}")
            load(key)
            if (result.optString("status") == "rejected") error(result.optJSONObject("result")?.optString("error") ?: "电脑未接受指令")
            if (type == "model" && result.optJSONObject("result")?.optBoolean("applied") != true) error("电脑模型设置已变化，请刷新后重新选择")
            if (draftImages.isNotEmpty()) imageDrafts.remove(key, draftImages.toSet())
            "电脑已接收"
        } catch (e: Exception) {
            if (store.get(pendingName, "{}") != "{}") message.value = "发送结果未确认，请核对会话。不会自动重发。"
            throw e
        }
      }
    }
    suspend fun models(key: ThreadKey): JSONObject = withContext(Dispatchers.IO) {
        val host = states.value[key.hostId] ?: error("电脑已移除")
        require(host.online && host.compatible) { "电脑离线，不能读取模型" }
        val suffix = if (histories.value[key]?.optBoolean("desktopTools") == true) "?nextMessage=true" else ""
        val result = (apis[key.hostId] ?: error("电脑未连接")).request("/api/v1/threads/${key.threadId}/models$suffix")
        require(result.optString("hostId") == key.hostId && result.optString("threadId") == key.threadId && result.optString("instanceId") == host.instance && states.value[key.hostId]?.instance == host.instance) { "电脑实例已变化，请重新选择模型" }
        result
    }
    suspend fun projects(id: String): ProjectCatalog = withContext(Dispatchers.IO) {
        val host = states.value[id] ?: error("电脑已移除")
        require(host.online && host.compatible) { "电脑离线或原生协议尚未就绪，不能读取创建位置" }
        val response = (apis[id] ?: error("电脑未连接")).request("/api/v1/projects")
        require(response.optString("hostId") == id && response.optString("instanceId") == states.value[id]?.instance) { "电脑实例已变化，请刷新位置" }
        ProjectCatalog(id, response.getString("instanceId"), response.optJSONArray("projects")?.objects().orEmpty())
    }
    suspend fun create(id: String, catalog: ProjectCatalog, draft: JSONObject): ThreadKey? = withContext(Dispatchers.IO) {
        operationGate.run(id) {
            val host = states.value[id] ?: error("电脑已移除")
            require(host.online && host.compatible && host.instance == catalog.instanceId && catalog.hostId == id) { "电脑离线或实例已变化，请刷新创建位置。不会转到其他电脑。" }
            val body = newThreadOperation(id, host.instance, draft, catalog.projects)
            val pendingName = "pending-$id"
            require(JSONObject(store.get(pendingName, "{}")).length() == 0) { "上次操作尚未确认，请先核对会话列表，不会重复新建" }
            val api = apis[id] ?: error("电脑未连接")
            store.put(pendingName, body.toString())
            val response = try { api.request("/api/v1/operations", body) } catch (e: Exception) {
                message.value = "新建结果未确认。请先核对该电脑会话列表，不要重复创建。"; throw e
            }
            when (response.optString("status")) {
                "accepted" -> {
                    store.put(pendingName, "{}"); store.put("create-draft-$id", "{}")
                    refresh(id, api)
                    val threadId = response.optJSONObject("result")?.optString("threadId").orEmpty()
                    if (runCatching { UUID.fromString(threadId) }.isSuccess) ThreadKey(id, threadId)
                    else { message.value = "${host.host.name} 已接收新建请求，准备完成后会出现在任务列表中；不要重复创建。"; null }
                }
                "rejected" -> { store.put(pendingName, "{}"); error(response.optJSONObject("result")?.optString("error") ?: "电脑未接受新建请求") }
                else -> error("新建结果未确认，请先核对该电脑的会话列表，不会自动重试。操作号：${body.optString("operationId")}")
            }
        }
    }
    fun creationDraft(id: String) = JSONObject(store.get("create-draft-$id", "{}"))
    fun creationDraft(id: String, draft: JSONObject) = store.put("create-draft-$id", draft.toString())
    suspend fun forkContext(key: ThreadKey): JSONObject = withContext(Dispatchers.IO) {
        val host = states.value[key.hostId] ?: error("电脑已移除")
        require(host.online && host.compatible) { "电脑离线或原生协议尚未就绪，不能 Fork" }
        val result = (apis[key.hostId] ?: error("电脑未连接")).request("/api/v1/threads/${key.threadId}/fork-context")
        require(result.optString("hostId") == key.hostId && result.optString("instanceId") == states.value[key.hostId]?.instance && result.optString("threadId") == key.threadId) { "电脑或实例已变化，请重新读取来源" }
        result
    }
    suspend fun fork(key: ThreadKey, context: JSONObject, environment: String): JSONObject = withContext(Dispatchers.IO) {
        operationGate.run(key.hostId) {
            val host = states.value[key.hostId] ?: error("电脑已移除")
            require(host.online && host.compatible) { "电脑离线或原生协议尚未就绪，不会排队或转到其他电脑" }
            val body = forkOperation(key, host.instance, context, environment)
            val pendingName = "pending-${key.hostId}"
            require(JSONObject(store.get(pendingName, "{}")).length() == 0) { "上次操作尚未确认，请先核对，不会重复 Fork" }
            require(lastFork(key).length() == 0) { "这个会话的上次 Fork 尚待核对，不会重复提交" }
            val api = apis[key.hostId] ?: error("电脑未连接")
            store.put(pendingName, body.toString())
            val response = api.request("/api/v1/operations", body)
            when (response.optString("status")) {
                "accepted" -> {
                    val result = response.optJSONObject("result") ?: JSONObject()
                    store.put("fork-result-${key.hostId}-${key.threadId}", result.toString())
                    store.put(pendingName, "{}"); refresh(key.hostId, api)
                    result
                }
                "rejected" -> { store.put(pendingName, "{}"); error(response.optJSONObject("result")?.optString("error") ?: "电脑未接受 Fork") }
                else -> error("Fork 结果未确认。请先核对电脑会话列表；不会自动重试。操作号：${body.optString("operationId")}")
            }
        }
    }
    fun lastFork(key: ThreadKey) = JSONObject(store.get("fork-result-${key.hostId}-${key.threadId}", "{}"))
    fun clearForkResult(key: ThreadKey) = store.put("fork-result-${key.hostId}-${key.threadId}", "{}")
    private fun reconcilePending(id: String, api: HostApi) {
        val body = JSONObject(store.get("pending-$id", "{}")); val op = body.optString("operationId"); if (op.isEmpty()) return
        try {
            val result = api.request("/api/v1/operations/$op")
            if (result.optString("status") in listOf("accepted", "rejected")) {
                if (body.optString("type") == "fork" && result.optString("status") == "accepted") store.put("fork-result-$id-${body.optString("threadId")}", (result.optJSONObject("result") ?: JSONObject()).toString())
                store.put("pending-$id", "{}"); message.value = "${states.value[id]?.host?.name}：已核对上次操作：${result.optString("status")}"
            }
            else message.value = "${states.value[id]?.host?.name}：上次操作仍未确认。核对会话后可在电脑设置中解除发送锁定。"
        } catch (_: Exception) { message.value = "${states.value[id]?.host?.name}：请先核对上次操作是否执行，手机没有重发。" }
    }
    fun clearUncertain(id: String) { store.put("pending-$id", "{}"); message.value = "发送锁定已解除；旧指令不会重发。" }
    fun draft(key: ThreadKey) = store.get("draft-${key.hostId}-${key.threadId}", "")
    suspend fun sidebar(key: ThreadKey, instance: String, action: String, path: String = ""): JSONObject = withContext(Dispatchers.IO) {
        val api = apis[key.hostId] ?: error("电脑未连接")
        val result = api.request("/api/v1/threads/${key.threadId}/sidebar", JSONObject().put("instanceId", instance)
            .put("hostId", key.hostId).put("action", action).put("path", path))
        require(ownsApi(key.hostId, api) && states.value[key.hostId]?.instance == instance) { "电脑连接已变化" }
        result
    }
    suspend fun preview(key: ThreadKey, instance: String, messageId: String, link: String): JSONObject = withContext(Dispatchers.IO) {
        val api = apis[key.hostId] ?: error("电脑未连接")
        val result = api.request("/api/v1/threads/${key.threadId}/preview", JSONObject()
            .put("instanceId", instance).put("hostId", key.hostId).put("messageId", messageId).put("link", link))
        require(ownsApi(key.hostId, api) && states.value[key.hostId]?.instance == instance) { "电脑连接已变化" }
        result
    }
    fun draft(key: ThreadKey, value: String) = store.put("draft-${key.hostId}-${key.threadId}", value)
    suspend fun image(key: ThreadKey, instance: String, imageId: String): ByteArray = withContext(Dispatchers.IO) {
        require(states.value[key.hostId]?.instance == instance) { "电脑实例已变化，请刷新会话" }
        val api = apis[key.hostId] ?: error("电脑未连接")
        val bytes = api.image(imageApiPath(key, instance, imageId))
        require(ownsApi(key.hostId, api) && states.value[key.hostId]?.instance == instance) { "电脑连接已变化，请重试" }
        bytes
    }
}
