using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace VPet.Plugin.VPetLink;

internal sealed class OpenCodeObserver
{
    internal static bool ValidAddress(string address) => address == "" ||
        Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme == "http" &&
        IPAddress.TryParse(uri.Host, out var ip) && IPAddress.IsLoopback(ip) &&
        uri.Port > 0 && uri.UserInfo.Length == 0 && uri.PathAndQuery == "/" && uri.Fragment.Length == 0;

    internal async Task RunAsync(string address, Action<HarnessFrame> publish, CancellationToken token)
    {
        using var client = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false, UseProxy = false, UseCookies = false
        }) { Timeout = TimeSpan.FromSeconds(8) };
        try
        {
            if (address == "")
                await DiscoverAsync(client, token);
            else if (ValidAddress(address))
                client.BaseAddress = new Uri(address);
            else
                throw new IOException(Loc.Text("请填写 OpenCode 的本机回环地址。"));

            await new Session(client, publish, token).ObserveAsync();
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new IOException(Loc.Text("OpenCode 未授权，请使用本机共享服务自动连接。"));
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new IOException(Loc.Text("未找到 OpenCode V2 的会话接口，请检查服务版本。"));
        }
        catch (Exception ex) when (!token.IsCancellationRequested &&
            ex is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException)
        {
            throw new IOException(Loc.Text("无法读取 OpenCode V2 状态，请确认本机服务正在运行。"));
        }
    }

    internal static async Task DiscoverAsync(HttpClient client, CancellationToken token)
    {
        var state = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
        if (string.IsNullOrEmpty(state))
            state = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "state");
        // OpenCode V2 的共享服务注册信息只用于当前连接。
        int pid;
        try
        {
            string path = Path.Combine(state, "opencode", "service.json");
            using var file = File.OpenRead(path);
            using var registration = await JsonDocument.ParseAsync(file, cancellationToken: token);
            var info = registration.RootElement;
            if (Text(info, "url") is not { Length: > 0 } url || !ValidAddress(url) ||
                !info.TryGetProperty("pid", out var process) || !process.TryGetInt32(out pid) || pid <= 0)
                throw new InvalidDataException();
            client.BaseAddress = new Uri(url);
            if (Text(info, "password") is { } password)
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
                    Convert.ToBase64String(Encoding.UTF8.GetBytes("opencode:" + password)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            throw new IOException(Loc.Text("未找到可用的 OpenCode V2 共享服务，请先打开 OpenCode。"));
        }

        using var health = JsonDocument.Parse(await client.GetByteArrayAsync("/api/info", token));
        if (!health.RootElement.TryGetProperty("pid", out var server) || !server.TryGetInt32(out int actual) || actual != pid)
            throw new IOException(Loc.Text("OpenCode 共享服务已切换，等待重新连接。"));
    }

    private static string? Text(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private sealed class Session(HttpClient client, Action<HarnessFrame> publish, CancellationToken token)
    {
        private const string Events = "/api/event?types=session.execution.started&types=session.execution.succeeded" +
            "&types=session.execution.failed&types=session.execution.interrupted&types=permission.asked" +
            "&types=permission.replied&types=form.created&types=form.replied&types=form.cancelled&types=session.renamed";
        private Dictionary<string, AgentStatus> _active = new();

        internal async Task ObserveAsync()
        {
            // 先订阅再校准，读取快照期间到达的事件由同一条流按顺序交付。
            using var stream = await client.GetStreamAsync(Events, token);
            using var reader = new StreamReader(stream);
            Task<string?>? incoming = null;
            var refresh = Task.CompletedTask;
            while (!token.IsCancellationRequested)
            {
                if (refresh.IsCompleted)
                {
                    await RestoreAsync();
                    refresh = Task.Delay(TimeSpan.FromSeconds(30), token);
                }
                incoming ??= reader.ReadLineAsync(token).AsTask();
                if (await Task.WhenAny(incoming, refresh) == refresh) continue;
                var line = await incoming ?? throw new IOException(Loc.Text("OpenCode 事件流已断开。"));
                incoming = null;
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                using var message = JsonDocument.Parse(line.AsMemory(5));
                await NotifyAsync(message.RootElement);
            }
        }

        private async Task RestoreAsync()
        {
            var snapshot = await ReadAsync("/api/session/active");
            if (snapshot.ValueKind != JsonValueKind.Object) throw new IOException(Loc.Text("OpenCode 会话列表格式不兼容。"));
            // 同一批子代理共享父级元数据，下一轮校准重新读取，补回漏掉的改名事件。
            var metadata = new Dictionary<string, JsonElement>();
            var current = new Dictionary<string, AgentStatus>();
            foreach (var entry in snapshot.EnumerateObject())
                if (Text(entry.Value, "type") == "running" && await CurrentAsync(entry.Name, metadata) is { } member)
                    current[entry.Name] = member;
            _active = current;
            publish(new(_active.Values.ToArray(), []));
        }

        private async Task NotifyAsync(JsonElement message)
        {
            if (!message.TryGetProperty("data", out var data)) return;
            var type = Text(message, "type");
            if (type == "form.created" && data.TryGetProperty("form", out var form)) data = form;
            if (Text(data, "sessionID") is not { Length: > 0 } id) return;

            AgentStatus[] results = [];
            switch (type)
            {
                case "session.execution.started":
                    if (await CurrentAsync(id) is not { } current) return;
                    _active[id] = current;
                    break;
                case "session.renamed":
                    if (Text(data, "title") is not { } name) return;
                    var title = TaskTitle.Clean(name);
                    bool changed = false;
                    if (_active.TryGetValue(id, out var renamed) && renamed.Title != title)
                    {
                        _active[id] = renamed with { Title = title };
                        changed = true;
                    }
                    foreach (var (key, member) in _active)
                        if (member.ParentId == id && member.RootTitle != title)
                        {
                            _active[key] = member with { RootTitle = title };
                            changed = true;
                        }
                    if (!changed) return;
                    break;
                case "session.execution.interrupted":
                case "session.execution.failed":
                case "session.execution.succeeded":
                    if (!_active.Remove(id, out var finished)) return;
                    if (type != "session.execution.interrupted")
                        results = [finished with { State = type == "session.execution.failed" ? PetState.Failed : PetState.Completed }];
                    break;
                case "permission.asked" or "permission.replied" or "form.created" or "form.replied" or "form.cancelled":
                    if (!_active.TryGetValue(id, out var agent)) return;
                    _active[id] = agent with { State = await StateAsync(id) };
                    break;
                default:
                    return;
            }
            publish(new(_active.Values.ToArray(), results));
        }

        private string? PreviousTitle(string id) => _active.TryGetValue(id, out var member)
            ? member.Title : _active.Values.FirstOrDefault(a => a.ParentId == id)?.RootTitle;

        private async Task<AgentStatus?> CurrentAsync(string id, Dictionary<string, JsonElement>? batch = null)
        {
            // 嵌套子会话仍归入根会话，已结束的父会话可通过元数据继续追溯。
            var root = id;
            string? title = null, rootTitle = null;
            var seen = new HashSet<string> { id };
            while (seen.Count <= 32)
            {
                if (batch == null || !batch.TryGetValue(root, out var info))
                {
                    info = await ReadAsync(SessionPath(root));
                    batch?.TryAdd(root, info);
                }
                if (OpenCodeChat.IsPetSession(info) || root == id && info.ValueKind != JsonValueKind.Object)
                    return null;
                // 元数据可能暂缺标题，沿用同一活跃会话的最后值。显式空串仍清除名称。
                rootTitle = Text(info, "title") is { } name ? TaskTitle.Clean(name) : PreviousTitle(root);
                if (root == id) title = rootTitle;
                if (Text(info, "parentID") is not { Length: > 0 } parent || !seen.Add(parent)) break;
                if (batch == null && _active.TryGetValue(parent, out var ancestor))
                {
                    root = ancestor.ParentId ?? ancestor.Id;
                    rootTitle = ancestor.ParentId == null ? ancestor.Title : ancestor.RootTitle;
                    break;
                }
                root = parent;
            }
            return new(id, await StateAsync(id), root == id ? null : root, title, root == id ? null : rootTitle);
        }

        private static string SessionPath(string id) => id is "" or "." or ".."
            ? throw new IOException(Loc.Text("OpenCode 会话标识无效。")) : "/api/session/" + Uri.EscapeDataString(id);

        private async Task<PetState> StateAsync(string id)
        {
            static bool Pending(JsonElement data) => data.ValueKind == JsonValueKind.Array && data.GetArrayLength() > 0;
            var path = SessionPath(id);
            return Pending(await ReadAsync(path + "/permission")) || Pending(await ReadAsync(path + "/form"))
                ? PetState.Waiting : PetState.Running;
        }

        private async Task<JsonElement> ReadAsync(string path)
        {
            using var response = await client.GetAsync(path, token);
            if (response.StatusCode == HttpStatusCode.NotFound && path != "/api/session/active") return default;
            response.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
            if (!doc.RootElement.TryGetProperty("data", out var data))
                throw new IOException(Loc.Text("OpenCode 状态格式不兼容。"));
            return data.Clone();
        }
    }
}
