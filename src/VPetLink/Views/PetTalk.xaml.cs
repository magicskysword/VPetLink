using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using VPet_Simulator.Windows.Interface;

namespace VPet.Plugin.VPetLink;

internal partial class PetTalk : UserControl, ITalkAPI, IDisposable
{
    public UIElement This => this;
    // 宿主以原名保存选择，并从 info.lps 获取界面译名。
    public string APIName => "萝莉链接";
    public void Setting() => _settings();

    private readonly Action _settings;
    private readonly Func<LinkView> _read;
    private readonly PetDialogue _pet;
    private readonly PetTalkPlacement _placement;
    private LinkSettings? _options;
    private string _slot = "";
    private PetConversation? _chat;
    private CancellationTokenSource? _turn;
    private string _phase = "";
    private long _sentAt;
    private bool _unread;
    private bool? _newWindow;

    internal PetTalk(Action settings, Func<LinkView> read, PetDialogue pet)
    {
        _settings = settings;
        _read = read;
        _pet = pet;
        InitializeComponent();
        _placement = new(this, ConversationPopup, Draft, Log);
        Loc.Attach(this, ShowState);
    }

    internal void Configure(string slot, LinkSettings options)
    {
        var old = _options;
        if (old != null && _slot == slot &&
            old.Work with { ShowTaskOnHover = options.Work.ShowTaskOnHover, OpenAppOnClick = options.Work.OpenAppOnClick,
                Proxy = options.Work.Proxy, AutoTakeover = options.Work.AutoTakeover } == options.Work)
        {
            _options = options;
            bool changed = PetConversation.ChatBinding(old) != PetConversation.ChatBinding(options);
            if (changed || old.Work.Proxy != options.Work.Proxy)
            {
                CloseModels();
                if (changed) _turn?.Cancel();
                if (_turn == null)
                {
                    ReleaseChat();
                    ShowState();
                }
            }
            return;
        }
        if (old == null || _slot != slot) _newWindow = null;
        else if (old.Work.MainAgent != options.Work.MainAgent) _newWindow ??= true;
        _options = options;
        _slot = slot;
        ClearChat();
    }

    internal bool TryReleaseForCleanup()
    {
        if (_turn != null || _loading != null) return false;
        _newWindow = false;
        ClearChat();
        return true;
    }

    private void ClearChat()
    {
        CloseModels();
        _turn?.Cancel();
        _turn = null;
        ReleaseChat();
        _unread = false;
        // 切换存档或对话后，撤销操作也只能看到本窗口的输入。
        Draft.IsUndoEnabled = false;
        Draft.Clear();
        Draft.IsUndoEnabled = true;
        Messages.Children.Clear();
        ShowState();
    }

    private void ReleaseChat()
    {
        _chat?.Dispose();
        _chat = null;
    }

    private void ShowProgress()
    {
        long elapsed = (Environment.TickCount64 - _sentAt) / 1000;
        Status.Text = elapsed == 0 ? _phase : Loc.Format($"{_phase}  ·  {elapsed} 秒");
    }

    private void ShowState()
    {
        var provider = _options?.Work.MainAgent;
        var busy = _turn != null;
        var expanded = Details.Visibility == Visibility.Visible;
        var source = provider == AgentKind.ClaudeCode
            ? (_options!.Work.ClaudeApi ? "Claude API" : Loc.Text("Claude 订阅"))
            : provider?.ShortName();
        Caption.Text = provider == null ? Loc.Text("设置桌宠对话") :
            expanded ? Loc.Format($"萝莉链接  ·  {source}") :
            busy ? Loc.Text("正在回复…") : _unread ? Loc.Text("有新回复，点这里看看") : Loc.Format($"和{_pet.Name}说…  ·  {source}");
        SendButton.Content = busy ? Loc.Text("停止") : Loc.Text("发送");
        ResetButton.IsEnabled = !busy;
        DisplayModel(busy);
        if (busy) ShowProgress();
        else Status.Text = _chat?.LastCacheRead is { } read
            ? Loc.Format($"上次调用 · 缓存读取 {read:N0} tokens") : Loc.Text("Ctrl + Enter 发送");
        if (provider == null) Fold(this, new RoutedEventArgs());
    }

    private void Expand(object sender, RoutedEventArgs e)
    {
        if (_options?.Work.MainAgent == null) { Setting(); return; }
        _unread = false;
        if (Details.Visibility != Visibility.Visible)
        {
            Details.Visibility = FoldButton.Visibility = Visibility.Visible;
            Details.BeginAnimation(MaxHeightProperty, new DoubleAnimation(0, 422, TimeSpan.FromMilliseconds(160))
            {
                DecelerationRatio = .75, FillBehavior = FillBehavior.Stop
            });
            ShowState();
        }
        _placement.Open();
        Draft.Focus();
        Log.ScrollToEnd();
    }

