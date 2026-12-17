using System.IO.Pipes;
using System.Text.Json;
using VPet.Plugin.VPetLink;

namespace VPetLink.Hooks;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        if (args is ["--self-test"])
        {
            Console.WriteLine("VPetLink.Hooks " + typeof(Program).Assembly.GetName().Version);
            return 0;
        }
        if (args is ["--pet-mcp", var connection]) return await BridgeAsync(connection);
        bool antigravity = args is ["--antigravity"];
        bool config = args is ["--config", ..];
        int index = config || args is ["--", _] ? 1 : 0;
        string channel = args.Length > index ? args[index] : "default";
        if (!antigravity && (args.Length > index + 1 || !HookConfiguration.ValidChannel(channel)))
        {
            Console.Error.WriteLine("Usage: dotnet VPetLink.Hooks.dll [--config] [channel: A-Z a-z 0-9 _ - (1..40)]");
            Console.Error.WriteLine("       dotnet VPetLink.Hooks.dll --antigravity");
            return 1;
        }

        if (config)
        {
            Console.WriteLine(HookConfiguration.Merge(null, typeof(Program).Assembly.Location, channel, out _));
            return 0;
        }
        if (!Console.IsInputRedirected) return 0;

        string? eventName = null;
        try
        {
            var packet = ReadPacket(antigravity, out eventName);
            if (packet is { Length: <= 1024 } && !(antigravity && Environment.GetEnvironmentVariable("VPETLINK_CHAT") == "1"))
            {
                if (!antigravity && HookCache.ForRelay(typeof(Program).Assembly.Location, channel) is { } cache)
                {
                    using var message = JsonDocument.Parse(packet);
                    if (cache.TryUpdate(message.RootElement)) packet = """{"snapshot":true}"""u8.ToArray();
                }
                string name = antigravity ? "VPetLink.Antigravity" : $"VPetLink.Codex.{channel}";
                using var pipe = new NamedPipeClientStream(".", name,
                    PipeDirection.Out, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
                pipe.Connect(60);
                using var timeout = new CancellationTokenSource(100);
                await pipe.WriteAsync(packet, timeout.Token);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException
                                  or OperationCanceledException or JsonException or InvalidOperationException)
        {
            // 状态提示是尽力投递，桌宠离线或收到损坏的事件时仍让会话正常继续。
        }
        if (antigravity)
            Console.WriteLine(eventName is "PreToolUse" or "Stop" ? """{"decision":"allow"}""" : "{}");
        else if (eventName is "Stop" or "SubagentStop") Console.WriteLine("{}");
        return 0;
    }

    // 官方客户端各自启动 stdio 子进程。工具和存档只在发起本轮对话的桌宠内可用。
    private static async Task<int> BridgeAsync(string connection)
    {
        if (!Guid.TryParseExact(connection, "N", out _) || !Console.IsInputRedirected || !Console.IsOutputRedirected)
            return 1;
        try
        {
            using var pipe = new NamedPipeClientStream(".", "VPetLink.Chat." + connection, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(3000);
            var input = Task.Run(() => Console.OpenStandardInput().CopyToAsync(pipe));
            var output = pipe.CopyToAsync(Console.OpenStandardOutput());
            var finished = await Task.WhenAny(input, output);
            await finished;
            return 0;
        }
        catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException)
        {
            return 1;
        }
    }

    private static byte[]? ReadPacket(bool antigravity, out string? eventName)
    {
        eventName = null;
        using var input = Console.OpenStandardInput();
        // Stop 会附带最后一条回复。较大的包按需扩展，常规事件只需小缓冲区。
        int maximum = antigravity ? 1024 * 1024 : 16 * 1024 * 1024;
        var buffer = GC.AllocateUninitializedArray<byte>(16384);
        int length = 0;
        while (true)
        {
            length += input.ReadAtLeast(buffer.AsSpan(length), buffer.Length - length, throwOnEndOfStream: false);
            if (length < buffer.Length || length > maximum) break;
            Array.Resize(ref buffer, Math.Min(buffer.Length * 2, maximum + 1));
        }
        if (length == 0 || length == buffer.Length) return null;

        using var document = JsonDocument.Parse(buffer.AsMemory(0, length));
        var root = document.RootElement;
        string? Read(string key) => root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
        if (antigravity)
        {
            eventName = Read("hookEventName");
            return AntigravityRelay.Packet(root, eventName);
        }
        eventName = Read("hook_event_name");
        string? session = Read("session_id");
        if (eventName is null || !HookConfiguration.Events.Contains(eventName) || string.IsNullOrWhiteSpace(session)) return null;

        // 仅按白名单组装状态事件，原始输入可以包含对话、命令和完整工具输出。
        var fields = new Dictionary<string, object> { ["hook_event_name"] = eventName, ["session_id"] = session };
        if (root.TryGetProperty("transcript_path", out var path))
            fields["temporary"] = path.ValueKind == JsonValueKind.Null ||
                path.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(path.GetString());
        string? turn = Read("turn_id"), agent = Read("agent_id");
        if (!string.IsNullOrWhiteSpace(turn)) fields["turn_id"] = turn;
        if (!string.IsNullOrWhiteSpace(agent)) fields["agent_id"] = agent;
        return JsonSerializer.SerializeToUtf8Bytes(fields);
    }
}
