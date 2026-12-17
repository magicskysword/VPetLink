using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace VPet.Plugin.VPetLink;

internal sealed class CodexObserver
{
    internal async Task RunAsync(string endpoint, Action<HarnessFrame> publish, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        bool shared = string.IsNullOrWhiteSpace(endpoint);
        if (!Uri.TryCreate(shared ? "ws://127.0.0.1/" : endpoint.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeWs || uri.UserInfo.Length != 0 || uri.PathAndQuery != "/"
            || uri.Fragment.Length != 0 || uri.Port <= 0
            || !IPAddress.TryParse(uri.IdnHost, out var ip) || !IPAddress.IsLoopback(ip))
            throw new ArgumentException(Loc.Text("请输入本机 WebSocket 地址，例如 ws://127.0.0.1:4500。"));

        try
        {
            using var proxy = shared ? new CodexProxyStream() : null;
            using var handler = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false };
            if (proxy != null)
                handler.ConnectCallback = (_, _) => ValueTask.FromResult<Stream>(proxy);
            using var http = new HttpMessageInvoker(handler, disposeHandler: false);
            using var socket = new ClientWebSocket();
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                using var stop = timeout.Token.Register(() => proxy?.Dispose());
                await socket.ConnectAsync(uri, http, timeout.Token).ConfigureAwait(false);
            }

            using var cancel = token.Register(() => proxy?.Dispose());
            await new Session(socket, publish, token).RunAsync().ConfigureAwait(false);
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
        catch (FileNotFoundException) { throw; }
        catch (InvalidDataException) { throw; }
        catch (Exception e) when (e is IOException or WebSocketException or HttpRequestException
            or Win32Exception or OperationCanceledException or JsonException or ObjectDisposedException)
        {
            throw new IOException(shared
                ? Loc.Text("无法连接 Codex 共享服务。请确认本机 CLI 支持 app-server proxy 且共享服务已启动。")
                : Loc.Text("Codex WebSocket 连接失败或已断开，请检查本机地址和服务状态。"));
        }
    }

    private sealed class Session(ClientWebSocket socket, Action<HarnessFrame> publish, CancellationToken token)
    {
        private readonly Dictionary<string, AgentStatus> _agents = new();
        private readonly HashSet<string> _ephemeral = new();
        private readonly HashSet<string> _read = new();
        private readonly HashSet<string> _unsubscribe = new();
        private readonly HashSet<string> _verify = new();
        private readonly Dictionary<string, string> _lastTurn = new();
        private readonly List<AgentStatus> _results = new();
        private readonly byte[] _buffer = new byte[8192];
        private Task<JsonElement>? _incoming;
        private string? _reading;
        private JsonElement _rename;
        private bool _changed = true;
        private int _sequence;

        internal async Task RunAsync()
        {
            await CallAsync("initialize", new
            {
                clientInfo = new { name = "vpet_link", title = "VPetLink", version = typeof(CodexObserver).Assembly.GetName().Version!.ToString(3) },
                capabilities = new
                {
                    experimentalApi = false,
                    requestAttestation = false,
                    optOutNotificationMethods = new[]
                    {
                        "item/started", "item/completed", "item/agentMessage/delta", "item/plan/delta",
                        "item/commandExecution/outputDelta", "item/fileChange/outputDelta", "turn/diff/updated",
                        "item/reasoning/summaryTextDelta", "item/reasoning/textDelta", "thread/tokenUsage/updated"
                    }
                }
            }).ConfigureAwait(false);
            await SendAsync(new { method = "initialized" }, token).ConfigureAwait(false);

            var refresh = Task.CompletedTask;
            while (!token.IsCancellationRequested)
            {
                if (refresh.IsCompleted)
                {
                    await LoadAsync().ConfigureAwait(false);
                    refresh = Task.Delay(TimeSpan.FromSeconds(30), token);
                }
                while (_read.Count + _verify.Count + _unsubscribe.Count > 0)
                    await ReconcileAsync().ConfigureAwait(false);
                if (_changed || _results.Count != 0)
                {
                    // 短任务可能在首次 thread/read 返回之前已结束，等父线程信息到齐再归属结果。
                    for (int index = 0; index < _results.Count; index++)
                    {
                        var result = _results[index];
                        if (_agents.TryGetValue(result.Id, out var agent))
                            _results[index] = WithRoot(agent with { State = result.State });
                    }
                    var active = _agents.Values.Where(a => a.State != PetState.Idle).Select(WithRoot)
                        .Where(a => !Temporary(a)).ToArray();
                    _results.RemoveAll(Temporary);
                    publish(new HarnessFrame(active, _results.ToArray()));
                    _results.Clear();
                    _ephemeral.RemoveWhere(id => !_agents.ContainsKey(id) && !_agents.Values.Any(a => a.ParentId == id));
                    _changed = false;
                }

                // 校准期间复用同一次接收，WebSocket 不能同时有两个读操作。
                _incoming ??= ReceiveAsync();
                if (await Task.WhenAny(_incoming, refresh).ConfigureAwait(false) == refresh)
                    continue;
                Notify(await _incoming.ConfigureAwait(false));
                _incoming = null;
            }
        }

