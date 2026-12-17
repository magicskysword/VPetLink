using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using VPet_Simulator.Core;
using VPet_Simulator.Windows.Interface;

namespace VPet.Plugin.VPetLink;

public sealed class VPetLinkPlugin(IMainWindow window) : MainPlugin(window)
{
    public override string PluginName => "VPetLink";

    private Mutex? _registration;
    private MainPlugin? _primary;
    private string _slot = "";
    private bool _blocked;
    private DispatcherTimer? _timer;
    private LinkSettings _settings = new();
    private readonly LinkGroup _links = new();
    private PetAnimator? _animator;
    private AssistantWork? _work;
    private CompanionHost? _companions;
    private StatusBadge? _badge;
    private PetTalk? _talk;
    private TalkMount? _mount;
    private LinkWindow? _panel;
    private Window? _owner;
    private string? _warning;
    private bool _ended;
    private LocalPreview? _preview;
    private readonly AmbientVisits _visits = new();
    private readonly Stopwatch _visibleTime = new();

    public override void LoadPlugin()
    {
        // 宿主在 GameLoaded 之前按接口名恢复每个存档的聊天框。
        MW.PetGrid.Dispatcher.Invoke(() =>
        {
            if (_registration != null || _blocked || _ended) return;
            var first = MW.Plugins.FirstOrDefault(p => p.GetType().FullName == GetType().FullName);
            if (first != null && !ReferenceEquals(first, this))
            {
                _primary = first;
                _blocked = true;
                return;
            }
            _slot = MW.PrefixSave;
            _registration = PluginInstance.TryRegister(_slot);
            if (_registration == null) { _blocked = true; return; }
            try
            {
                _talk = new PetTalk(() => ShowSettings(true), _links.Read, new PetDialogue(
                    () => MW.Main.Core.Save, () => MW.Main.Core.Controller?.EnableFunction == true,
                    () => MW.SelectTexts, () => MW.Main.State switch
                    {
                        Main.WorkingState.Work => Loc.Text("工作中"),
                        Main.WorkingState.Nomal => Loc.Text("自由活动"),
                        _ => MW.Main.State.ToString()
                    }));
                MW.TalkAPI.Add(_talk);
                _mount = new TalkMount(MW, _talk, SaveChatBar);
            }
            catch
            {
                _registration.Dispose();
                _registration = null;
                throw;
            }
        });
    }

    public override void LoadDIY()
    {
        if (_registration != null && !_ended)
            MW.Main.ToolBar.AddMenuButton(ToolBar.MenuType.DIY, Loc.Text("链接设置"), Setting);
    }

    public override void GameLoaded() => OnUI(() =>
    {
        if (_registration == null || _ended || _owner != null) return;
        _owner = (MW as Window) ?? Window.GetWindow(MW.PetGrid);
        if (_owner == null) return;
        _owner.Closed += OnClosed;
        MW.Main.IsVisibleChanged += OnVisibility;
        _timer = new(DispatcherPriority.Background, _owner.Dispatcher) { Interval = TimeSpan.FromMilliseconds(350) };
        _timer.Tick += OnTick;
        _animator = new(MW);
        _work = new(MW);
        _badge = new(MW.Main);
        _companions = new(_owner, MW.Main, _talk);
        _companions.OpenRequested += OpenSession;

        try { _settings = LinkSettings.Load(_slot); }
        catch (Exception) { _warning = Loc.Text("无法读取本机设置，请重新选择绑定并保存。"); }
        Configure();
        UpdateVisibility();
        Refresh();
    });

    private void OpenSession(CompanionMember member)
    {
        if (_ended || !_settings.Work.OpenAppOnClick || _preview != null) return;
        if (SessionLauncher.Open(member) is { } problem)
            MW.Main.Say(problem);
    }

    public override void Setting()
    {
        if (_ended) return;
        if (_primary != null) { _primary.Setting(); return; }
        if (_blocked)
        {
            OnUI(() => MessageBox.Show(Loc.Text("另一只桌宠正在使用同一份萝莉链接存档。请在原窗口设置，或使用不同的桌宠存档。"), Loc.Text("萝莉链接")));
            return;
        }
        ShowSettings(false);
    }

    private void ShowSettings(bool work) => OnUI(() =>
    {
        if (_ended || _owner == null) return;
        if (_panel == null)
        {
            _panel = new LinkWindow(_slot, _settings, Apply, Preview, () => MW.ShowSetting(1),
                () => _talk?.TryReleaseForCleanup() ?? true, DeepSeekSetup.ChatInstalled) { Owner = _owner };
            _panel.ResumeTakeover.Click += (_, _) =>
            {
                try { _mount?.Resume(); }
                catch (Exception) { _warning = Loc.Text("无法接管聊天栏，请在游戏设置中手动选择。"); }
                Refresh();
            };
            if (MW.Plugins.Count(p => p.GetType().FullName == GetType().FullName) > 1)
                _panel.ShowDuplicateNotice();
            if (work) _panel.ShowWork();
            _panel.Closed += (_, _) =>
            {
                _panel = null;
                CancelPreview();
                Refresh();
            };
            Refresh();
            _panel.Show();
        }
        else
        {
            if (work) _panel.ShowWork();
            _panel.WindowState = WindowState.Normal;
            _panel.Activate();
        }
    });

    private void Apply(LinkSettings next)
    {
        next.Save(_slot);
        CancelPreview();
        _settings = next;
        _warning = null;
        Configure();
        Refresh();
    }