    private void Fold(object sender, RoutedEventArgs e)
    {
        if (Details.Visibility == Visibility.Collapsed) return;
        CloseModels();
        _placement.Close();
        Details.Visibility = FoldButton.Visibility = Visibility.Collapsed;
        ShowState();
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) Fold(sender, e);
        else if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control && Draft.IsKeyboardFocused)
        {
            if (_turn == null) Submit();
        }
        else return;
        e.Handled = true;
    }

    private void SettingsClick(object sender, RoutedEventArgs e) => Setting();
    private void Reset(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = ResetButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        void AddChoice(string label, bool inherit)
        {
            var item = new MenuItem { Header = label };
            item.Click += (_, _) =>
            {
                if (_turn != null) return;
                _newWindow = inherit;
                ClearChat();
                Draft.Focus();
            };
            menu.Items.Add(item);
        }
        AddChoice(Loc.Text("新对话 · 接上最后一组问答"), true);
        AddChoice(Loc.Text("新对话 · 不带上次问答"), false);
        menu.IsOpen = true;
    }
    private void Send(object sender, RoutedEventArgs e)
    {
        if (_turn == null) Submit();
        else _turn.Cancel();
    }

    private async void Submit()
    {
        if (_turn != null || _options?.Work.MainAgent == null || string.IsNullOrWhiteSpace(Draft.Text)) return;
        CloseModels();
        bool codex = _options.Work.MainAgent == AgentKind.Codex;
        var options = _options;
        using var deadline = new CancellationTokenSource(codex ? CodexChat.ReplyTimeout : TimeSpan.FromMinutes(2));
        using var turn = _turn = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        _sentAt = Environment.TickCount64;
        _phase = codex ? Loc.Text("启动 Codex…") : Loc.Text("思考中…");
        var elapsed = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromSeconds(1) };
        elapsed.Tick += (_, _) => { if (_turn == turn) ShowProgress(); };
        elapsed.Start();
        var input = Draft.Text;
        Draft.Clear();
        Add(input, true);
        ShowState();
        Draft.Focus();
        string response;
        bool failed = false;
        try
        {
            _chat ??= new PetConversation(PetWorkspace.For(_slot), _options, _read, _pet);
            if (_newWindow.HasValue)
            {
                _chat.NewWindow(_newWindow.Value);
                _newWindow = null;
            }
            response = await _chat.ReplyAsync(input, state =>
            {
                if (_turn != turn) return;
                _phase = state;
                ShowProgress();
            }, turn.Token);
        }
        catch (OperationCanceledException)
        {
            failed = true;
            response = !deadline.IsCancellationRequested ? Loc.Text("已停止等待。") :
                codex ? Loc.Text("Codex 3 分钟内未完成回复，请检查「工作 → 对话代理」和网络连接。") : Loc.Text("等待回复超时。");
        }
        catch (Exception ex)
        {
            failed = true;
            response = ex is IOException ? ex.Message : Loc.Text("对话暂时不可用，请检查主 Agent 和桌宠工作区。");
        }
        finally { elapsed.Stop(); }
        if (_turn != turn) return;
        _turn = null;
        if (options.Work.Proxy != _options.Work.Proxy ||
            PetConversation.ChatBinding(options) != PetConversation.ChatBinding(_options)) ReleaseChat();
        if (failed && Draft.Text.Length == 0) Draft.Text = input;
        Add(response, false);
        _unread = !IsVisible || Details.Visibility != Visibility.Visible;
        ShowState();
    }

    private void Add(string text, bool mine)
    {
        if (Messages.Children.Count >= 20) Messages.Children.RemoveAt(0);
        Messages.Children.Add(new Border
        {
            Background = new SolidColorBrush(mine ? Color.FromRgb(222, 234, 255) : Colors.White),
            HorizontalAlignment = mine ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            CornerRadius = new CornerRadius(12), Padding = new Thickness(12, 7, 12, 7),
            Margin = new Thickness(mine ? 34 : 0, 3, mine ? 0 : 34, 3),
            Child = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = Foreground }
        });
        Log.ScrollToEnd();
    }

    public void Dispose()
    {
        CloseModels();
        _placement.Dispose();
        _turn?.Cancel();
        _turn = null;
        _chat?.Dispose();
        _chat = null;
    }
}
