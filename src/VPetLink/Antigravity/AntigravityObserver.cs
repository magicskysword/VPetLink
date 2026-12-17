using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace VPet.Plugin.VPetLink;

internal sealed class AntigravityObserver(Func<bool>? taskTitles = null)
{
    private readonly HookState _state = new();
    private readonly HashSet<(string Id, string Call)> _questions = [];

    internal async Task RunAsync(Action listening, Action<HarnessFrame> publish, CancellationToken token)
    {
        using var pipe = new NamedPipeServerStream("VPetLink.Antigravity", PipeDirection.In, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 2048, 0);
        listening();
        var buffer = new byte[1025];
        using var titles = new AntigravityTitles();
        IReadOnlyList<AgentStatus> active = [];
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        void Report(HarnessFrame frame)
        {
            if ((active.Count == 0) != (frame.Agents.Count == 0))
                timer.Period = frame.Agents.Count == 0 ? TimeSpan.FromMinutes(1) : TimeSpan.FromSeconds(1);
            active = frame.Agents;
            titles.Refresh(active, taskTitles?.Invoke() == true, token);
            publish(titles.Apply(frame));
        }

        long pruneAfter = Environment.TickCount64 + 60_000;
        var tick = timer.WaitForNextTickAsync(token).AsTask();
        while (true)
        {
            var connection = pipe.WaitForConnectionAsync(token);
            while (await Task.WhenAny(connection, tick) == tick)
            {
                await tick;
                if (Environment.TickCount64 >= pruneAfter)
                {
                    pruneAfter = Environment.TickCount64 + 60_000;
                    if (_state.Prune(DateTime.UtcNow))
                    {
                        _questions.RemoveWhere(q => !_state.Entries.ContainsKey(q.Id));
                        var remaining = _state.Active();
                        if (remaining.Length != active.Count) Report(new(remaining, []));
                    }
                }
                if (titles.Refresh(active, taskTitles?.Invoke() == true, token))
                    publish(titles.Apply(new(active, [])));
                tick = timer.WaitForNextTickAsync(token).AsTask();
            }
            await connection;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(1));
                int length = await pipe.ReadAtLeastAsync(buffer, buffer.Length, false, timeout.Token);
                if (length is > 0 and <= 1024 &&
                    JsonSerializer.Deserialize<HookEntry>(buffer.AsSpan(0, length)) is { } entry &&
                    Apply(entry) is { } frame)
                    Report(frame);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            catch (JsonException) { }
            catch (IOException) { }
            finally { pipe.Disconnect(); }
        }
    }

    private HarnessFrame? Apply(HookEntry entry)
    {
        if (entry.Agent is not { } agent || string.IsNullOrWhiteSpace(agent.Id) ||
            !Enum.IsDefined(agent.State)) return null;
        if (entry.Turn is { } call)
        {
            // 同一会话可同时提问，最后一个配对响应到达后才结束等待。
            if (agent.State == PetState.Waiting)
                _questions.Add((agent.Id, call));
            else if (!_questions.Remove((agent.Id, call)) || _questions.Any(q => q.Id == agent.Id))
                return null;
        }
        else
            _questions.RemoveWhere(q => q.Id == agent.Id);

        if (!entry.Active && agent.ParentId == null)
        {
            foreach (var (key, child) in _state.Entries)
            {
                if (child.Agent.ParentId != agent.Id) continue;
                _state.Entries.Remove(key);
                _questions.RemoveWhere(q => q.Id == key);
            }
        }
        _state.Entries[agent.Id] = entry with { Updated = DateTime.UtcNow };
        return new(_state.Active(), agent.State is PetState.Failed or PetState.Completed ? [agent] : []);
    }
}
