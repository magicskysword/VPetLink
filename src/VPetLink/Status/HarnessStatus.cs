using System;
using System.Collections.Generic;
using System.Linq;

namespace VPet.Plugin.VPetLink;

internal sealed record ChildStatus(string Id, PetState State,
    AgentKind? Agent = null, string? SessionId = null, string? Title = null)
{
    public bool IsSubAgent { get; init; }
}

internal sealed record PetSnapshot(PetState State, int Running, int Waiting, IReadOnlyList<ChildStatus> Children)
{
    public static readonly PetSnapshot Idle = new(PetState.Idle, 0, 0, []);

    public IReadOnlyList<ChildStatus> Sessions { get; init; } = [];
    public bool HasRunning => Running > 0;
    public int ActiveSessions => Running + Waiting;

    public IReadOnlyList<ChildStatus> Members(CompanionSource source) => source switch
    {
        CompanionSource.Session => Sessions,
        CompanionSource.SubAgent => Children,
        CompanionSource.Both => Combined(),
        _ => []
    };

    private IReadOnlyList<ChildStatus> Combined()
    {
        if (Children.Count == 0) return Sessions;
        if (Sessions.Count == 0) return Children;
        // 上限较低时，让会话和子代理都有机会入场。
        var members = new List<ChildStatus>(Sessions.Count + Children.Count);
        for (int i = 0; i < Math.Max(Sessions.Count, Children.Count); i++)
        {
            if (i < Sessions.Count) members.Add(Sessions[i]);
            if (i < Children.Count) members.Add(Children[i]);
        }
        return members;
    }
}

// 时间来自单调时钟。即使下一帧已经空闲，结果仍要展示一个短周期。
internal sealed class HarnessStatus(AgentKind? agent = null)
{
    private const int ResultDuration = 3200;
    private readonly Dictionary<string, (ChildStatus Child, long Until)> _departing = new();
    private readonly Dictionary<string, (ChildStatus Session, long Until, bool FromRoot)> _sessionResults = new();
    private readonly Dictionary<string, ChildStatus> _sessions = new();
    private readonly List<ChildStatus> _children = new();
    private IReadOnlyList<AgentStatus> _active = [];
    private int _running, _waiting;
    private PetState _result;
    private long _until;

    private ChildStatus Member(string id, PetState state, string root, string? sessionId, string? title)
    {
        // Claude 后台任务和旧版 DeepSeek 桥可能仅有本地临时编号。
        if (agent is not (AgentKind.ClaudeCode or AgentKind.DeepSeek)) sessionId ??= root;
        return new(id, state, agent, sessionId, TaskTitle.Clean(title));
    }

    public void Accept(HarnessFrame frame, long now)
    {
        var previous = _active;
        _active = frame.Agents;
        _sessions.Clear();
        _running = _waiting = 0;
        foreach (var session in _active.GroupBy(a => a.ParentId ?? a.Id))
        {
            bool waiting = session.Any(a => a.State == PetState.Waiting);
            if (session.Any(a => a.State == PetState.Running)) _running++;
            else if (waiting) _waiting++;
            else continue;

            // 同一会话可以同时有运行和待确认的成员，分身优先提示待确认。
            var root = session.FirstOrDefault(a => a.ParentId == null);
            var source = root ?? session.First();
            _sessions[session.Key] = Member(session.Key, waiting ? PetState.Waiting : PetState.Running,
                session.Key, source.SessionId, root?.Title ?? source.RootTitle);
        }
        if (_running + _waiting > 0) _until = 0;
        foreach (var item in frame.Results)
        {
            if (item.State is not (PetState.Completed or PetState.Failed))
                continue;

            var last = previous.FirstOrDefault(a => a.Id == item.Id);
            var title = item.Title ?? last?.Title;
            var sessionId = item.SessionId ?? last?.SessionId;
            if (item.ParentId != null)
            {
                // 多层子线程的结束事件可能只带直接父级，上一帧的活跃成员已经归到根会话。
                var root = last?.ParentId
                    ?? _active.FirstOrDefault(a => a.Id == item.ParentId)?.ParentId ?? item.ParentId;
                var rootTitle = _sessions.GetValueOrDefault(root)?.Title ?? item.RootTitle
                    ?? previous.FirstOrDefault(a => a.Id == root)?.Title ?? last?.RootTitle;
                _departing[item.Id] = (Member(item.Id, item.State, root, sessionId, title ?? rootTitle),
                    now + ResultDuration);
                if (!_sessionResults.TryGetValue(root, out var result) || now >= result.Until ||
                    (!result.FromRoot && item.State == PetState.Failed && result.Session.State != PetState.Failed))
                    _sessionResults[root] = (Member(root, item.State, root, sessionId, rootTitle), now + ResultDuration, false);
                continue;
            }

            _sessionResults[item.Id] = (Member(item.Id, item.State, item.Id, sessionId, title), now + ResultDuration, true);
            if (_running + _waiting > 0) continue;
            if (now >= _until || (item.State == PetState.Failed && _result != PetState.Failed))
            {
                _result = item.State;
                _until = now + ResultDuration;
            }
        }

        foreach (var id in _sessions.Keys)
            _sessionResults.Remove(id);
        _children.Clear();
        foreach (var child in _active)
            if (child.ParentId is { } root && child.State != PetState.Idle)
            {
                _departing.Remove(child.Id);
                _children.Add(Member(child.Id, child.State, root, child.SessionId,
                    child.Title ?? _sessions.GetValueOrDefault(root)?.Title ?? child.RootTitle));
            }
    }

    public PetSnapshot Read(long now)
    {
        foreach (var (id, value) in _departing)
            if (now >= value.Until)
                _departing.Remove(id);

        var children = new List<ChildStatus>(_children);

        bool needsAttention = _active.Any(a => a.State == PetState.Waiting);
        var state = needsAttention ? PetState.Waiting :
            _running > 0 ? PetState.Running :
            now < _until ? _result : PetState.Idle;

        foreach (var result in _departing.Values)
            children.Add(result.Child);
        var sessions = new List<ChildStatus>(_sessions.Values);
        foreach (var (id, result) in _sessionResults)
            if (now >= result.Until) _sessionResults.Remove(id);
            else sessions.Add(result.Session);
        return new(state, _running, _waiting, children) { Sessions = sessions };
    }
}
