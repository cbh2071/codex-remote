using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Management;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Caching.Memory;

namespace CodexRemote;

sealed class PipePeer : IAsyncDisposable
{
    readonly NamedPipeClientStream stream;
    readonly SemaphoreSlim writer = new(1);
    readonly ConcurrentDictionary<string, TaskCompletionSource<JsonNode>> pending = new();
    readonly CancellationTokenSource stopped = new();
    public event Action<JsonNode>? Received;
    public event Action? Closed;
    public string ClientId { get; private set; } = "";
    public bool Connected => stream.IsConnected && !stopped.IsCancellationRequested;
    public PipePeer(string name) => stream = new(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
    public async Task Connect(bool router)
    {
        await stream.ConnectAsync(3000);
        _ = ReadLoop();
        if (router) { var response = await Request("initialize", new { clientType = "codex-remote" }, 0); ClientId = response["result"].S("clientId"); }
    }
    public async Task Write(JsonNode node)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(node.ToJsonString());
        if (bytes.Length > 8 * 1024 * 1024) throw new ApiError(413, "消息过大");
        var head = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(head, bytes.Length);
        await writer.WaitAsync(stopped.Token);
        try { await stream.WriteAsync(head, stopped.Token); await stream.WriteAsync(bytes, stopped.Token); await stream.FlushAsync(stopped.Token); }
        finally { writer.Release(); }
    }
    public Task Broadcast(string method, object parameters, string owner) => Write(J.Node(new { type = "broadcast", method, sourceClientId = ClientId, version = 1, targetClientIds = new[] { owner }, @params = parameters }));
    public async Task<JsonNode> Request(string method, object parameters, int version = 1, string? target = null, bool rpc = false)
    {
        var id = Guid.NewGuid().ToString();
        var completion = new TaskCompletionSource<JsonNode>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = completion;
        try
        {
            await Write(rpc ? J.Node(new { jsonrpc = "2.0", id, method, @params = parameters }) : J.Node(new { type = "request", requestId = id, sourceClientId = ClientId, method, @params = parameters, version, targetClientId = target, timeoutMs = 15000 }));
            var result = await completion.Task.WaitAsync(TimeSpan.FromSeconds(25), stopped.Token);
            if (result.S("resultType") == "error" || result["error"] != null)
            {
                var error = result["error"]?.ToString() ?? "unknown";
                var beforeDispatch = Compatibility.RouterRejectedBeforeDispatch(error);
                throw new ApiError(409, beforeDispatch ? "此操作的桌面协议暂不兼容或会话尚未就绪，未发送指令；其他功能仍可使用。" : "Codex 未接受请求：" + error, beforeDispatch);
            }
            return result;
        }
        finally { pending.TryRemove(id, out _); }
    }
    async Task ReadLoop()
    {
        try
        {
            var head = new byte[4];
            while (!stopped.IsCancellationRequested)
            {
                await stream.ReadExactlyAsync(head, stopped.Token);
                int length = BinaryPrimitives.ReadInt32LittleEndian(head);
                if (length is <= 0 or > 64 * 1024 * 1024) throw new IOException("Invalid desktop IPC frame");
                var bytes = new byte[length]; await stream.ReadExactlyAsync(bytes, stopped.Token);
                var node = JsonNode.Parse(bytes)!;
                if (node.S("type") == "client-discovery-request") { await Write(J.Node(new { type = "client-discovery-response", requestId = node.S("requestId"), response = new { canHandle = false } })); continue; }
                var id = node.S("requestId", node.S("id"));
                if ((node.S("type") == "response" || node["jsonrpc"] != null) && pending.TryRemove(id, out var completion)) completion.TrySetResult(node);
                else Received?.Invoke(node);
            }
        }
        catch { }
        finally
        {
            stopped.Cancel();
            foreach (var item in pending.Values) item.TrySetException(new IOException("Codex IPC disconnected"));
            Closed?.Invoke();
        }
    }
    public ValueTask DisposeAsync() { stopped.Cancel(); stream.Dispose(); return ValueTask.CompletedTask; }
}

