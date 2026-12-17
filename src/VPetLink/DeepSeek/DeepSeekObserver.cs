using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace VPet.Plugin.VPetLink;

internal sealed class DeepSeekObserver(Func<bool> taskTitles)
{
    private readonly Dictionary<int, AgentStatus[]> _sources = new();

    internal static string ConnectionKey(IReadOnlyList<AgentStatus> active, bool requested, long now, ref long? anonymousSince)
    {
        // 刚连上时会先有匿名快照。跨过一次心跳后仍缺少会话 ID 才提示检查配对。
        if (requested && active.Any(a => string.IsNullOrEmpty(a.SessionId)))
        {
            anonymousSince ??= now;
            return now - anonymousSince.Value < 4000 ? "正在同步标题" : "仅收到状态 · 请检查 DSH 配对";
        }
        anonymousSince = null;
        if (!requested || active.Count == 0) return "已连接";
        return active.Any(a => a.Title == null && a.RootTitle == null)
            ? "已配对 · 等待会话标题" : "已配对 · 标题已同步";
    }

    // 把新鲜挑战与管道客户端的实际进程绑定。密钥保留在各自配置里，旧桥仍可发匿名快照。
    private static (byte[] Proof, bool Desktop, int Version)? Prove(JsonElement request, NamedPipeServerStream pipe)
    {
        if (!request.TryGetProperty("profile", out var source) || source.ValueKind != JsonValueKind.String ||
            source.GetString() is not ("desktop" or "web") ||
            !request.TryGetProperty("challenge", out var value) || value.ValueKind != JsonValueKind.String ||
            !value.TryGetBytesFromBase64(out var challenge) || challenge.Length != 16 ||
            !DeepSeekChat.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out int pid)) return null;
        bool desktop = source.GetString() == "desktop";
        int generation = DeepSeekSetup.Generation(desktop);
        if (DeepSeekSetup.StatusSecret(desktop) is not { } key) return null;

        using var cipher = new AesGcm(key, 16);
        var proof = new byte[12 + 16 + 16];
        Span<byte> client = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(client, pid);
        RandomNumberGenerator.Fill(proof.AsSpan(0, 12));
        cipher.Encrypt(proof.AsSpan(0, 12), challenge, proof.AsSpan(12, 16), proof.AsSpan(28), client);
        return (Encoding.ASCII.GetBytes(Convert.ToBase64String(proof) + "\n"), desktop, generation);
    }

    internal async Task RunAsync(Action listening, Action<HarnessFrame> publish, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var clients = new List<Task>();
        int next = 0;
        try
        {
            while (true)
            {
                var pipe = new NamedPipeServerStream("VPetLink.DeepSeek", PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                try
                {
                    if (next == 0) listening();
                    await pipe.WaitForConnectionAsync(stop.Token);
                }
                catch
                {
                    pipe.Dispose();
                    throw;
                }
                clients.RemoveAll(t => t.IsCompleted);
                clients.Add(ObserveAsync(pipe, ++next, listening, publish, stop.Token));
                if (clients.Count >= 16) await Task.WhenAny(clients);
            }
        }
        finally
        {
            await stop.CancelAsync();
            await Task.WhenAll(clients);
        }
    }

    private async Task ObserveAsync(NamedPipeServerStream pipe, int client, Action listening,
        Action<HarnessFrame> publish, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var connection = pipe;
        var header = new byte[4];
        bool desktop = false;
        int generation = 0;
        bool requested = false, pairing = false, subscribed = false;
        long retryAfter = 0;
        try
        {
            while (true)
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                if (subscribed && generation != DeepSeekSetup.Generation(desktop)) return;
                bool enabled = taskTitles();
                if (requested != enabled || enabled && !subscribed && Environment.TickCount64 >= retryAfter)
                {
                    requested = enabled;
                    pairing = requested;
                    subscribed = false;
                    retryAfter = Environment.TickCount64 + 30_000;
                    await pipe.WriteAsync(Encoding.ASCII.GetBytes(requested ? "pair\n" : "off\n"), timeout.Token);
                }
                await pipe.ReadExactlyAsync(header, timeout.Token);
                int length = BinaryPrimitives.ReadInt32LittleEndian(header);
                if (length is < 2 or > 65536) return;
                var payload = new byte[length];
                await pipe.ReadExactlyAsync(payload, timeout.Token);
                using var doc = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 2 });
                if (doc.RootElement.ValueKind == JsonValueKind.Object && pairing)
                {
                    pairing = false;
                    if (taskTitles() && Prove(doc.RootElement, pipe) is { } response)
                    {
                        desktop = response.Desktop;
                        generation = response.Version;
                        await pipe.WriteAsync(response.Proof, timeout.Token);
                        subscribed = true;
                    }
                    continue;
                }
                if (doc.RootElement.ValueKind != JsonValueKind.Array) return;
                if (subscribed && Environment.TickCount64 >= retryAfter && doc.RootElement.GetArrayLength() != 0 &&
                    doc.RootElement[0].ValueKind == JsonValueKind.Array && doc.RootElement[0].GetArrayLength() == 3)
                    subscribed = false;
                bool includeTitles = subscribed && taskTitles() && generation == DeepSeekSetup.Generation(desktop);
                var active = new List<AgentStatus>();
                var results = new List<AgentStatus>();
                foreach (var row in doc.RootElement.EnumerateArray())
                {
                    if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() is not (3 or 6) ||
                        row[0].ValueKind != JsonValueKind.Number || !row[0].TryGetInt32(out int id) || id <= 0 ||
                        row[1].ValueKind != JsonValueKind.Number || !row[1].TryGetInt32(out int root) || root < 0 ||
                        root == id || row[2].ValueKind != JsonValueKind.String) return;
                    var state = row[2].GetString() switch
                    {
                        "running" => PetState.Running,
                        "waiting" => PetState.Waiting,
                        "completed" => PetState.Completed,
                        "failed" => PetState.Failed,
                        _ => PetState.Idle
                    };
                    if (state == PetState.Idle) return;
                    string? Field(int index) => includeTitles && row.GetArrayLength() == 6 && row[index].ValueKind == JsonValueKind.String
                        ? row[index].GetString() : null;
                    var entry = new AgentStatus($"{client}/{id}", state, root == 0 ? null : $"{client}/{root}",
                        TaskTitle.Clean(Field(4)), TaskTitle.Clean(Field(5)), Field(3));
                    (state is PetState.Running or PetState.Waiting ? active : results).Add(entry);
                }
                // 桌面端与 Web 端各自推送全量快照，单条连接只能替换自己的成员。
                lock (_sources)
                {
                    _sources[client] = active.ToArray();
                    publish(new(_sources.Values.SelectMany(a => a).ToArray(), results));
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or JsonException or CryptographicException) { }
        finally
        {
            lock (_sources)
            {
                if (_sources.Remove(client) && !token.IsCancellationRequested)
                {
                    publish(new(_sources.Values.SelectMany(a => a).ToArray(), []));
                    if (_sources.Count == 0) listening();
                }
            }
        }
    }
}