    private void SaveChatBar(TalkHistory? history)
    {
        _settings.ChatBar = history;
        try { _settings.Save(_slot); }
        catch (Exception) { _warning = Loc.Text("无法保存聊天栏的恢复记录，请检查本机存档目录。"); }
    }

    private void Configure()
    {
        var work = _settings.Work;
        _links.SetTaskTitles(work.ShowTaskOnHover || work.MainAgent != null && work.ShareTaskTitles);
        _links.Apply(_settings.Bindings);
        if (_companions != null)
        {
            _companions.ShowTaskOnHover = work.ShowTaskOnHover;
            _companions.OpenAppOnClick = work.OpenAppOnClick;
        }
        _talk?.Configure(_slot, _settings);
        try { _mount?.Configure(work, _settings.ChatBar); }
        catch (Exception) { _warning = Loc.Text("请在游戏设置中选择「自定义聊天接口 → 萝莉链接」。"); }
    }

    private void Preview(LinkSettings options, PreviewKind? kind)
    {
        if (_ended || _owner == null) return;
        if (kind == null)
        {
            CancelPreview();
            Refresh();
            return;
        }
        _animator?.Reset();
        _companions?.Reset();
        _preview = new(kind.Value, options);
        UpdateVisibility();
        Refresh();
    }

    private void OnVisibility(object sender, DependencyPropertyChangedEventArgs e) => UpdateVisibility();

    private void UpdateVisibility()
    {
        bool visible = MW.Main.IsVisible;
        _preview?.SetVisible(visible);
        if (visible) _visibleTime.Start();
        else _visibleTime.Stop();
    }

    private void CancelPreview()
    {
        if (_preview == null) return;
        _preview = null;
        _companions?.Reset();
        _animator?.Reset();
    }

    private void OnTick(object? sender, EventArgs e) => Refresh();

    private void Refresh()
    {
        if (_ended || _timer == null) return;
        try { _mount?.Observe(); }
        catch (Exception) { _warning = Loc.Text("请在游戏设置中核对当前聊天接口。"); }
        var view = _links.Read();
        // 只有真实来源决定是否开工。预览期间也跟随真实会话收工。
        bool requested = _settings.Mode == LinkMode.Assistant && view.Pet.HasRunning;
        if (requested) _animator?.Update(PetState.Idle, LinkMode.Companion);
        _work?.Update(requested, view.Pet.ActiveSessions, view.JobLabel,
            _settings.Mode == LinkMode.Assistant && _links.Any ? _settings.WorkIdleMinutes : 0);
        if (_preview != null)
        {
            if (_preview.Read() is { } sample) view = view with { Ready = true, Connection = "", Pet = sample };
            else CancelPreview();
        }

        bool approval = _preview == null && view.Sources != null &&
            view.Sources.TryGetValue(AgentKind.Codex, out var codex) && codex.ApprovalRequested;
        _badge?.Render(view.Pet.State, _preview != null, view.Label, approval);
        if (!requested)
        {
            var animation = _preview?.ShowsDesk == true && view.Pet.Children.Count > 0
                ? PetState.Running : view.Pet.State;
            _animator?.Update(animation, _preview?.Mode ?? _settings.Mode);
        }
        if (_work?.Notice is { } notice) view = view with { Connection = notice };
        if (_animator?.HasError == true)
            view = view with { Connection = Loc.Text("角色动作加载失败，仍可在链接设置中查看状态。") };

        var members = _preview == null ? view.Pet.Members(_settings.CompanionSource) : view.Pet.Children;
        int limit = _preview?.Count ?? _settings.CompanionLimit;
        bool ambient = _settings.AmbientVisits && _settings.CompanionLimit > 0;
        bool visiting = ambient && _preview == null && members.Count == 0;
        if (visiting) members = _visits.Read(_visibleTime.Elapsed.TotalSeconds, limit);
        else _visits.Reset();
        try
        {
            _companions?.Update(members, _preview?.PackId ?? _settings.CompanionPackId, limit, _preview);
        }
        catch (Exception)
        {
            _companions?.Dispose();
            _companions = null;
            _warning = Loc.Text("暂时无法显示分身，请检查桌宠窗口。");
        }
        if (_companions?.HasError == true)
            view = view with { Connection = Loc.Text("当前分身无法显示，请在「小小桌宠」中切换后重试。") };
        if (_warning != null) view = view with { Connection = _warning };
        _panel?.Render(view, _preview?.Kind, Math.Min(limit, members.Count), visiting, _mount?.Attached == true,
            _mount?.Notice, _mount?.Paused == true);
        _timer.IsEnabled = _links.Any || _preview != null || ambient || _panel != null || _settings.Work.MainAgent != null;
    }

    private void OnUI(Action action)
    {
        var dispatcher = MW.PetGrid.Dispatcher;
        if (dispatcher.HasShutdownStarted) return;
        if (dispatcher.CheckAccess()) action();
        else dispatcher.InvokeAsync(action);
    }

    private void OnClosed(object? sender, EventArgs args) => EndGame();

    public override void EndGame() => OnUI(() =>
    {
        if (_ended) return;
        _ended = true;
        using var lease = _registration;
        _registration = null;
        if (lease == null) return;
        if (_timer != null)
        {
            _timer.Stop();
            _timer.Tick -= OnTick;
        }
        if (_owner != null)
        {
            _owner.Closed -= OnClosed;
            MW.Main.IsVisibleChanged -= OnVisibility;
        }
        _talk?.Dispose();
        _links.Dispose();
        _panel?.Close();
        _companions?.Dispose();
        _badge?.Dispose();
        _work?.Dispose();
        _animator?.Dispose();
    });
}