static class StateView
{
    public static string DiffText(JsonNode? value) => value is JsonValue ? value.ToString() : value.S("text", value.S("diff"));
    public static string LimitDiff(string text) => text.Length > 160000 ? text[..160000] + "\n[差异过长，剩余内容请在电脑查看]" : text;
    public static JsonArray Changes(JsonNode item)
    {
        int budget = 320000;
        var result = new JsonArray();
        foreach (var change in item.Array("changes").OfType<JsonNode>().Take(100))
        {
            var diff = DiffText(change["diff"]);
            var limit = Math.Min(96000, budget); var truncated = diff.Length > limit;
            var shown = diff[..Math.Min(diff.Length, limit)]; budget -= shown.Length;
            var kind = change["kind"];
            result.Add(J.Node(new { path = change.S("path"), kind = kind is JsonValue ? kind.ToString() : kind.S("type", "update"), movePath = kind is JsonObject ? kind.S("move_path", kind.S("movePath")) : "", diff = shown, truncated }));
        }
        return result;
    }
    public static IEnumerable<JsonNode> Turns(JsonNode state)
    {
        if (state["turnHistory"]?["history"] is JsonNode history)
            return history.Array("islands").SelectMany(i => i.Array("entries")).Select(e => history["entitiesByKey"]?[e.S("value")]).OfType<JsonNode>();
        return state.Array("turns").OfType<JsonNode>();
    }
    public static string ActiveTurn(JsonNode state) => Turns(state).LastOrDefault(t => t.S("status") == "inProgress")?.S("turnId") ?? "";
    internal static bool ForwardedInput(JsonNode item, out string source, out string text, out bool truncated)
    {
        source = ""; text = ""; truncated = false;
        if (item.S("type") != "functionCallOutput" || item.S("namespace") != "codex_app" ||
            item.S("name") != "send_message_to_thread") return false;
        var output = item["output"];
        var envelope = (output is JsonObject ? output.S("text") : output?.ToString() ?? "").Trim();
        truncated = output is JsonObject && output["truncated"]?.GetValue<bool>() == true;
        const string root = "<codex_delegation>", sourceTag = "<source_thread_id>", sourceEnd = "</source_thread_id>", inputTag = "<input>";
        if (!envelope.StartsWith(root, StringComparison.Ordinal)) return false;
        var body = envelope.AsSpan(root.Length).TrimStart();
        if (!body.StartsWith(sourceTag, StringComparison.Ordinal)) return false;
        body = body[sourceTag.Length..];
        int end = body.IndexOf(sourceEnd, StringComparison.Ordinal);
        if (end < 0 || !Guid.TryParse(body[..end], out var origin)) return false;
        source = origin.ToString();
        body = body[(end + sourceEnd.Length)..].TrimStart();
        if (!body.StartsWith(inputTag, StringComparison.Ordinal)) return false;
        body = body[inputTag.Length..];
        const string close = "</codex_delegation>", inputEnd = "</input>";
        if (body.EndsWith(close, StringComparison.Ordinal) && body[..^close.Length].TrimEnd().EndsWith(inputEnd, StringComparison.Ordinal))
            body = body[..^close.Length].TrimEnd()[..^inputEnd.Length];
        else if (!truncated) return false;
        text = body.ToString();
        return text.Length > 0;
    }
    static string UserText(JsonNode? item) => item.S("text", string.Join("\n", item.Array("content").Where(c => c.S("type") == "text").Select(c => c.S("text"))));
    static JsonNode? InitialUserEcho(JsonNode turn, string input)
    {
        var clientId = turn["params"].S("clientUserMessageId");
        var items = turn.Array("items").OfType<JsonNode>().ToList();
        if (clientId.Length > 0)
        {
            var identified = items.FirstOrDefault(i => i.S("type") == "userMessage" && i.S("clientId") == clientId);
            if (identified != null) return identified;
        }
        // Old snapshots lack client IDs. Only the initial item may replace the input fallback.
        var first = items.FirstOrDefault();
        return first?.S("type") == "userMessage" && first.S("clientId").Length == 0 && UserText(first) == input ? first : null;
    }
    public static JsonNode Normalize(JsonNode state, string instance)
    {
        static string Bounded(string value) => value.Length > 20000 ? value[..20000] + "\n[输出过长，完整内容请在电脑查看]" : value;
        var all = new List<JsonNode>();
        var turns = Turns(state).ToList();
        var currentTurn = turns.LastOrDefault(t => t.S("status") == "inProgress") ?? turns.LastOrDefault();
        JsonNode? latestReasoning = null;
        int reasoningPosition = 0;
        foreach (var turn in turns)
        {
            var input = string.Join("\n", turn["params"].Array("input").Where(n => n.S("type") == "text").Select(n => n.S("text")));
            var inputImages = Images.In(turn["params"], state.S("cwd"));
            var initialEcho = input.Length > 0 || inputImages.Count > 0 ? InitialUserEcho(turn, input) : null;
            if (input.Length > 0 || inputImages.Count > 0) all.Add(J.Node(new { id = turn.S("turnId") + "-user", turnId = turn.S("turnId"), kind = "user", text = initialEcho == null ? input : UserText(initialEcho), images = Images.Describe(inputImages.Concat(Images.In(initialEcho, state.S("cwd"))).DistinctBy(i => i.Id)), clientId = turn["params"].S("clientUserMessageId"), nativeId = initialEcho?.S("id") ?? "" }));
            foreach (var item in turn.Array("items").OfType<JsonNode>())
            {
                if (ReferenceEquals(item, initialEcho)) continue;
                string type = item.S("type");
                if (ForwardedInput(item, out var source, out var forwarded, out var shortened))
                {
                    bool sameThread = source.Equals(state.S("id"), StringComparison.OrdinalIgnoreCase);
                    all.Add(J.Node(new { id = item.S("id"), turnId = turn.S("turnId"), kind = sameThread ? "userMessage" : "history", delivery = "desktop-tool",
                        text = (sameThread ? "" : "来自其他聊天：\n") + Bounded(forwarded), truncated = shortened || forwarded.Length > 20000 }));
                    continue;
                }
                if (type == "reasoning")
                {
                    var summary = item.Array("summary").Select(n => n is JsonValue ? n!.ToString() : n.S("text")).LastOrDefault(s => !string.IsNullOrWhiteSpace(s));
                    if (ReferenceEquals(turn, currentTurn) && summary != null)
                    {
                        latestReasoning = J.Node(new { id = item.S("id"), turnId = turn.S("turnId"), kind = "reasoning", text = Bounded(summary) });
                        reasoningPosition = all.Count;
                    }
                    continue;
                }
                string text = type switch
                {
                    "agentMessage" or "userMessage" => UserText(item),
                    "steeringUserMessage" => item["restoreMessage"].S("text", string.Join("\n", item.Array("input").Where(c => c.S("type") == "text").Select(c => c.S("text")))),
                    "commandExecution" => item.S("command") + "\n" + item.S("aggregatedOutput") + (item["exitCode"] == null ? "" : "\n退出码: " + item.S("exitCode")),
                    "fileChange" => string.Join("\n", item.Array("changes").Select(c => c.S("path"))),
                    "mcpToolCall" => item.S("server") + "/" + item.S("tool") + "\n" + (item["result"]?.ToJsonString(J.Options) ?? item["error"]?.ToJsonString(J.Options) ?? item.S("status")),
                    _ => item.S("text", item.S("status"))
                };
                var images = Images.In(item, state.S("cwd"), text);
                if (images.Count > 0 && type == "mcpToolCall") text = item.S("server") + "/" + item.S("tool") + "\n" + string.Join("\n", (item["result"] is JsonObject result ? result.Array("content") : []).Where(c => c.S("type") == "text").Select(c => c.S("text")));
                if (text.Length == 0 && type != "fileChange" && images.Count == 0) continue;
                bool truncated = text.Length > 20000;
                var message = J.Node(new { id = item.S("id"), turnId = turn.S("turnId"), kind = type, text = Bounded(text), truncated, status = item.S("status") });
                if (type == "agentMessage") { message["phase"] = item.S("phase"); message["turnStatus"] = turn.S("status"); }
                if (type == "commandExecution")
                {
                    message["command"] = Bounded(item.S("command"));
                    message["output"] = Bounded(item.S("aggregatedOutput"));
                    message["exitCode"] = item["exitCode"]?.Copy();
                    message["durationMs"] = item["durationMs"]?.Copy();
                }
                if (type == "mcpToolCall") message["toolName"] = item.S("server") + "/" + item.S("tool");
                if (images.Count > 0) message["images"] = Images.Describe(images);
                if (type == "fileChange") { message["changes"] = Changes(item); message["changesTruncated"] = item.Array("changes").Count > 100; }
                all.Add(message);
            }
            var turnDiff = DiffText(turn["diff"]);
            if (turnDiff.Length > 0) all.Add(J.Node(new { id = turn.S("turnId") + "-diff", turnId = turn.S("turnId"), kind = "diff", text = LimitDiff(turnDiff), truncated = turnDiff.Length > 160000 }));
            if (turn["error"] != null) all.Add(J.Node(new { id = turn.S("turnId") + "-error", turnId = turn.S("turnId"), kind = "error", text = turn["error"]!.ToJsonString() }));
        }
        // Preserve one legacy reasoning row for old clients; new clients use the rolling status field.
        var editTurns = turns.Where(t => t["params"] is JsonObject).ToLookup(t => t.S("turnId"));
        foreach (var msg in all.TakeLast(600).Where(m => m.S("kind") == "user"))
            if (editTurns[msg.S("turnId")].FirstOrDefault() is JsonNode original)
                msg["editTarget"] = ThreadSettings.EditTarget(state, original, turns.LastOrDefault());
        if (latestReasoning != null) all.Insert(reasoningPosition, latestReasoning.Copy());
        return J.Node(new { threadId = state.S("id"), instanceId = instance, title = state.S("title"), activeTurnId = ActiveTurn(state), latestTurnId = turns.LastOrDefault().S("turnId"), latestReasoning, editTarget = ThreadSettings.EditTarget(state), requests = state.Array("requests"), messages = all.TakeLast(600), hasOlder = all.Count > 600, status = state.Array("requests").Count > 0 ? "needsInput" : ActiveTurn(state).Length > 0 ? "active" : turns.LastOrDefault().S("status", "idle"), model = ThreadSettings.Model(state), effort = state.S("latestReasoningEffort") });
    }
    public static void Apply(JsonNode state, JsonArray patches)
    {
        foreach (var patch in patches.OfType<JsonNode>())
        {
            var path = patch.Array("path"); if (path.Count == 0) throw new InvalidDataException("Root replacement requires snapshot");
            JsonNode target = state;
            foreach (var component in path.Take(path.Count - 1)) target = target is JsonArray array ? array[int.Parse(component!.ToString())]! : target[component!.ToString()]!;
            var key = path[^1]!.ToString(); var value = patch["value"]?.DeepClone(); var op = patch.S("op");
            if (target is JsonArray list)
            {
                int index = int.Parse(key);
                if (op == "remove") list.RemoveAt(index); else if (op == "add") list.Insert(index, value); else if (op == "replace") list[index] = value; else throw new InvalidDataException("Unknown patch");
            }
            else { if (op == "remove") target.AsObject().Remove(key); else if (op is "add" or "replace") target[key] = value; else throw new InvalidDataException("Unknown patch"); }
        }
    }
}

