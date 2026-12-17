using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace VPet.Plugin.VPetLink;

internal sealed class OpenCodeChat(string address, string directory, Guid window, string? savedId, string model) : IDisposable
{
    private static string Restricted => Loc.Text("无法确认 OpenCode 桌宠专用会话的归属或工具权限。请检查 V2 服务版本，或新建对话。");
    private static string Incomplete => Loc.Text("OpenCode 没有返回与本次输入匹配的完整回复，请检查桌宠专用会话。");
    private readonly string _owner = window.ToString("N");
    private readonly CancellationTokenSource _stop = new();
    private bool _submitted;
    public bool Submitted => _submitted;
    internal string? SessionId { get; private set; } = savedId;
    internal JsonElement? Usage { get; private set; }
    internal string? ActualModel { get; private set; }
    internal ContextUsage? Context { get; private set; }

    private static JsonElement Field(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) ? value : default;
    private static string? Text(JsonElement item, string key) =>
        Field(item, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    private static bool Empty(JsonElement items) => items.ValueKind == JsonValueKind.Array && items.GetArrayLength() == 0;
    private static bool Has(JsonElement item, string key) =>
        Field(item, key).ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);

    internal static bool IsPetSession(JsonElement info) =>
        Guid.TryParseExact(Text(Field(info, "metadata"), "vpetLinkWindow"), "N", out _);

    private static string? ModelKey(JsonElement entry) =>
        Text(entry, "providerID") is { Length: > 0 } provider && !provider.Contains('/') &&
        Text(entry, "id") is { Length: > 0 } id ? provider + "/" + id : null;

    internal static string Provider(string key)
    {
        var slash = key.IndexOf('/');
        if (slash <= 0 || slash == key.Length - 1 || key.Any(char.IsControl) ||
            string.IsNullOrWhiteSpace(key[..slash]) || string.IsNullOrWhiteSpace(key[(slash + 1)..]))
            throw new IOException(Loc.Text("请选择 OpenCode 的提供方和模型。"));
        return key[..slash];
    }

    private static string SessionDirectory(string directory)
    {
        var root = Directory.CreateDirectory(Path.Combine(directory, "opencode"));
        if (root.Attributes.HasFlag(FileAttributes.ReparsePoint) || root.EnumerateFileSystemInfos().Any())
            throw new IOException(Loc.Text("OpenCode 桌宠专用目录需要保持为空。"));
        return root.FullName;
    }