        private bool Temporary(AgentStatus agent) => _ephemeral.Contains(agent.Id) ||
            agent.ParentId is { } root && _ephemeral.Contains(root);

        // 嵌套分身按根会话计数，父线程本身可以已经空闲。
        private AgentStatus WithRoot(AgentStatus agent)
        {
            string? parent = agent.ParentId;
            for (int i = 0; i < _agents.Count && parent != null &&
                _agents.TryGetValue(parent, out var thread) && thread.ParentId != null; i++)
                parent = thread.ParentId;
            return parent == null ? agent : agent with
            {
                ParentId = parent, RootTitle = _agents.GetValueOrDefault(parent)?.Title
            };
        }

        private async Task LoadAsync()
        {
            var missing = _agents.Keys.ToHashSet();
            string? cursor = null;
            do
            {
                var page = await CallAsync("thread/loaded/list", new { cursor, limit = 100 }).ConfigureAwait(false);
                if (Field(page, "data") is not { ValueKind: JsonValueKind.Array } ids)
                    throw new InvalidDataException(Loc.Text("Codex 返回了无法识别的线程列表。"));
                foreach (var item in ids.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 } id)
                        continue;
                    missing.Remove(id);
                    _read.Add(id);
                }
                var next = Text(page, "nextCursor");
                if (next != null && next == cursor)
                    throw new InvalidDataException(Loc.Text("Codex 线程分页没有进展。"));
                cursor = next;
            } while (cursor != null);
            foreach (var id in missing) Remove(id);
        }

        private async Task ReconcileAsync()
        {
            // 某些版本会为新线程自动订阅所有在线客户端。解除本连接的详情订阅后仍能收到状态广播。
            foreach (var id in _unsubscribe.ToArray())
            {
                if (_unsubscribe.Remove(id))
                    await CallAsync("thread/unsubscribe", new { threadId = id }).ConfigureAwait(false);
            }

            foreach (var id in _read.ToArray())
            {
                if (!_read.Remove(id)) continue;
                var before = _agents.GetValueOrDefault(id);
                _reading = id;
                _rename = default;
                var reply = await CallAsync("thread/read", new { threadId = id, includeTurns = false }).ConfigureAwait(false);
                if (_reading == null) continue;
                _reading = null;
                // 广播可能在读取期间更新状态；仍要保留线程元数据中的父子关系。
                var thread = Field(reply, "thread");
                var now = _agents.GetValueOrDefault(id);
                if (Text(thread, "id") == id && (before == null || now != null))
                    ReadThread(thread, applyStatus: ReferenceEquals(before, now), applyName: before?.Title == now?.Title);
                if (_rename.ValueKind != JsonValueKind.Undefined) Rename(id, _rename);
                _rename = default;
            }

            // 其他客户端的回合详情可能仅发给订阅者。只核实刚结束的回合，区分正常完成和主动中断。
            foreach (var id in _verify.ToArray())
            {
                if (!_verify.Remove(id)) continue;
                var before = _agents.GetValueOrDefault(id);
                var reply = await CallAsync("thread/turns/list",
                    new { threadId = id, limit = 1, itemsView = "notLoaded" }).ConfigureAwait(false);
                var data = Field(reply, "data");
                if (data.ValueKind == JsonValueKind.Array && data.GetArrayLength() > 0
                    && ReferenceEquals(before, _agents.GetValueOrDefault(id)))
                    Complete(id, data[0]);
            }
        }

        private void Notify(JsonElement message)
        {
            var p = Field(message, "params");
            string? method = Text(message, "method");
            if (method == "thread/started")
            {
                var thread = Field(p, "thread");
                if (Text(thread, "id") is { Length: > 0 } created) _unsubscribe.Add(created);
                ReadThread(thread);
                return;
            }
            if (Text(p, "threadId") is not { Length: > 0 } id) return;

            switch (method)
            {
                case "thread/name/updated":
                    // 首次读线程时记录可能尚未建立。等读完状态，再用最新的改名广播覆盖旧快照。
                    if (id == _reading) _rename = p;
                    else Rename(id, p);
                    break;
                case "thread/status/changed":
                    Update(id, Field(p, "status"));
                    break;
                case "thread/closed":
                    Remove(id);
                    break;
                case "turn/started":
                    SetState(id, PetState.Running);
                    break;
                case "turn/completed":
                    Complete(id, Field(p, "turn"));
                    break;
                case "item/commandExecution/requestApproval":
                case "item/fileChange/requestApproval":
                case "item/permissions/requestApproval":
                case "item/tool/requestUserInput":
                case "mcpServer/elicitation/request":
                    SetState(id, PetState.Waiting);
                    break;
                case "serverRequest/resolved":
                    _read.Add(id);
                    break;
            }
        }

        private void Rename(string id, JsonElement notification)
        {
            if (!_agents.TryGetValue(id, out var agent)) return;
            var name = TaskTitle.Clean(Text(notification, "threadName"));
            if (name == agent.Title) return;
            _agents[id] = agent with { Title = name };
            _changed = true;
        }

        private void ReadThread(JsonElement thread, bool applyStatus = true, bool applyName = true)
        {
            if (Text(thread, "id") is not { Length: > 0 } id) return;
            if (Field(thread, "ephemeral").ValueKind is JsonValueKind.True) _changed |= _ephemeral.Add(id);
            else if (Field(thread, "ephemeral").ValueKind is JsonValueKind.False) _changed |= _ephemeral.Remove(id);
            var source = Field(Field(thread, "source"), "subAgent");
            var parent = Text(thread, "parentThreadId") ?? Text(Field(source, "thread_spawn"), "parent_thread_id");
            var before = _agents.GetValueOrDefault(id);
            var name = applyName ? TaskTitle.Clean(Text(thread, "name")) : before?.Title;
            if (before?.ParentId != parent || before?.Title != name) _changed = true;
            _agents[id] = new(id, before?.State ?? PetState.Idle, parent, name);
            _read.Remove(id);
            if (applyStatus) Update(id, Field(thread, "status"));
        }

        private void Update(string id, JsonElement status)
        {
            switch (Text(status, "type"))
            {
                case "active":
                    var flags = Field(status, "activeFlags");
                    bool waiting = flags.ValueKind == JsonValueKind.Array && flags.EnumerateArray()
                        .Any(f => f.ValueKind == JsonValueKind.String && f.GetString() is "waitingOnApproval" or "waitingOnUserInput");
                    SetState(id, waiting ? PetState.Waiting : PetState.Running);
                    break;
                case "idle":
                case "systemError":
                    if (_agents.TryGetValue(id, out var agent) && agent.State != PetState.Idle)
                        _verify.Add(id);
                    SetState(id, PetState.Idle);
                    break;
                case "notLoaded":
                    Remove(id);
                    break;
            }
        }

        private void SetState(string id, PetState state)
        {
            if (!_agents.TryGetValue(id, out var agent))
            {
                _read.Add(id);
                _unsubscribe.Add(id);
            }
            if (state != PetState.Idle) _verify.Remove(id);
            if (agent?.State != state) _changed = true;
            _agents[id] = new(id, state, agent?.ParentId, agent?.Title);
        }

        private void Complete(string id, JsonElement turn)
        {
            var status = Text(turn, "status");
            var turnId = Text(turn, "id");
            if (status is not ("completed" or "failed" or "interrupted")
                || turnId == null || _lastTurn.GetValueOrDefault(id) == turnId) return;
            _lastTurn[id] = turnId;
            _verify.Remove(id);
            SetState(id, PetState.Idle);
            if (status != "interrupted")
                _results.Add(WithRoot(_agents[id] with { State = status == "failed" ? PetState.Failed : PetState.Completed }));
        }

        private void Remove(string id)
        {
            if (_reading == id) _reading = null;
            if (_agents.Remove(id)) _changed = true;
            _lastTurn.Remove(id);
            _read.Remove(id);
            _unsubscribe.Remove(id);
            _verify.Remove(id);
        }

        private async Task<JsonElement> CallAsync(string method, object parameters)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            int id = ++_sequence;
            await SendAsync(new { id, method, @params = parameters }, deadline.Token).ConfigureAwait(false);
            while (true)
            {
                _incoming ??= ReceiveAsync();
                var message = await _incoming.WaitAsync(deadline.Token).ConfigureAwait(false);
                _incoming = null;
                if (Text(message, "method") != null)
                {
                    Notify(message);
                    continue;
                }
                var responseId = Field(message, "id");
                if (responseId.ValueKind != JsonValueKind.Number || !responseId.TryGetInt32(out var n) || n != id) continue;
                if (Field(message, "error").ValueKind == JsonValueKind.Object && method is "initialize" or "thread/loaded/list")
                    throw new InvalidDataException(Loc.Format($"Codex 拒绝了 {method} 请求，请检查 CLI 版本和连接设置。"));
                return Field(message, "result");
            }
        }

        private Task SendAsync(object message, CancellationToken cancellation)
            => socket.SendAsync(new ArraySegment<byte>(JsonSerializer.SerializeToUtf8Bytes(message)),
                WebSocketMessageType.Text, true, cancellation);

        private async Task<JsonElement> ReceiveAsync()
        {
            using var bytes = new MemoryStream();
            while (true)
            {
                var part = await socket.ReceiveAsync(_buffer.AsMemory(), token).ConfigureAwait(false);
                if (part.MessageType != WebSocketMessageType.Text || bytes.Length + part.Count > 1024 * 1024)
                    throw new IOException(Loc.Text("Codex 连接已关闭或响应格式不受支持。"));
                bytes.Write(_buffer, 0, part.Count);
                if (part.EndOfMessage)
                    return JsonSerializer.Deserialize<JsonElement>(bytes.GetBuffer().AsSpan(0, (int)bytes.Length));
            }
        }

        private static JsonElement Field(JsonElement data, string key)
            => data.ValueKind == JsonValueKind.Object && data.TryGetProperty(key, out var value) ? value : default;
        private static string? Text(JsonElement data, string key)
            => Field(data, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    }
}
