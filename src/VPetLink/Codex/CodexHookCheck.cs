using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace VPet.Plugin.VPetLink;

internal sealed record HookReview(string Summary, string Message, bool Verified = false);

internal static class CodexHookCheck
{
    private static string Review => Loc.Text("请打开 Codex「设置 → 钩子」，核对 VPetLink.Hooks.dll 的来源，确认信任并启用后再检查。");
    internal static HookReview Unknown => new(Loc.Text("钩子信任状态未核实"), Loc.Text("无法核实当前通道的信任状态。") + Review);

    internal static async Task<HookReview> CheckAsync(string channel, CancellationToken token, bool selfTest = true)
    {
        token.ThrowIfCancellationRequested();
        if (!HookConfiguration.ValidChannel(channel)) return new(Loc.Text("钩子通道无效"), Loc.Text("请检查 Codex 钩子通道名。"));
        try
        {
            var item = HookSetup.InspectFor(SourceKind.Hooks).FirstOrDefault(h =>
                h.Binding.Address == "" || h.Binding.Address.Equals(channel, StringComparison.OrdinalIgnoreCase));
            if (item == null) return new(Loc.Text("未找到本机钩子"), Loc.Text("未找到当前通道，请在 Codex 端核对钩子配置。"));
            if (!item.CanEdit || item.NeedsRepair)
                return new(item.Status, item.Status + Loc.Text("。请在「清理」页核对 Codex 钩子。"));
            if (selfTest) await RelayRuntime.CheckAsync(HookSetup.Relay, token).ConfigureAwait(false);
            var results = await InspectAsync([item], token).ConfigureAwait(false);
            return results.GetValueOrDefault(channel, Unknown);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            return new(Loc.Text("转发器检查失败"), ex.Message);
        }
        catch (UnauthorizedAccessException) { return new(Loc.Text("无法读取钩子配置"), Loc.Text("请检查 hooks.json 的访问权限。")); }
    }

    // 同一份用户配置可能注册多个通道。一次查询后逐个核对，避免每条记录启动一个进程。
    internal static async Task<Dictionary<string, HookReview>> InspectAsync(IEnumerable<HookInstall> hooks, CancellationToken token)
    {
        var results = new Dictionary<string, HookReview>(StringComparer.OrdinalIgnoreCase);
        var targets = hooks.Where(h => h.Binding.Source == SourceKind.Hooks && h.CanEdit && !h.NeedsRepair &&
            !string.IsNullOrEmpty(h.Command)).ToArray();
        if (targets.Length == 0) return results;
        foreach (var item in targets) results[item.Binding.Address] = Unknown;
        string directory = Path.GetDirectoryName(targets[0].File)!;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(7));
        try
        {
            deadline.Token.ThrowIfCancellationRequested();
            JsonElement entry;
            try
            {
                // 独立桌面端通常没有共享套接字，直接向本机 CLI 查询当前用户配置。
                entry = await QueryLocalAsync(directory, deadline.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is FileNotFoundException or Win32Exception or EndOfStreamException)
            {
                deadline.Token.ThrowIfCancellationRequested();
                entry = await QuerySharedAsync(directory, deadline.Token).ConfigureAwait(false);
            }
            foreach (var item in targets) results[item.Binding.Address] = Describe(entry, item.File, item.Command!);
        }
        catch (Exception) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
        catch (Exception ex) when (ex is IOException or Win32Exception or WebSocketException or HttpRequestException
            or OperationCanceledException or JsonException or InvalidOperationException or KeyNotFoundException
            or IndexOutOfRangeException or ArgumentException or UnauthorizedAccessException or NotSupportedException)
        {
            // 查询不可用时保留未核实状态，配置文件完整不能证明命令已获信任。
        }
        return results;
    }

