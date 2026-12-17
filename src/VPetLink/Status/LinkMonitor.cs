using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace VPet.Plugin.VPetLink;

internal sealed record LinkView(bool Ready, string Connection, PetSnapshot Pet, bool AwaitingEvent = false)
{
    internal static LinkView Off => new(false, Loc.Text("尚未绑定"), PetSnapshot.Idle);
    internal bool ReceivedEvent { get; init; }
    internal bool ApprovalRequested { get; init; }
    internal string Label { get; init; } = "Agent";
    internal string JobLabel { get; init; } = "Agent";
    internal IReadOnlyDictionary<AgentKind, LinkView>? Sources { get; init; }
}

// 一台机器同一进程的桌宠可以绑定同一来源，只开一条连接或一个管道监听器。
internal sealed class LinkMonitor
{
    private static readonly Dictionary<Binding, LinkMonitor> Instances = new();
    private readonly Binding _binding;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private int _users;
    private int _titleUsers;
    private HarnessStatus? _status;
    private bool _awaitingEvent;
    private bool _receivedEvent;
    private bool _approvalRequested;
    private string _message = "正在连接…";
    private DateTime? _lastHook;

    private LinkMonitor(Binding binding)
    {
        _binding = binding;
        _ = Task.Run(ObserveAsync);
    }

    internal static int Listeners(Binding binding)
    {
        if (binding.Source == SourceKind.Hooks) binding = binding with { Address = binding.Address.ToLowerInvariant() };
        lock (Instances) return Instances.GetValueOrDefault(binding)?._users ?? 0;
    }

    internal static LinkMonitor Acquire(Binding binding)
    {
        if (binding.Source == SourceKind.Hooks) binding = binding with { Address = binding.Address.ToLowerInvariant() };
        lock (Instances)
        {
            if (!Instances.TryGetValue(binding, out var monitor))
                Instances.Add(binding, monitor = new(binding));
            monitor._users++;
            return monitor;
        }
    }

    internal void SubscribeTitles(bool enabled) => Interlocked.Add(ref _titleUsers, enabled ? 1 : -1);

    internal void Release()
    {
        lock (Instances)
        {
            if (--_users != 0) return;
            Instances.Remove(_binding);
            _ = _stop.CancelAsync();
        }
    }

    internal LinkView Read()
    {
        lock (_gate)
            return new(_status != null, Connection(), _status?.Read(Environment.TickCount64) ?? PetSnapshot.Idle, _awaitingEvent)
                { ReceivedEvent = _receivedEvent, ApprovalRequested = _status != null && _approvalRequested };
    }

    private string Connection()
    {
        if (_awaitingEvent)
            return _binding.Source == SourceKind.DeepSeek ? Loc.Text("等待 DeepSeek Harness 插件连接")
                : Loc.Format($"等待首个 {_binding.Agent.Name()} 事件");
        if (_status != null && _lastHook is { } time) return Loc.Format($"最近事件 {time:HH:mm:ss}");
        return Loc.Text(_message);
    }

    private async Task ObserveAsync()
    {
        var token = _stop.Token;
        string name = _binding.Agent.Name();
        bool hooks = _binding.Source is SourceKind.Hooks or SourceKind.Antigravity;
        int delay = 2;
        long? anonymousSince = null;
        bool WantsTitles() => Volatile.Read(ref _titleUsers) > 0;

        void Listening()
        {
            // 管道就绪只说明桌宠可以接收，首次收到实际事件才能确认发送端已连通。
            lock (_gate)
            {
                _status = null;
                _receivedEvent = false;
                _awaitingEvent = true;
                anonymousSince = null;
            }
        }

        void Publish(HarnessFrame frame)
        {
            lock (_gate)
            {
                delay = 2;
                _awaitingEvent = false;
                if (!frame.Restored) _receivedEvent = true;
                _lastHook = hooks && !frame.Restored ? DateTime.Now : null;
                _message = frame.Restored ? "已恢复最近的状态" : "已连接";
                if (_binding.Source == SourceKind.DeepSeek)
                    _message = DeepSeekObserver.ConnectionKey(frame.Agents, WantsTitles(), Environment.TickCount64, ref anonymousSince);
                // 钩子只能证明发起过审批，不能证明客户端正在等用户。保留提示，工作和分身继续运行。
                _approvalRequested = _binding.Source == SourceKind.Hooks && frame.Agents.Any(a => a.State == PetState.Waiting);
                if (_approvalRequested)
                    frame = frame with { Agents = frame.Agents.Select(a => a.State == PetState.Waiting
                        ? a with { State = PetState.Running } : a).ToArray() };
                (_status ??= new(_binding.Agent)).Accept(frame, Environment.TickCount64);
            }
        }

        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await (_binding.Source switch
                    {
                        SourceKind.Hooks => new HookObserver().RunAsync(_binding.Address, Listening, Publish, token),
                        SourceKind.ClaudeCode => new ClaudeObserver().RunAsync(Publish, token),
                        SourceKind.Antigravity => new AntigravityObserver(WantsTitles).RunAsync(Listening, Publish, token),
                        SourceKind.OpenCode => new OpenCodeObserver().RunAsync(_binding.Address, Publish, token),
                        SourceKind.DeepSeek => new DeepSeekObserver(WantsTitles)
                            .RunAsync(Listening, Publish, token),
                        _ => new CodexObserver().RunAsync(_binding.Address, Publish, token)
                    });
                    token.ThrowIfCancellationRequested();
                    throw new IOException(Loc.Format($"{name} 已断开。"));
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    string message = hooks ? Loc.Text("无法监听钩子，请检查通道是否已被占用。") :
                        ex is IOException or InvalidDataException ? ex.Message : Loc.Format($"无法读取 {name} 状态。");
                    lock (_gate)
                    {
                        _status = null;
                        _awaitingEvent = false;
                        _receivedEvent = false;
                        _message = Loc.Format($"{message} {delay} 秒后重试");
                    }
                    await Task.Delay(TimeSpan.FromSeconds(delay), token);
                    delay = Math.Min(delay * 2, 30);
                }
            }
        }
        catch (Exception) when (token.IsCancellationRequested) { }
        finally { _stop.Dispose(); }
    }
}
