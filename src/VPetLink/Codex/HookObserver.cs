using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace VPet.Plugin.VPetLink;

internal sealed class HookObserver
{
    private static readonly TimeSpan ApprovalDelay = TimeSpan.FromSeconds(12);
    private HookState _state = new();
    private readonly HookState _pending = new();
    private AgentStatus[] _shown = [];
    private (DateTime Current, DateTime Legacy) _lastWrite;
    private readonly DateTime _listenerStart = DateTime.UtcNow;

    public async Task RunAsync(string channel, Action listening, Action<HarnessFrame> publish, CancellationToken token)
    {
        using var pipe = new NamedPipeServerStream($"VPetLink.Codex.{channel}", PipeDirection.In, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 2048, 0);
        listening();
        var cache = HookCache.ForRelay(HookSetup.Relay, channel);
        if (cache != null) Refresh(cache, publish, initial: true);

        var buffer = new byte[1025];
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        var tick = timer.WaitForNextTickAsync(token).AsTask();
        while (true)
        {
            var connection = pipe.WaitForConnectionAsync(token);
            while (await Task.WhenAny(connection, tick) == tick)
            {
                await tick;
                bool pruned = _state.Prune(DateTime.UtcNow);
                if (pruned || _pending.Entries.Count > 0) SyncPending(cache);
                if (cache != null) Refresh(cache, publish);
                if ((pruned || _state.Entries.Values.Any(e => e.Agent.State == PetState.Waiting)) &&
                    Frame(DateTime.UtcNow) is { } frame)
                    publish(frame);
                tick = timer.WaitForNextTickAsync(token).AsTask();
            }
            await connection;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(1));
                int length = await pipe.ReadAtLeastAsync(buffer, buffer.Length, false, timeout.Token);
                if (length is > 0 and <= 1024)
                {
                    using var document = JsonDocument.Parse(buffer.AsMemory(0, length));
                    var input = document.RootElement;
                    if (cache != null && input.ValueKind == JsonValueKind.Object && input.TryGetProperty("snapshot", out _))
                        Refresh(cache, publish, notified: true);
                    else if (Apply(input, cache) is { } frame)
                        publish(frame);
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            catch (JsonException) { }
            catch (IOException) { }
            finally { pipe.Disconnect(); }
        }
    }

    // 管道及时唤醒，定期校准补上转发器并发投递或桌宠离线时错过的变更。
    private void Refresh(HookCache cache, Action<HarnessFrame> publish, bool initial = false, bool notified = false)
    {
        try
        {
            var written = cache.LastWrite;
            if (written == _lastWrite) return;
            var state = cache.Read();
            var now = DateTime.UtcNow;
            if (state.Prune(now) && !PetData.Isolated) cache.TryUpdate(null);
            foreach (var (id, entry) in state.Entries)
                if (!entry.Recover(_listenerStart)) state.Entries.Remove(id);
            if (state.MergeNewer(_pending)) state.Prune(now);
            _lastWrite = written;
            _state = state;
            if (Frame(DateTime.UtcNow, notified, initial) is { } frame) publish(frame);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal HarnessFrame? Apply(JsonElement input, HookCache? cache = null)
    {
        var now = DateTime.UtcNow;
        if (!_state.Apply(input, now)) return null;
        if (cache != null)
        {
            // 转发器写入失败时会直接发送事件；重试期间保留较新的本地状态。
            foreach (var (key, entry) in _state.Entries)
                if (entry.Updated == now) _pending.Entries[key] = entry;
            SyncPending(cache);
        }
        return Frame(now, notified: true);
    }

    private void SyncPending(HookCache? cache)
    {
        // 直达事件在隔离模式下仅存于内存，旧回合与已合并的别名随当前状态一起淘汰。
        foreach (var (id, entry) in _pending.Entries)
            if (_state.Entries.GetValueOrDefault(id) != entry) _pending.Entries.Remove(id);
        if (!PetData.Isolated && cache?.TryUpdate(null, _pending) == true) _pending.Entries.Clear();
    }

    // PermissionRequest 也会先于自动审批触发。按成员最近一次事件推断提示，保留快照原值用于回合匹配。
    private IEnumerable<AgentStatus> Displayed(DateTime now)
    {
        foreach (var agent in _state.Active())
        {
            if (agent.State != PetState.Waiting)
            {
                yield return agent;
                continue;
            }
            var entry = _state.Entries[agent.Id];
            bool restored = entry.Updated < _listenerStart;
            var elapsed = now - entry.Updated;
            bool expired = elapsed >= HookState.ToolWindow;
            if (expired && entry.Started != true) continue;
            yield return !restored && !expired && elapsed >= ApprovalDelay
                ? agent : agent with { State = PetState.Running };
        }
    }

    private HarnessFrame? Frame(DateTime now, bool notified = false, bool restored = false)
    {
        var active = Displayed(now).ToArray();
        if (!notified && _shown.SequenceEqual(active)) return null;
        var results = _shown.Where(a => _state.Entries.TryGetValue(a.Id, out var entry) && entry.Agent.State == PetState.Completed)
            .Select(a => a with { State = PetState.Completed }).ToArray();
        _shown = active;
        return new(active, results, restored);
    }
}