sealed class Desktop(EventHub events, Vault? vault = null) : IAsyncDisposable
{
    readonly ImageUploads? uploads = vault == null ? null : new(vault);
    public async Task<JsonNode> UploadImage(string thread, string instance, string device, string imageId, byte[] bytes)
    {
        if (!Guid.TryParse(thread, out _) || instance != events.InstanceId) throw new ApiError(409, "会话或实例已变化，请刷新");
        var state = await Snapshot(thread, true); Compatibility.ValidateState(state, thread);
        if (instance != events.InstanceId) throw new ApiError(409, "实例已变化，请刷新");
        return (uploads ?? throw new ApiError(503, "图片存储不可用")).Save(imageId, thread, instance, device, bytes);
    }
    public async Task<(byte[] Bytes, string Mime)> ReadImage(string thread, string instance, string imageId)
    {
        if (!Guid.TryParse(thread, out _) || instance != events.InstanceId) throw new ApiError(409, "会话或实例已变化，请刷新");
        if (imageId.Length != 64 || imageId.Any(c => !char.IsAsciiHexDigit(c))) throw new ApiError(400, "图片标识无效");
        var state = await Snapshot(thread, true);
        var image = Images.InState(state).FirstOrDefault(i => i.Id == imageId) ?? throw new ApiError(404, "图片不在这个会话中或已不在当前历史页");
        var result = await Images.Read(image);
        if (instance != events.InstanceId) throw new ApiError(409, "实例已变化，请刷新");
        return result;
    }
    readonly object sync = new();
    readonly MemoryCache earlierInputs = new(new MemoryCacheOptions { SizeLimit = 2_000_000 });
    PipePeer? ipc;
    readonly Dictionary<string, (JsonNode State, long Revision)> states = [];
    readonly ConcurrentDictionary<string, string> owners = new();
    readonly ConcurrentDictionary<string, byte> dirty = new();
    readonly SemaphoreSlim connectionLock = new(1);
    JsonArray catalog = [];
    string caller = "";
    string backend = "";
    string toolEndpoint = "";
    Dictionary<string, JsonNode> toolSchemas = [];
    public string Version { get; private set; } = "";
    public string ArchiveHash { get; private set; } = "";
    public bool KnownBuild { get; private set; }
    public bool LiveRouter => ipc?.Connected == true;
    public string Mode => LiveRouter ? "runtime-protocol" : Connected ? "desktop-tools" : "disconnected";
    public string CompatibilityNote => !Compatible ? "正在连接桌面" : !LiveRouter ? "已连接桌面工具，可读取项目和会话；实时控制管道未就绪" : KnownBuild ? "已知构建，原生协议自检通过" : "协议自检通过；此桌面构建尚未完整回归";
    public bool Compatible { get; private set; }
    public bool Connected => Compatible && toolEndpoint.Length > 0;
    public string LastError { get; private set; } = "尚未连接 Codex";
    public async Task Ensure()
    {
        if (Connected) return;
        await ConnectDesktop();
    }
    async Task ConnectDesktop()
    {
        await connectionLock.WaitAsync();
        try
        {
            var originalBackend = BackendIdentity();
            var endpoint = originalBackend.Length == 0 ? "" : FindToolPipe();
            bool hasRouter = Directory.GetFiles(@"\\.\pipe\", "codex-ipc").Length > 0;
            if (Connected && originalBackend == backend && endpoint == toolEndpoint &&
                (ipc == null ? !hasRouter : LiveRouter && hasRouter)) return;
            bool wasConnected = Connected;
            Compatible = false;
            if (ipc != null) { ipc.Received -= OnMessage; await ipc.DisposeAsync(); ipc = null; }
            lock (sync) { states.Clear(); catalog = []; }
            earlierInputs.Clear();
            owners.Clear(); dirty.Clear(); caller = ""; toolEndpoint = "";
            if (wasConnected) events.Reset();
            if (originalBackend.Length == 0) throw new ApiError(503, "请只运行一个 Codex 桌面后端；不会连接替代后端");
            if (endpoint.Length == 0) throw new ApiError(503, "未找到唯一的 Codex 桌面工具服务，请只运行一个桌面实例");
            if (backend != originalBackend) await ReadBuildInfo();
            var schemas = await ReadToolSchemas(endpoint);
            if (!schemas.TryGetValue("list_threads", out var list) || !Compatibility.Matches(list, J.Node(new { limit = 50 })))
                throw new ApiError(503, "桌面工具未提供兼容的会话目录");
            PipePeer? peer = hasRouter ? new PipePeer("codex-ipc") : null;
            try
            {
                if (peer != null)
                {
                    peer.Received += OnMessage;
                    await peer.Connect(true);
                    if (!Compatibility.HandshakeReady(peer.ClientId, list)) throw new ApiError(503, "桌面实时管道握手失败");
                }
                if (BackendIdentity() != originalBackend || FindToolPipe() != endpoint) throw new ApiError(503, "桌面后端正在切换，请稍后连接");
                backend = originalBackend; toolSchemas = schemas; ipc = peer; toolEndpoint = endpoint; Compatible = true; LastError = "";
                vault?.Write("compatibility", new { version = Version, archiveHash = ArchiveHash, knownBuild = KnownBuild, checkedAt = DateTimeOffset.UtcNow, mode = Mode, routerHandshake = LiveRouter, nativeToolSchemas = true });
            }
            catch { Compatible = false; if (peer != null) await peer.DisposeAsync(); throw; }
        }
        finally { connectionLock.Release(); }
    }
    async Task ReadBuildInfo()
    {
        KnownBuild = false; Version = "未识别的 Codex 桌面构建"; ArchiveHash = "";
        foreach (var process in Process.GetProcessesByName("ChatGPT").Concat(Process.GetProcessesByName("Codex")))
        {
            try
            {
                var exe = process.MainModule!.FileName;
                var archive = Path.Combine(Path.GetDirectoryName(exe)!, "resources", "app.asar");
                if (!File.Exists(archive)) continue;
                Version = Directory.GetParent(Path.GetDirectoryName(exe)!)!.Name;
                using var file = File.OpenRead(archive);
                ArchiveHash = Convert.ToHexString(await SHA256.HashDataAsync(file));
                KnownBuild = ArchiveHash == "BBEC1D64E135B718A154B31655BB8AD9A39472BAC1B2CABBA991A9D97A339DD8";
                return;
            }
            catch { }
        }
    }
    void OnMessage(JsonNode message)
    {
        if (message.S("method") != "thread-stream-state-changed" || message["params"].S("hostId") != "local") return;
        var parameters = message["params"]!; var id = parameters.S("conversationId"); var change = parameters["change"]!;
        lock (sync)
        {
            try
            {
                if (change.S("type") == "snapshot") states[id] = (change["conversationState"]!.Copy(), change["revision"]!.GetValue<long>());
                else if (states.TryGetValue(id, out var existing) && existing.Revision == change["baseRevision"]!.GetValue<long>())
                { StateView.Apply(existing.State, change.Array("patches")); states[id] = (existing.State, change["revision"]!.GetValue<long>()); }
                else { states.Remove(id); owners.TryRemove(id, out _); }
            }
            catch { states.Remove(id); owners.TryRemove(id, out _); }
        }
        dirty[id] = 0;
    }
    internal static string CallerId()
    {
        var index = Path.Combine(ThreadSettings.CodexHome(), "session_index.jsonl");
        if (!File.Exists(index)) throw new ApiError(503, "请先在 Codex 中打开一个现有会话");
        foreach (var line in File.ReadLines(index).Reverse())
            try { var id = JsonNode.Parse(line).S("id"); if (Guid.TryParse(id, out _)) return id; } catch { }
        throw new ApiError(503, "找不到现有 Codex 会话");
    }
    static string FindToolPipe()
    {
        var pipes = Directory.GetFiles(@"\\.\pipe\", "codex-app-tools-*");
        return pipes.Length == 1 ? Path.GetFileName(pipes[0]) : "";
    }
    static async Task<Dictionary<string, JsonNode>> ReadToolSchemas(string endpoint)
    {
        await using var peer = new PipePeer(endpoint); await peer.Connect(false);
        var response = await peer.Request("tools/list", new { threadStartKind = "all" }, rpc: true);
        return response["result"].Array("tools").OfType<JsonObject>().Where(t => t.S("namespace") == "codex_app" && t["inputSchema"] is JsonObject).GroupBy(t => t.S("name")).ToDictionary(g => g.Key, g => g.First()["inputSchema"]!.Copy());
    }
    async Task<JsonNode> AppTool(string tool, object arguments, string? target = null)
    {
        // Only these read/control tools are reachable; raw desktop RPC is never exposed by HTTP.
        if (tool is not ("list_threads" or "read_thread" or "navigate_to_codex_page" or "list_projects" or "create_thread" or "fork_thread" or "send_message_to_thread")) throw new ApiError(400, "工具不允许");
        if (!toolSchemas.TryGetValue(tool, out var schema) || !Compatibility.Matches(schema, J.Node(arguments))) throw new ApiError(409, "这项功能的原生参数协议暂不兼容，未提交；其他功能仍可使用", true);
        if (caller.Length == 0) caller = CallerId();
        var endpoint = toolEndpoint;
        if (endpoint.Length == 0 || FindToolPipe() != endpoint) throw new ApiError(409, "桌面连接已变化，请刷新", true);
        await using var peer = new PipePeer(endpoint); await peer.Connect(false);
        var response = await peer.Request("tools/call", new { arguments, callerSource = "codex", callId = Guid.NewGuid().ToString(), hostId = "local", @namespace = "codex_app", threadId = target ?? caller, tool, turnId = "remote-" + Guid.NewGuid() }, rpc: true);
        var result = response["result"]!;
        if (result["success"]?.GetValue<bool>() != true) throw new ApiError(409, "桌面工具拒绝了请求：" + string.Join("\n", result.Array("contentItems").Select(n => n.S("text"))));
        var text = string.Join("\n", result.Array("contentItems").Select(n => n.S("text")));
        try { return JsonNode.Parse(text)!; } catch { return J.Node(new { text }); }
    }
    public async Task<JsonArray> Catalog()
    {
        await Ensure();
        var result = await AppTool("list_threads", new { limit = 50 });
        var threads = result.Array("pinnedThreads").Concat(result.Array("threads")).OfType<JsonNode>().Where(t => t.S("hostId") == "local" && t.S("kind") == "codex").GroupBy(t => t.S("id")).Select(g => g.First().Copy()).ToArray();
        foreach (var thread in threads)
        {
            var id = thread.S("id");
            lock (sync) if (states.TryGetValue(id, out var state)) { thread["status"] = state.State.Array("requests").Count > 0 ? "needsInput" : StateView.ActiveTurn(state.State).Length > 0 ? "active" : thread.S("status"); thread["pendingCount"] = state.State.Array("requests").Count; }
        }
        lock (sync) catalog = new JsonArray(threads);
        return new JsonArray(threads.Select(t => t.Copy()).ToArray());
    }
    async Task<string> Follow(string id)
    {
        await Ensure();
        if (!LiveRouter) throw new ApiError(409, "此操作需要桌面实时控制管道");
        var found = await ipc!.Request("thread-owner-discovery", new { hostId = "local", conversationId = id });
        var owner = found.S("handledByClientId");
        if (owner.Length == 0) throw new ApiError(409, "请先在电脑 Codex 打开此会话，再在手机刷新");
        owners[id] = owner;
        await ipc.Broadcast("thread-stream-following-changed", new { conversationId = id, hostId = "local", following = true }, owner);
        await ipc.Request("thread-follower-load-complete-history", new { conversationId = id }, 1, owner);
        return owner;
    }
    public async Task<JsonNode> Snapshot(string id, bool force = false)
    {
        if (!Guid.TryParse(id, out _)) throw new ApiError(400, "会话标识无效");
        await Ensure();
        bool exists; lock (sync) exists = states.ContainsKey(id);
        if (force || !exists) await Follow(id);
        lock (sync) if (states.TryGetValue(id, out var state)) return state.State.Copy();
        throw new ApiError(409, "尚未获得实时状态，请在电脑打开会话后刷新");
    }
    public async Task<JsonNode> HistoryPage(string? cursor)
    {
        await Ensure();
        var args = J.Node(new { mode = "history", hostId = "local", source = "codex", limit = 50 });
        if (!string.IsNullOrEmpty(cursor)) args["cursor"] = cursor;
        var page = await AppTool("list_threads", args);
        return new JsonObject {
            ["threads"] = new JsonArray(page.Array("threads").OfType<JsonNode>()
                .Where(t => t.S("hostId") == "local" && t.S("kind") == "codex").Select(t => t.Copy()).ToArray()),
            ["nextCursor"] = page["nextCursor"]?.Copy()
        };
    }
    internal static JsonNode StoredView(string id, JsonNode history, string instance)
    {
        var turns = history.Array("turns").OfType<JsonNode>().Select(t => t.Copy()).ToList();
        if (history["page"].S("order", "newest_first") == "newest_first") turns.Reverse();
        foreach (var turn in turns) turn["turnId"] = turn.S("id", turn.S("turnId"));
        var state = new JsonObject { ["id"] = id, ["title"] = history["thread"].S("title", "历史会话"), ["turns"] = new JsonArray(turns.ToArray()) };
        var view = StateView.Normalize(state, instance);
        view["live"] = false;
        view["hasOlder"] = view["hasOlder"]!.GetValue<bool>() || history["page"]?["hasMore"]?.GetValue<bool>() == true;
        return view;
    }
    internal static JsonNode CurrentView(JsonNode liveState, JsonNode stored, string instance)
    {
        var live = StateView.Normalize(liveState, instance);
        var tail = stored.S("latestTurnId");
        if (tail.Length == 0) return live;
        if (live.S("latestTurnId") != tail)
            return StateView.Turns(liveState).Any(t => t.S("turnId") == tail) ? live : stored;
        if (stored.S("status") is "completed" or "interrupted" or "failed" && live.S("status") == "active") return stored;
        var reply = stored.Array("messages").LastOrDefault(m => m.S("turnId") == tail && m.S("kind") == "agentMessage");
        if (reply != null && !live.Array("messages").Any(m => m.S("turnId") == tail && m.S("kind") == "agentMessage" &&
            (m.S("text") == reply.S("text") || m.S("text").StartsWith(reply.S("text"), StringComparison.Ordinal)))) return stored;
        return live;
    }
    public async Task<JsonNode> History(string id, bool fresh = false)
    {
        if (!Guid.TryParse(id, out _)) throw new ApiError(400, "会话标识无效");
        await Ensure();
        JsonNode? state = null;
        try { state = await Snapshot(id, fresh); } catch (ApiError) { }
        JsonNode history;
        try { history = await ReadRecentTurns(id); }
        catch (ApiError) when (state != null && !fresh) { return StateView.Normalize(state, events.InstanceId); }
        var stored = StoredView(id, history, events.InstanceId);
        if (history["thread"].S("id") == id && history["thread"].S("hostId") == "local")
        {
            stored["desktopTools"] = true;
            stored["canSendText"] = CanReceiveText(history["thread"]?["status"]) && toolSchemas.ContainsKey("send_message_to_thread");
        }
        return state == null ? stored : CurrentView(state, stored, events.InstanceId);
    }
    internal static bool CanReceiveText(JsonNode? status)
    {
        var type = status is JsonObject ? status.S("type") : status?.ToString();
        return type is "idle" or "notLoaded" or "completed" or "interrupted" or "failed" or "active"
            && (status is not JsonObject || !status.Array("activeFlags").Any(f => f?.ToString() is "waitingOnApproval" or "waitingOnUserInput"));
    }
    async Task<JsonNode> ReadRecentTurns(string id)
    {
        foreach (var (turns, outputs, chars) in new[] { (10, true, 20000), (5, true, 2000), (3, false, 1200), (1, false, 600) })
        {
            try {
                var history = await AppTool("read_thread", new { threadId = id, hostId = "local", turnLimit = turns, includeOutputs = outputs, maxOutputCharsPerItem = chars }, id);
                await RestoreEarlierInputs(id, history);
                return history;
            }
            catch (ApiError e) when (turns > 1 && e.Message.Contains("size limit", StringComparison.OrdinalIgnoreCase)) { }
        }
        throw new ApiError(413, "单轮会话超过桌面的读取上限");
    }
    async Task RestoreEarlierInputs(string id, JsonNode history)
    {
        // read_thread returns the tail of each turn. Tool-heavy turns can hide the prompt on earlier item pages.
        int remaining = 12;
        foreach (var turn in history.Array("turns").OfType<JsonObject>())
        {
            if (turn["items"] is not JsonArray items) continue;
            var cursor = turn.S("nextItemCursor");
            var visited = new HashSet<string>();
            var seen = items.Select(i => i.S("id")).Where(key => key.Length > 0).ToHashSet();
            while (cursor.Length > 0 && remaining > 0 && visited.Add(cursor))
            {
                remaining--;
                var cacheKey = (events.InstanceId, id, turn.S("id"), cursor);
                if (!earlierInputs.TryGetValue(cacheKey, out JsonNode? page) || page == null)
                {
                    JsonNode raw;
                    try { raw = await AppTool("read_thread", new { threadId = id, hostId = "local", itemCursor = cursor, itemLimit = 100, includeOutputs = true, maxOutputCharsPerItem = 20000 }, id); }
                    catch (ApiError) { break; }
                    if (raw.S("threadId") != id || raw.S("turnId") != turn.S("id")) break;
                    var inputs = raw.Array("items").OfType<JsonObject>().Where(i => i.S("type") is "userMessage" or "steeringUserMessage" || StateView.ForwardedInput(i, out _, out _, out _));
                    page = new JsonObject { ["items"] = new JsonArray(inputs.Select(i => i.Copy()).ToArray()), ["nextItemCursor"] = raw.S("nextItemCursor") };
                    earlierInputs.Set(cacheKey, page, new MemoryCacheEntryOptions().SetSize(256 + page.ToJsonString().Length * 2L).SetAbsoluteExpiration(TimeSpan.FromSeconds(60)));
                }
                int index = 0;
                foreach (var item in page.Array("items").OfType<JsonObject>())
                    if (item.S("id").Length > 0 && seen.Add(item.S("id"))) items.Insert(index++, item.Copy());
                cursor = page.S("nextItemCursor");
            }
        }
    }
    public async Task<JsonNode> Preview(string id, JsonNode body)
    {
        var thread = (await Catalog()).FirstOrDefault(t => t.S("id") == id);
        thread ??= (await AppTool("read_thread", new { threadId = id, hostId = "local", turnLimit = 1 }, id))["thread"];
        if (thread == null || thread.S("id") != id) throw new ApiError(404, "未找到此会话");
        var view = await History(id);
        var message = view.Array("messages").FirstOrDefault(m => m.S("kind") == "agentMessage" && m.S("id") == body.S("messageId"));
        if (message == null) throw new ApiError(404, "请刷新会话后重新打开链接");
        return await ProjectPreview.Read(thread.S("cwd"), message.S("text"), body.S("link"));
    }
    async Task<JsonNode> LocalThread(string id)
    {
        if (!Guid.TryParse(id, out _)) throw new ApiError(400, "会话标识无效");
        await Ensure();
        var info = (await AppTool("read_thread", new { threadId = id, hostId = "local", includeTurns = false }, id))["thread"];
        if (info == null || info.S("id") != id || info.S("hostId") != "local") throw new ApiError(404, "未找到本机会话");
        return info;
    }
    public async Task<JsonNode> Sidebar(string id, JsonNode body)
    {
        var thread = await LocalThread(id);
        if (body.S("action") == "children") return J.Node(new { entries = ThreadIndex.Children(id) });
        if (body.S("action") is not ("list" or "open")) throw new ApiError(400, "未知的侧栏操作");
        return await ProjectPreview.Browse(thread.S("cwd"), body.S("path"), body.S("action") == "list");
    }
    public async Task<JsonNode> Control(JsonNode body, string deviceId = "")
    {
        if (!Compatible) throw new ApiError(409, "原桌面协议自检尚未就绪，请稍后刷新；不会使用其他后端代替");
        if (backend.Length == 0 || BackendIdentity() != backend || body.S("instanceId") != events.InstanceId) throw new ApiError(409, "Codex 后端已改变，请重新读取状态");
        var id = body.S("threadId"); var type = body.S("type");
        if (body["latestTurnId"] != null && type is "send" or "steer")
        {
            var prompt = body.S("text").Trim();
            if (prompt.Length is < 1 or > 32000 || body.Array("imageIds").Count > 0) throw new ApiError(400, "当前桌面连接仅支持发送 1 至 32000 字的纯文本");
            var view = await History(id, true);
            if (view["canSendText"]?.GetValue<bool>() != true || view.S("activeTurnId") != body.S("turnId") || view.S("latestTurnId") != body.S("latestTurnId"))
                throw new ApiError(409, "会话状态已变化，请刷新后重新发送");
            var args = J.Node(new { hostId = "local", threadId = id, prompt });
            if (body["model"] != null)
            {
                var choices = await ToolModels(id);
                var choice = choices.Array("models").FirstOrDefault(c => c.S("id") == body.S("model"));
                if (body.S("expectedProvider") != choices.S("provider") || choice == null || !choice.Array("efforts").Any(e => e?.ToString() == body.S("effort")))
                    throw new ApiError(409, "模型目录已变化，请重新选择");
                args["model"] = body.S("model");
                if (body.S("effort").Length > 0) args["thinking"] = body.S("effort");
            }
            if (body.S("instanceId") != events.InstanceId || backend != BackendIdentity()) throw new ApiError(409, "桌面实例已变化，请刷新会话");
            try { return await AppTool("send_message_to_thread", args, id); }
            catch (ApiError e) when (!e.BeforeDispatch) { throw new IOException("Message outcome requires reconciliation", e); }
        }
        if (type == "fork")
        {
            var context = await ForkContext(id);
            var arguments = Forking.Arguments(body, context);
            if (BackendIdentity() != backend || body.S("instanceId") != events.InstanceId) throw new ApiError(409, "实例已变化，请重新确认 Fork 来源");
            JsonNode forked;
            try { forked = await AppTool("fork_thread", arguments, id); }
            catch (ApiError e) when (!e.BeforeDispatch) { throw new IOException("Fork outcome requires reconciliation", e); }
            events.Publish("catalogInvalidated", new { });
            return forked;
        }
        if (type == "create")
        {
            var projects = await Projects();
            var arguments = Creation.Arguments(body, projects);
            if (BackendIdentity() != backend || body.S("instanceId") != events.InstanceId) throw new ApiError(409, "实例已变化，请重新确认创建位置");
            JsonNode created;
            try { created = await AppTool("create_thread", arguments); }
            catch (ApiError e) when (!e.BeforeDispatch) { throw new IOException("Creation outcome requires reconciliation", e); }
            // A created thread may still report a failed first turn. Never submit that prompt again.
            if (created.S("threadId").Length == 0 && Guid.TryParse(created.S("conversationId"), out _)) created["threadId"] = created.S("conversationId");
            events.Publish("catalogInvalidated", new { });
            return created;
        }
        if (type == "activate")
        {
            if (!LiveRouter) throw new ApiError(409, "当前桌面没有实时控制管道；可在随行查看历史，更新手机端后可发送文字");
            lock (sync) if (!catalog.OfType<JsonNode>().Any(t => t.S("id") == id)) throw new ApiError(404, "此会话不在本机现有桌面会话列表中");
            await AppTool("navigate_to_codex_page", new { threadId = id }, id);
            for (int attempt = 0; attempt < 8; attempt++) { try { await Snapshot(id, true); return J.Node(new { opened = true }); } catch (ApiError) { await Task.Delay(500); } }
            throw new IOException("Desktop opened but the live owner is not confirmed");
        }
        var state = await Snapshot(id, true); var active = StateView.ActiveTurn(state); var expected = body.S("turnId");
        Compatibility.ValidateState(state, id);
        if (expected != active) throw new ApiError(409, "目标轮次已经变化，请刷新后重新确认");
        var owner = owners[id]; var parameters = new JsonObject { ["conversationId"] = id };
        string method; int version = 1;
        if (type == "edit")
        {
            if (body.S("editInstanceId") != events.InstanceId) throw new ApiError(409, "编辑所属实例已变化，请重新打开编辑");
            parameters = ThreadSettings.EditArguments(state, body);
            method = "thread-follower-edit-last-user-turn"; version = 2;
        }
        else if (type == "model")
        {
            if (body.S("catalogInstanceId") != events.InstanceId) throw new ApiError(409, "模型目录所属实例已变化，请重新选择");
            var models = await Models(id);
            state = await Snapshot(id, true);
            Compatibility.ValidateState(state, id);
            if (StateView.ActiveTurn(state) != expected) throw new ApiError(409, "目标轮次已变化，请重新选择模型");
            parameters = ThreadSettings.ModelArguments(state, body, models.Array("models"));
            method = "thread-follower-update-thread-settings"; version = 2;
        }
        else if (type is "send" or "steer")
        {
            var text = body.S("text").Trim();
            if (text.Length > 32000 || text.Length == 0 && body.Array("imageIds").Count == 0) throw new ApiError(400, "请输入文字或选择图片（文字上限 32000 字符）");
            var messageId = body.S("operationId");
            var images = uploads?.Claim(body, deviceId) ?? new JsonArray();
            var input = Images.Input(text, images);
            var attachments = new JsonArray(images.Select(i => J.Node(new { path = i.S("path"), fsPath = i.S("path"), label = Path.GetFileName(i.S("path")), isImageAttachment = true })).ToArray());
            var restore = J.Node(new { id = messageId, text, createdAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), cwd = state.S("cwd"), context = new { prompt = text, addedFiles = new object[0], imageAttachments = images.Select(i => new { src = new Uri(i.S("path")).AbsoluteUri, localPath = i.S("path"), filename = Path.GetFileName(i.S("path")) }), fileAttachments = new object[0], workspaceRoots = new[] { state.S("cwd") } } });
            if (type == "send")
            {
                if (active.Length > 0) throw new ApiError(409, "正在运行，请使用追加指示");
                method = "thread-follower-start-turn"; version = 2;
                // Omit model/permissions/sandbox overrides: the native desktop inherits its real settings.
                parameters["turnStart"] = J.Node(new { request = new { threadId = id, clientUserMessageId = messageId, input, turnTrigger = "composer" }, context = new { inheritThreadSettings = true } });
                if (images.Count > 0) { parameters["turnStart"]!["context"]!["restoreMessage"] = restore; parameters["turnStart"]!["context"]!["attachments"] = attachments; }
            }
            else
            {
                if (active.Length == 0) throw new ApiError(409, "当前没有可追加指示的轮次");
                method = "thread-follower-steer-turn";
                parameters["input"] = input;
                parameters["clientUserMessageId"] = messageId;
                parameters["restoreMessage"] = restore;
                if (images.Count > 0) parameters["attachments"] = attachments;
            }
        }
        else if (type == "interrupt")
        {
            if (active.Length == 0) throw new ApiError(409, "任务已经结束");
            method = "thread-follower-interrupt-turn"; version = 4;
            parameters["expectedTurnId"] = active; parameters["mode"] = "user-stop";
        }
        else if (type is "decision" or "answer")
        {
            var request = state.Array("requests").OfType<JsonNode>().FirstOrDefault(r => r.S("id") == body.S("requestId")) ?? throw new ApiError(409, "请求已被电脑或其他设备处理");
            if (request["params"].S("turnId") != expected) throw new ApiError(409, "审批轮次不匹配");
            parameters["requestId"] = request["id"]!.Copy();
            if (type == "decision")
            {
                var decision = body.S("decision"); if (decision is not ("accept" or "decline" or "cancel")) throw new ApiError(400, "只支持本次允许、拒绝或取消");
                method = request.S("method") switch { "item/commandExecution/requestApproval" => "thread-follower-command-approval-decision", "item/fileChange/requestApproval" => "thread-follower-file-approval-decision", _ => throw new ApiError(400, "此类权限或工具请求请在电脑处理") };
                parameters["decision"] = decision;
            }
            else
            {
                if (request.S("method") != "item/tool/requestUserInput") throw new ApiError(400, "此类工具问题请在电脑处理");
                method = "thread-follower-submit-user-input";
                var supplied = body["answers"] as JsonObject ?? throw new ApiError(400, "答案格式不正确"); var answers = new JsonObject();
                foreach (var question in request["params"].Array("questions"))
                {
                    var key = question.S("id"); var answer = supplied[key] as JsonArray;
                    if (answer is null || answer.Count != 1 || answer[0]?.ToString().Length is not (>= 1 and <= 4000)) throw new ApiError(400, "请回答所有问题");
                    answers[key] = J.Node(new { answers = answer });
                }
                parameters["response"] = new JsonObject { ["answers"] = answers };
            }
        }
        else throw new ApiError(400, "不支持的操作");
        if (BackendIdentity() != backend || body.S("instanceId") != events.InstanceId) throw new ApiError(409, "Codex 后端已改变，旧操作未发送");
        try
        {
            var result = (await ipc!.Request(method, parameters, version, owner))["result"]!.Copy();
            if (type == "model" && result["applied"]?.GetValue<bool>() != true) return J.Node(new { applied = false, warning = "电脑模型设置已变化，请刷新后重新选择" });
            return result;
        }
        catch (ApiError e) when (!e.BeforeDispatch) { throw new IOException("Desktop dispatch outcome requires reconciliation", e); }
    }
    async Task<JsonNode> ToolModels(string id)
    {
        var thread = await LocalThread(id);
        var settings = ThreadIndex.Settings(id, thread.S("cwd"));
        var (configured, matches) = ThreadSettings.ReadCatalog(settings);
        var choices = ThreadSettings.Catalog(settings, configured, matches);
        return J.Node(new { instanceId = events.InstanceId, threadId = id, model = ThreadSettings.Model(settings), effort = settings.S("latestReasoningEffort"),
            provider = settings.S("modelProvider"), models = choices, nextMessage = true, warning = "选择随下一条手机消息发送。" });
    }
    public async Task<JsonNode> Models(string id, bool nextMessage = false)
    {
        await Ensure();
        if (nextMessage || !LiveRouter) return await ToolModels(id);
        await Snapshot(id, true);
        await ipc!.Request("thread-follower-read-model-settings", new { conversationId = id }, 1, owners[id]);
        var state = await Snapshot(id, true);
        JsonNode? configured = null; bool matches = false;
        try { (configured, matches) = ThreadSettings.ReadCatalog(state); } catch { }
        var choices = ThreadSettings.Catalog(state, configured, matches);
        return J.Node(new { instanceId = events.InstanceId, threadId = id, model = ThreadSettings.Model(state), effort = state.S("latestReasoningEffort"), provider = state.S("modelProvider"), models = choices, warning = matches ? "仅修改此会话下一轮的模型与思考强度，不中断当前任务、不修改全局配置或权限。" : "此电脑未提供可验证的模型目录，暂时只显示当前模型；请在电脑切换其他模型。" });
    }
    public async Task<JsonArray> Projects()
    {
        await Ensure();
        return Creation.LocalProjects(await AppTool("list_projects", new { }));
    }
    public async Task<JsonNode> ForkContext(string id)
    {
        if (!(await Catalog()).OfType<JsonNode>().Any(t => t.S("id") == id)) throw new ApiError(404, "Fork 来源不在这台电脑的本地 Codex 会话列表中");
        var state = await Snapshot(id, true);
        Compatibility.ValidateState(state, id);
        return Forking.Context(state, events.InstanceId, Forking.GitRoot(state.S("cwd")));
    }
    string BackendIdentity()
    {
        using var search = new ManagementObjectSearcher("SELECT ProcessId, ParentProcessId, CommandLine, CreationDate FROM Win32_Process WHERE Name='codex.exe'");
        var ids = new List<string>();
        foreach (ManagementObject process in search.Get())
        {
            var command = process["CommandLine"]?.ToString() ?? "";
            // Desktop currently uses the default stdio transport without a literal "stdio" argument.
            if (!command.Contains("app-server")) continue;
            try {
                using var parent = Process.GetProcessById(Convert.ToInt32(process["ParentProcessId"]));
                if (parent.ProcessName is not ("ChatGPT" or "Codex") || !File.Exists(Path.Combine(Path.GetDirectoryName(parent.MainModule!.FileName)!, "resources", "app.asar"))) continue;
            } catch { continue; }
            ids.Add(process["ProcessId"] + ":" + process["CreationDate"]);
        }
        return ids.Count == 1 ? ids[0] : "";
    }
    public async Task Monitor(CancellationToken cancellation)
    {
        int tick = 0;
        while (!cancellation.IsCancellationRequested)
        {
            try
            {
                await ConnectDesktop();
                if (tick++ % 5 == 0)
                {
                    var threads = await Catalog(); events.Publish("catalog", new { threads, desktopConnected = Connected, compatible = Compatible, desktopTools = !LiveRouter, error = LastError });
                    if (LiveRouter) foreach (var thread in threads.OfType<JsonNode>().Where(t => t.S("status") is "active" or "idle" or "needsInput")) if (!owners.ContainsKey(thread.S("id"))) try { await Follow(thread.S("id")); } catch { }
                }
                foreach (var id in dirty.Keys) if (dirty.TryRemove(id, out _))
                {
                    JsonNode? state; lock (sync) state = states.TryGetValue(id, out var value) ? value.State.Copy() : null;
                    events.Publish("threadUpdated", new { threadId = id, turnId = state == null ? "" : StateView.Turns(state).LastOrDefault()?.S("turnId") ?? "", requestIds = state == null ? "" : string.Join("|", state.Array("requests").Select(r => r.S("id")).Order()), status = state == null ? "unknown" : state.Array("requests").Count > 0 ? "needsInput" : StateView.ActiveTurn(state).Length > 0 ? "active" : StateView.Turns(state).LastOrDefault()?.S("status", "idle") ?? "idle", pendingCount = state?.Array("requests").Count ?? 0 });
                }
                LastError = "";
            }
            catch (Exception e) { LastError = e is ApiError ? e.Message : "Codex 尚未连接，请确认桌面已启动"; }
            try { await Task.Delay(1000, cancellation); } catch (OperationCanceledException) { break; }
        }
    }
    public async ValueTask DisposeAsync() { if (ipc != null) await ipc.DisposeAsync(); earlierInputs.Dispose(); }
}
