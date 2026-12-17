using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace VPet.Plugin.VPetLink;

internal sealed record PetTool(string name, string description, object inputSchema);
internal sealed record ToolReply(string Text, bool Success = true);
internal sealed class ToolInputException(string message) : IOException(message);

internal sealed class PetMcp : IAsyncDisposable
{
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private sealed record Turn(Func<string, string, string, Task<string>> Invoke, CancellationToken Token)
    {
        internal int Calls;
    }

    private volatile Turn? _turn;
    internal void BeginTurn(Func<string, string, string, Task<string>> invoke, CancellationToken token) =>
        _turn = new(invoke, token);
    internal void EndTurn() => _turn = null;
    private readonly CancellationTokenSource _stop;
    private readonly Task _server;
    private readonly TaskCompletionSource _approved = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _listed;
    internal bool Listed => _listed;
    internal string ConfigJson { get; }
    internal PetTool[] Tools { get; }
    internal string[] ToolNames => Tools.Select(t => t.name).ToArray();
    internal void AcceptClient() => _approved.TrySetResult();

    internal PetMcp(string? command)
    {
        Tools = Definitions().ToArray();
        _server = Task.CompletedTask;
        ConfigJson = "";
        if (command == null)
        {
            _stop = new CancellationTokenSource();
            return;
        }

        var id = Guid.NewGuid().ToString("N");
        ConfigJson = JsonSerializer.Serialize(new { mcpServers = new
        {
            vpet = new { command, args = new[] { HookSetup.BundledRelay, "--pet-mcp", id } }
        } });
        var pipe = new NamedPipeServerStream("VPetLink.Chat." + id, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        _stop = new CancellationTokenSource();
        _server = ServeAsync(pipe, _stop.Token);
    }

    private static IEnumerable<PetTool> Definitions()
    {
        static PetTool Tool(string name, string description, params (string Key, object Schema)[] fields)
            => new(name, description, new
            {
                type = "object", properties = fields.ToDictionary(f => f.Key, f => f.Schema),
                required = fields.Select(f => f.Key).ToArray(), additionalProperties = false
            });
        var title = new { type = "string", maxLength = 72, minLength = 1 };
        yield return Tool("get_pet_state", "查看这只桌宠当前的养成状态、体力、心情和好感。");
        yield return Tool("pet_react", "本轮主人和桌宠有直接互动时，选择一次对应的预设反应。greet 问好，meal 关心吃饭，drink 关心喝水，play 邀玩，sleep 问困，health 问身体，mood 问心情，level 问等级。回复成功后结算。",
                ("name", new { type = "string", @enum = PetDialogue.Topics.Keys.ToArray() }));
        yield return Tool("list_sessions", "查询本宠绑定的 Agent 和当前会话状态。");
        yield return Tool("list_notes", "列出本宠的笔记名。");
        yield return Tool("read_note", "按名称读取一条本宠笔记。", ("name", title));
        yield return Tool("write_note", "仅在主人明确要求记录时保存一条本宠笔记，同名覆盖。", ("name", title),
                ("text", new { type = "string", minLength = 1, maxLength = 4000 }));

        var content = new { type = "string", minLength = 1, maxLength = 4000 };
        var keyword = new { type = "string", minLength = 1, maxLength = 128 };
        var optional = new { type = "string", maxLength = 72 };
        yield return Tool("memory_read", "读本宠 Memory.md，name 为章节名，空串读全文，最多 4000 字。", ("name", optional));
        yield return Tool("memory_search", "按关键词 name 查阅本宠记忆。", ("name", keyword));
        yield return Tool("memory_append", "把长期有用的事实 text 加到记忆章节 name。核心记忆章节在新窗口自动读取。", ("name", title), ("text", content));
        yield return Tool("memory_edit", "将记忆中唯一匹配的原文 name 更新为 text。", ("name", content), ("text", content));
        yield return Tool("memory_forget", "按主人要求删除记忆中唯一匹配的原文 name。", ("name", content));
        yield return Tool("window_current", "查询当前桌宠对话窗口、时间、轮数与最近用量。");
        yield return Tool("window_recent", "读取本宠最近三组成功问答。");
        yield return Tool("window_list", "按最近时间列出本宠窗口。name 日期 YYYY-MM-DD，text 页码，空串代表不限日期、第一页。", ("name", optional), ("text", optional));
        yield return Tool("window_search", "按关键词 name 检索本宠历史问答。text 为 YYYY-MM-DD，空串代表不限日期。", ("name", keyword), ("text", optional));
        yield return Tool("window_read", "按窗口编号 name 读取三组问答。text 为起始轮号，从 1 开始，空串代表开头。", ("name", title), ("text", optional));
    }

    internal async Task<ToolReply> CallAsync(string? tool, JsonElement arguments)
    {
        if (tool == null || !Tools.Any(t => t.name == tool) || arguments.ValueKind != JsonValueKind.Object)
            return new(Loc.Text("工具或参数不可用。"), false);
        var turn = _turn;
        if (turn == null || turn.Token.IsCancellationRequested) return new(Loc.Text("当前没有进行中的对话。"), false);
        var fields = arguments.EnumerateObject().ToArray();
        bool usesName = tool is not ("window_current" or "window_recent" or "list_sessions" or "list_notes" or "get_pet_state");
        bool usesText = tool is "write_note" or "memory_append" or "memory_edit" or "window_list" or "window_search" or "window_read";
        if (fields.Any(f => f.Value.ValueKind != JsonValueKind.String ||
                !(f.Name == "name" && usesName || f.Name == "text" && usesText))
            || fields.Select(f => f.Name).Distinct().Count() != fields.Length)
            return new(Loc.Text("请检查工具参数。"), false);
        string Read(string key) => arguments.TryGetProperty(key, out var value) ? value.GetString()! : "";
        string name = Read("name"), text = Read("text");
        int limit = tool switch
        {
            "memory_forget" or "memory_edit" => 4000, "memory_search" or "window_search" => 128, _ => 72
        };
        bool body = tool is "write_note" or "memory_append" or "memory_edit";
        if (usesName && name.Length == 0 && tool is not ("memory_read" or "window_list") ||
            name.Length > limit || (body ? text.Length is 0 or > 4000 : text.Length > 72))
            return new(Loc.Text("请检查工具参数。"), false);
        if (Interlocked.Increment(ref turn.Calls) > 8) return new(Loc.Text("本轮工具调用已达上限。"), false);
        try
        {
            // 已入队的旧请求不得继承下一轮的投递权限。
            var task = await _dispatcher.InvokeAsync(() => ReferenceEquals(_turn, turn)
                ? turn.Invoke(tool, name, text) : throw new IOException(), DispatcherPriority.Normal, turn.Token);
            return new(await task);
        }
        catch (ToolInputException e) { return new(e.Message, false); }
        catch (IOException) { return new(Loc.Text("本轮无法执行这项操作，请核对当前状态和工具参数。"), false); }
        catch (Exception e) when (e is not OperationCanceledException) { return new(Loc.Text("桌宠工具暂时不可用。"), false); }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken token)
    {
        using (pipe)
        try
        {
            await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
            using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true)
                { AutoFlush = true, NewLine = "\n" };
            bool initialized = false;
            var serverInfo = new { name = "vpet", version = typeof(PetMcp).Assembly.GetName().Version!.ToString(3) };
            var capabilities = new { tools = new { } };
            string[] supported = ["2026-07-28", "2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"];
            while (await reader.ReadLineAsync(token).ConfigureAwait(false) is { Length: <= 65536 } line)
            {
                using var document = JsonDocument.Parse(line);
                var request = document.RootElement;
                if (!request.TryGetProperty("id", out var id)) continue;
                if (id.ValueKind is not (JsonValueKind.String or JsonValueKind.Number) ||
                    !request.TryGetProperty("jsonrpc", out var version) || version.GetString() != "2.0") break;
                request.TryGetProperty("params", out var p);
                // 新版通过每次请求的元数据协商，旧版在 stdio 连接上初始化一次。
                string? requested = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("_meta", out var meta)
                    && meta.ValueKind == JsonValueKind.Object && meta.TryGetProperty("io.modelcontextprotocol/protocolVersion", out var v)
                    ? v.GetString() : null;
                bool modern = requested == supported[0];
                if (requested != null && !modern)
                {
                    var error = new { code = -32022, message = "Unsupported protocol version", data = new { supported, requested } };
                    await writer.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, error }).AsMemory(), token);
                    continue;
                }
                object? result = null;
                switch (request.GetProperty("method").GetString())
                {
                    case "server/discover" when modern:
                        result = new
                        {
                            supportedVersions = supported, capabilities,
                            _meta = new Dictionary<string, object> { ["io.modelcontextprotocol/serverInfo"] = serverInfo }
                        };
                        break;
                    case "initialize" when !initialized && !modern:
                        var offered = p.GetProperty("protocolVersion").GetString();
                        initialized = true;
                        result = new
                        {
                            protocolVersion = supported.Skip(1).Contains(offered) ? offered : supported[1],
                            capabilities, serverInfo
                        };
                        break;
                    case "ping": result = new { }; break;
                    case "tools/list" when initialized || modern:
                        _listed = true;
                        result = new { tools = Tools };
                        break;
                    case "tools/call" when initialized || modern:
                        // 客户端先枚举工具，宿主核对本轮的实际权限后才放行工具请求。
                        await _approved.Task.WaitAsync(token).ConfigureAwait(false);
                        var reply = await CallAsync(p.GetProperty("name").GetString(),
                            p.TryGetProperty("arguments", out var args) ? args : JsonSerializer.SerializeToElement(new { }));
                        result = new { content = new[] { new { type = "text", text = reply.Text } }, isError = !reply.Success };
                        break;
                }
                if (modern && result != null)
                {
                    var payload = JsonSerializer.SerializeToNode(result)!.AsObject();
                    payload["resultType"] = "complete";
                    result = payload;
                }
                var response = result == null
                    ? JsonSerializer.Serialize(new { jsonrpc = "2.0", id, error = new { code = -32601, message = "Method not found" } })
                    : JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result });
                await writer.WriteLineAsync(response.AsMemory(), token).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or JsonException or
            KeyNotFoundException or InvalidOperationException) { }
        finally { _listed = false; }
    }

    public async ValueTask DisposeAsync()
    {
        EndTurn();
        _stop.Cancel();
        await _server;
        _stop.Dispose();
    }
}