    private static HookReview Describe(JsonElement entry, string file, string command)
    {
        if (entry.GetProperty("errors").GetArrayLength() != 0) return Unknown;
        var remaining = new HashSet<string>(HookConfiguration.Events, StringComparer.OrdinalIgnoreCase);
        int modified = 0, untrusted = 0, disabled = 0;
        var affected = new List<string>();
        foreach (var hook in entry.GetProperty("hooks").EnumerateArray())
        {
            if (hook.GetProperty("source").GetString() != "user" ||
                hook.GetProperty("handlerType").GetString() != "command" ||
                !string.Equals(hook.GetProperty("sourcePath").GetString(), file, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(hook.GetProperty("command").GetString(), command, StringComparison.Ordinal))
                continue;
            string name = hook.GetProperty("eventName").GetString()!;
            if (!remaining.Remove(name) ||
                hook.TryGetProperty("matcher", out var matcher) && !string.IsNullOrEmpty(matcher.GetString()))
                return Unknown;
            bool enabled = hook.GetProperty("enabled").GetBoolean();
            if (!enabled) disabled++;
            switch (hook.GetProperty("trustStatus").GetString())
            {
                case "modified": modified++; break;
                case "untrusted": untrusted++; break;
                case "trusted" or "managed":
                    if (enabled) continue;
                    break;
                default: return Unknown;
            }
            affected.Add(name);
        }
        if (remaining.Count != 0) return Unknown;
        int total = HookConfiguration.Events.Length;
        if (affected.Count == 0)
            return new(Loc.Format($"{total} 个钩子已信任"), Loc.Format($"本机 Codex 已信任并启用此通道的全部 {total} 个钩子。"), true);
        var details = new List<string>();
        if (modified > 0) details.Add(Loc.Format($"{modified} 个命令已变更，需重新信任"));
        if (untrusted > 0) details.Add(Loc.Format($"{untrusted} 个钩子未信任"));
        if (disabled > 0) details.Add(Loc.Format($"{disabled} 个钩子已停用"));
        string summary = affected.Count + "/" + total + Loc.Text(" 个钩子") +
            (modified == affected.Count ? Loc.Text("需重新信任") : untrusted == affected.Count ? Loc.Text("未信任") :
                disabled == affected.Count ? Loc.Text("已停用") : Loc.Text("待确认"));
        if (affected.Count < total) details.Add(Loc.Text("涉及 ") + string.Join(Loc.ListSeparator, affected));
        var separator = Loc.Language == "en" ? ". " : "。";
        return new(summary, string.Join(separator, details) + separator + Review);
    }

    private static async Task<JsonElement> QueryLocalAsync(string directory, CancellationToken token)
    {
        using var server = CodexProxyStream.OpenInspector(directory);
        using var stop = token.Register(server.Dispose);
        using var reader = new StreamReader(server, Encoding.UTF8, false, 8192, leaveOpen: true);
        var entry = await ListAsync(directory, SendAsync, ReceiveAsync).ConfigureAwait(false);
        server.FinishInspection();
        return entry;

        async Task SendAsync(object message) =>
            await server.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message) + "\n"), token).ConfigureAwait(false);

        async Task<JsonElement> ReceiveAsync()
        {
            var line = await reader.ReadLineAsync(token).ConfigureAwait(false) ?? throw new EndOfStreamException();
            if (line.Length > 1024 * 1024) throw new IOException();
            return JsonSerializer.Deserialize<JsonElement>(line);
        }
    }

    private static async Task<JsonElement> ListAsync(string directory, Func<object, Task> send, Func<Task<JsonElement>> receive)
    {
        await send(new { id = 1, method = "initialize", @params = new
        {
            clientInfo = new { name = "vpet_link", version = typeof(CodexHookCheck).Assembly.GetName().Version!.ToString(3) },
            capabilities = new { experimentalApi = true }
        } }).ConfigureAwait(false);
        await ResultAsync(1).ConfigureAwait(false);
        await send(new { method = "initialized" }).ConfigureAwait(false);
        await send(new { id = 2, method = "hooks/list", @params = new { cwds = new[] { directory } } }).ConfigureAwait(false);
        return (await ResultAsync(2).ConfigureAwait(false)).GetProperty("data")[0];

        async Task<JsonElement> ResultAsync(int id)
        {
            while (true)
            {
                var root = await receive().ConfigureAwait(false);
                if (!root.TryGetProperty("method", out _) && root.TryGetProperty("id", out var request) &&
                    request.ValueKind == JsonValueKind.Number && request.TryGetInt32(out var number) && number == id)
                    return root.GetProperty("result");
            }
        }
    }

    private static async Task<JsonElement> QuerySharedAsync(string directory, CancellationToken token)
    {
        using var proxy = new CodexProxyStream();
        using var stop = token.Register(proxy.Dispose);
        using var http = new HttpMessageInvoker(new SocketsHttpHandler
        {
            UseProxy = false, AllowAutoRedirect = false, UseCookies = false,
            ConnectCallback = (_, _) => ValueTask.FromResult<Stream>(proxy)
        });
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri("ws://127.0.0.1/"), http, token).ConfigureAwait(false);
        var buffer = new byte[8192];
        return await ListAsync(directory, SendAsync, ReceiveAsync).ConfigureAwait(false);

        Task SendAsync(object message) => socket.SendAsync(new ArraySegment<byte>(JsonSerializer.SerializeToUtf8Bytes(message)),
            WebSocketMessageType.Text, true, token);

        async Task<JsonElement> ReceiveAsync()
        {
            using var frame = new MemoryStream();
            while (true)
            {
                var part = await socket.ReceiveAsync(buffer.AsMemory(), token).ConfigureAwait(false);
                if (part.MessageType != WebSocketMessageType.Text || frame.Length + part.Count > 1024 * 1024)
                    throw new IOException();
                frame.Write(buffer, 0, part.Count);
                if (part.EndOfMessage) return JsonSerializer.Deserialize<JsonElement>(frame.GetBuffer().AsSpan(0, (int)frame.Length));
            }
        }
    }
}
