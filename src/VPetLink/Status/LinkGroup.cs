using System;
using System.Collections.Generic;
using System.Linq;

namespace VPet.Plugin.VPetLink;

internal sealed class LinkGroup : IDisposable
{
    private readonly Dictionary<Binding, LinkMonitor> _links = new();
    private bool _taskTitles;
    private CodexTitleIndex? _index;
    internal bool Any => _links.Count > 0;

    internal void SetTaskTitles(bool enabled)
    {
        if (_taskTitles == enabled) return;
        _taskTitles = enabled;
        if (!enabled) _index = null;
        foreach (var monitor in _links.Values) monitor.SubscribeTitles(enabled);
    }

    internal void Apply(Binding[] bindings)
    {
        foreach (var previous in _links.Keys.Except(bindings).ToArray())
        {
            if (_taskTitles) _links[previous].SubscribeTitles(false);
            if (previous.Source == SourceKind.Hooks) _index = null;
            _links[previous].Release();
            _links.Remove(previous);
        }
        foreach (var binding in bindings)
            if (!_links.ContainsKey(binding))
            {
                var monitor = LinkMonitor.Acquire(binding);
                if (_taskTitles) monitor.SubscribeTitles(true);
                _links.Add(binding, monitor);
            }
    }

    internal LinkView Read() => Any
        ? Combine(_links.ToDictionary(pair => pair.Key.Agent, pair => Read(pair.Key, pair.Value)))
        : LinkView.Off;

    private LinkView Read(Binding binding, LinkMonitor monitor)
    {
        var view = monitor.Read();
        if (_taskTitles && binding.Source != SourceKind.Hooks) return view;
        var pet = view.Pet;
        if (pet.Sessions.Count == 0 && pet.Children.Count == 0)
        {
            if (binding.Source == SourceKind.Hooks) _index = null;
            return view;
        }
        if (!_taskTitles && !pet.Sessions.Any(item => item.Title != null) &&
            !pet.Children.Any(item => item.Title != null)) return view;
        // 一条监视连接可以由多个存档共享。每只桌宠单独决定是否接收标题。
        var index = _taskTitles ? _index ??= new() : null;
        index?.Refresh(pet);
        ChildStatus Select(ChildStatus item) => item with { Title = index?.Get(item) };
        return view with { Pet = pet with
        {
            Sessions = pet.Sessions.Select(Select).ToArray(),
            Children = pet.Children.Select(Select).ToArray()
        } };
    }

    internal static LinkView Combine(IReadOnlyDictionary<AgentKind, LinkView> sources)
    {
        var sessions = new List<ChildStatus>();
        var children = new List<ChildStatus>();
        int running = 0, waiting = 0, ready = 0;
        PetState state = PetState.Idle;
        string label = "", job = "";
        static string MergeName(string current, string name) => current.Length == 0 ? name : Loc.Text("协作");
        static int Priority(PetState value) => value switch
        {
            PetState.Waiting => 4,
            PetState.Running => 3,
            PetState.Failed => 2,
            PetState.Completed => 1,
            _ => 0
        };
        foreach (var (agent, view) in sources)
        {
            if (view.Ready) ready++;
            var pet = view.Pet;
            running += pet.Running;
            waiting += pet.Waiting;
            if (pet.HasRunning) job = job.Length == 0 ? agent.ShortName() : "Coding";
            if (Priority(pet.State) > Priority(state))
            {
                state = pet.State;
                label = agent.ShortName();
            }
            else if (pet.State == state) label = MergeName(label, agent.ShortName());

            // 不同客户端可能使用相同的会话 ID，子代理与会话也有各自的编号空间。
            foreach (var entry in pet.Sessions)
                sessions.Add(entry with { Id = $"{agent}/session/{entry.Id}", Agent = agent });
            foreach (var entry in pet.Children)
                children.Add(entry with { Id = $"{agent}/child/{entry.Id}", Agent = agent, IsSubAgent = true });
        }
        var snapshot = new PetSnapshot(state, running, waiting, children) { Sessions = sessions };
        return new(ready > 0, Loc.Format($"已绑定 {sources.Count} 个 Agent，{ready} 个已连接"), snapshot)
        {
            Sources = sources, Label = label, JobLabel = job
        };
    }

    public void Dispose() => Apply([]);
}