    internal static async Task<string> DefaultModelAsync(string address, string directory, CancellationToken token)
    {
        string problem = Loc.Text("无法确认 OpenCode 默认模型的提供方，请在对话框中选择具体模型。");
        try
        {
            var root = SessionDirectory(directory);
            var path = "/api/model/default?location[directory]=" + Uri.EscapeDataString(root);
            using var client = await OpenCodeWork.ConnectAsync(address, token);
            using var response = await client.GetAsync(path, token);
            if (response.StatusCode != HttpStatusCode.OK) throw new IOException(problem);
            var result = JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsByteArrayAsync(token));
            if (!SameDirectory(Field(result, "location"), root)) throw new IOException(problem);
            return ModelKey(Field(result, "data")) ?? throw new IOException(problem);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException) { throw new IOException(problem); }
    }

    internal static async Task<ChatModel[]> ListModelsAsync(string address, CancellationToken token)
    {
        using var client = await OpenCodeWork.ConnectAsync(address, token);
        using var response = await client.GetAsync("/api/model", token);
        if (response.StatusCode != HttpStatusCode.OK) throw new IOException(Loc.Text("请检查 OpenCode V2 服务的模型列表。"));
        var list = Field(JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsByteArrayAsync(token)), "data");
        if (list.ValueKind != JsonValueKind.Array) return [];
        var rows = new List<ChatModel>();
        foreach (var entry in list.EnumerateArray())
        {
            if (ModelKey(entry) is not { } key) continue;
            rows.Add(new(key, Text(entry, "name") is { Length: > 0 } name
                ? $"{name} · {Text(entry, "providerID")}" : key, [], null));
        }
        return rows.DistinctBy(row => row.Id).ToArray();
    }

    private async Task SelectModelAsync(HttpClient client, string path, string directoryPath, CancellationToken token)
    {
        var body = new { model = new { providerID = Provider(model), id = model[(model.IndexOf('/') + 1)..] } };
        using var content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        using var response = await client.PostAsync(path + "/model", content, token);
        if (response.StatusCode != HttpStatusCode.NoContent) throw new IOException(Loc.Text("OpenCode 无法切换到指定模型。"));
        var session = Field(await RequestAsync(client, path, token), "data");
        CheckOwner(session, directoryPath);
        if (ModelKey(Field(session, "model")) != model) throw new IOException(Loc.Text("OpenCode 尚未确认选中的模型。"));
    }

    private async Task ReadWindowAsync(HttpClient client, string path, CancellationToken token)
    {
        // 窗口读数是最近一次请求的实测输入和服务端限制，单独读取失败不应丢掉已完成的回答。
        Context = null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            var info = Field(await RequestAsync(client, path, timeout.Token), "data");
            var counters = Field(info, "window");
            if (Text(info, "sessionID") != SessionId) return;
            var key = ModelKey(Field(counters, "model"));
            if (key != null && ActualModel != null && key != ActualModel) return;
            ActualModel ??= key;
            if (Field(counters, "measured") is { ValueKind: JsonValueKind.Number } count &&
                count.TryGetInt64(out var used) && used > 0 &&
                Field(counters, "limit") is { ValueKind: JsonValueKind.Number } size &&
                size.TryGetInt64(out var capacity) && capacity > 0)
                Context = new ContextUsage(used, capacity);
        }
        catch (Exception e) when (e is IOException or JsonException or HttpRequestException or OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
        }
    }

    internal async Task<string> GenerateAsync(string prompt, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);
        var cancel = linked.Token;
        try
        {
            using var client = await OpenCodeWork.ConnectAsync(address, cancel);
            var root = SessionDirectory(directory);

            // 上下文接口仅在位置已加载时返回实际工具快照，冷启动时先显式解析本宠目录。
            var location = await RequestAsync(client, "/api/location?location[directory]=" +
                Uri.EscapeDataString(root), cancel);
            if (!SameDirectory(location, root)) throw new IOException(Restricted);
            var metadata = new { vpetLinkWindow = _owner };
            bool fresh = SessionId == null;
            if (fresh)
            {
                var created = await RequestAsync(client, "/api/session", cancel, new
                {
                    title = Loc.Text("萝莉链接 · 桌宠对话"), agent = "build", location = new { directory = root },
                    metadata, permissions = new[] { new { action = "*", resource = "*", effect = "deny" } }
                });
                SessionId = Text(Field(created, "data"), "id");
            }
            if (!OpenCodeWork.ValidSessionId(SessionId)) throw new IOException(Restricted);
            var path = "/api/session/" + SessionId;
            var auxiliary = "/api/experimental/session/" + SessionId;
            var session = Field(await RequestAsync(client, path, cancel, resume: !fresh && !_submitted), "data");
            CheckOwner(session, root);
            if (Has(Field(session, "time"), "archived"))
            {
                if (!fresh && !_submitted) throw new ThreadUnavailableException();
                throw new IOException(Incomplete);
            }
            if (!Empty(Field(await RequestAsync(client, path + "/inbox", cancel), "data")))
                throw new IOException(Loc.Text("OpenCode 桌宠专用会话还有待处理的消息，请稍后再试。"));
            var history = path + "/message?order=desc&limit=16";
            var messages = Field(await RequestAsync(client, history, cancel), "data");
            if (fresh)
            {
                if (!Empty(messages)) throw new IOException(Restricted);
            }
            else
                ReadReply(messages, null);

            // 默认模型也固定到本窗口解析出的提供方，避免服务端更换默认值时跨供应商续聊。
            if (ModelKey(Field(session, "model")) != model)
                await SelectModelAsync(client, path, root, cancel);

            // 单独核对规则与实际工具列表，不能把 estimated 的空数组当作权限证明。
            var contextPath = auxiliary + "/context/usage?topItems=1";
            var usage = Field(await RequestAsync(client, contextPath, cancel), "data");
            var snapshot = Field(usage, "prompt");
            if (Text(usage, "sessionID") != SessionId || Text(snapshot, "source") != "live" || !Empty(Field(snapshot, "tools")))
                throw new IOException(Restricted);

            var id = "msg_" + Guid.NewGuid().ToString("N");
            _submitted = true;
            var receipt = Field(await RequestAsync(client, path + "/prompt", cancel, new
            {
                id, text = prompt, metadata, delivery = "queue"
            }), "data");
            if (Text(receipt, "id") != id || Text(receipt, "sessionID") != SessionId ||
                Text(receipt, "type") != "user" || Text(receipt, "delivery") != "queue") throw new IOException(Incomplete);

            using var wait = await client.PostAsync(auxiliary + "/wait", null, cancel);
            if (wait.StatusCode != HttpStatusCode.NoContent) throw new IOException(Incomplete);
            var answer = ReadReply(Field(await RequestAsync(client, history, cancel), "data"), id);
            await ReadWindowAsync(client, contextPath, cancel);
            return answer;
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            throw new IOException(Loc.Text("OpenCode 请求超时，请检查本机服务。"));
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or InvalidOperationException or FormatException)
        {
            throw new IOException(_submitted ? Incomplete : Restricted);
        }
    }

    private static bool SameDirectory(JsonElement location, string root) =>
        Text(location, "directory") is { } path && Path.IsPathFullyQualified(path) &&
        string.Equals(Path.TrimEndingDirectorySeparator(path).Replace('/', '\\'), root, StringComparison.OrdinalIgnoreCase);

    private void CheckOwner(JsonElement info, string root)
    {
        var rules = Field(info, "permissions");
        if (Text(info, "id") != SessionId || Text(Field(info, "metadata"), "vpetLinkWindow") != _owner ||
            Text(info, "agent") != "build" || !SameDirectory(Field(info, "location"), root) ||
            Has(info, "parentID") || Has(info, "fork") || Has(info, "revert") ||
            rules.ValueKind != JsonValueKind.Array || rules.GetArrayLength() != 1 ||
            Text(rules[0], "action") != "*" || Text(rules[0], "resource") != "*" || Text(rules[0], "effect") != "deny")
            throw new IOException(Restricted);
    }

    private string ReadReply(JsonElement messages, string? expected)
    {
        if (messages.ValueKind != JsonValueKind.Array || messages.GetArrayLength() == 0 ||
            Text(messages[0], "type") != "idle" || Text(messages[0], "outcome") != "succeeded")
            throw new IOException(Incomplete);

        // 倒序读取最近的完整回合，避免把其他客户端的输入或上一轮回复当作本次结果。
        string? answer = null;
        foreach (var message in messages.EnumerateArray().Skip(1))
        {
            switch (Text(message, "type"))
            {
                case "system" or "compaction":
                    continue;
                case "assistant" when answer == null:
                    if (Has(message, "error") || Field(message, "content") is not { ValueKind: JsonValueKind.Array } content ||
                        content.EnumerateArray().Any(p => Text(p, "type") is not ("text" or "reasoning")))
                        throw new IOException(Incomplete);
                    answer = string.Concat(content.EnumerateArray().Where(p => Text(p, "type") == "text")
                        .Select(p => Text(p, "text")));
                    if (expected != null)
                    {
                        ActualModel = ModelKey(Field(message, "model"));
                        Usage = Field(message, "tokens") is { ValueKind: JsonValueKind.Object } tokens ? tokens : null;
                    }
                    break;
                case "user" when !string.IsNullOrWhiteSpace(answer):
                    if (Text(Field(message, "metadata"), "vpetLinkWindow") != _owner ||
                        expected != null && Text(message, "id") != expected) throw new IOException(Incomplete);
                    return answer;
                default:
                    throw new IOException(Incomplete);
            }
        }
        throw new IOException(Incomplete);
    }

    private async Task<JsonElement> RequestAsync(HttpClient client, string path, CancellationToken token,
        object? input = null, bool resume = false)
    {
        using var request = new HttpRequestMessage(input == null ? HttpMethod.Get : HttpMethod.Post, path);
        if (input != null)
            request.Content = new StringContent(JsonSerializer.Serialize(input), Encoding.UTF8, "application/json");
        using var response = await client.SendAsync(request, token);
        if (response.StatusCode == HttpStatusCode.NotFound && resume)
        {
            var error = JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsByteArrayAsync(token));
            if (Text(error, "_tag") == "SessionNotFoundError" && Text(error, "sessionID") == SessionId)
                throw new ThreadUnavailableException();
        }
        if (response.StatusCode != HttpStatusCode.OK)
            throw new IOException(_submitted ? Incomplete : Restricted);
        return JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsByteArrayAsync(token));
    }

    public void Dispose()
    {
        _stop.Cancel();
        _stop.Dispose();
    }
}
