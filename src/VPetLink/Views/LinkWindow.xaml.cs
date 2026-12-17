using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace VPet.Plugin.VPetLink;

internal partial class LinkWindow : Window
{
    private readonly Action<LinkSettings> _save;
    private readonly Action<LinkSettings, PreviewKind?> _preview;
    private readonly AgentRow[] _rows = Enum.GetValues<AgentKind>().Select(kind => new AgentRow(kind)).ToArray();
    private bool _previewing;
    private string _webSocket = "ws://127.0.0.1:4500";
    private string _channel = "default";
    private SourceKind _lastSource;
    private LinkSettings _saved;
    private bool _installing;
    private readonly CancellationTokenSource _lifetime = new();
    private int _reviewVersion;
    private readonly string _slot;
    private CancellationTokenSource? _login;
    private readonly Action _showGameSettings;
    private readonly Func<bool> _releaseChat;
    private sealed record Voice(AgentKind? Agent, string Name);
    private Dictionary<PreviewKind, string> _previewNames = new();
    private static Dictionary<PreviewKind, string> PreviewNames() => new()
    {
        [PreviewKind.Full] = Loc.Text("完整联动"),
        [PreviewKind.Run] = Loc.Text("环绕跑"),
        [PreviewKind.HighFive] = Loc.Text("双人击掌"),
        [PreviewKind.Music] = Loc.Text("听歌起舞"),
        [PreviewKind.SkipRope] = Loc.Text("三人跳绳"),
        [PreviewKind.Volley] = Loc.Text("彩球接力"),
        [PreviewKind.Tug] = Loc.Text("四人拔河"),
        [PreviewKind.Train] = Loc.Text("小火车"),
        [PreviewKind.Pyramid] = Loc.Text("叠罗汉")
    };

    internal LinkWindow(string slot, LinkSettings settings, Action<LinkSettings> save, Action<LinkSettings, PreviewKind?> preview,
        Action showGameSettings, Func<bool> releaseChat, bool dshChatInstalled)
    {
        InitializeComponent();
        _releaseChat = releaseChat;
        _save = save;
        _preview = preview;
        _slot = slot;
        Closed += (_, _) => { _login?.Cancel(); _lifetime.Cancel(); };
        _showGameSettings = showGameSettings;
        _saved = settings;
        Height = Math.Clamp(SystemParameters.WorkArea.Height - 48, MinHeight, Height);
        Width = Math.Clamp(SystemParameters.WorkArea.Width - 38, MinWidth, Width);
        Mascot.Source = Portrait.Value;
        Limit.ItemsSource = Enumerable.Range(0, LinkSettings.MaxCompanions + 1);
        Limit.SelectedItem = settings.CompanionLimit;
        BySession.IsChecked = settings.CompanionSource == CompanionSource.Session;
        ByAgent.IsChecked = settings.CompanionSource == CompanionSource.SubAgent;
        FollowBoth.IsChecked = settings.CompanionSource == CompanionSource.Both;
        FollowNone.IsChecked = settings.CompanionSource == CompanionSource.None;
        Visits.IsChecked = settings.AmbientVisits;
        Companion.IsChecked = settings.Mode == LinkMode.Companion;
        Assistant.IsChecked = settings.Mode == LinkMode.Assistant;
        Agents.ItemsSource = _rows;
        HoverTask.IsChecked = settings.Work.ShowTaskOnHover;
        ClickTask.IsChecked = settings.Work.OpenAppOnClick;
        ShareTitles.IsChecked = settings.Work.ShareTaskTitles;
        PetReactions.IsChecked = settings.Work.AllowPetReactions;
        CrossAgent.IsChecked = settings.Work.ShareAcrossAgents;
        ClaudeLocal.IsChecked = !settings.Work.ClaudeApi;
        ClaudeApi.IsChecked = settings.Work.ClaudeApi;
        ProxyAddress.Text = settings.Work.Proxy.Address;
        DshChat.IsChecked = dshChatInstalled;
        ClaudeHour.IsChecked = settings.Work.ClaudeHourCache;
        static void Options(ComboBox box, int value, params int[] values)
        {
            box.ItemsSource = values.Append(value).Distinct().Order().ToArray();
            box.SelectedItem = value;
        }
        Options(WorkIdle, settings.WorkIdleMinutes, 0, 1, 3, 5, 10, 15, 30, 45, 60, 90, 120, 240, 480, 1440);
        Options(ContextTime, settings.Work.ContextMinutes, 5, 10, 15, 30, 60, 120);
        Options(ContextChange, settings.Work.ChangePercent, 10, 20, 30, 40, 50, 75);
        Options(ContextCooldown, settings.Work.CooldownMinutes, 0, 5, 10, 15, 30, 60);
        Options(IdleTime, settings.Work.IdleMinutes, 15, 30, 60, 120, 240, 480, 1440);
        Persona.Text = WorkOptions.NormalizePersona(settings.Work.Persona);
        Pages.SelectionChanged += (_, e) =>
        {
            if (e.OriginalSource != Pages) return;
            UpdateFooter();
            if (CleanupPage.IsSelected && IsLoaded) StartScan();
        };

        var codex = Saved(AgentKind.Codex);
        if (codex?.Source == SourceKind.WebSocket) _webSocket = codex.Address;
        if (codex?.Source == SourceKind.Hooks) _channel = codex.Address;
        OpenCodeAddress.Text = Saved(AgentKind.OpenCode)?.Address ?? "";
        ApplyLabels();
        Loc.Attach(this, RefreshLanguage);
        foreach (var row in _rows) row.Refresh(Saved(row.Kind), null);
        Loaded += async (_, _) =>
        {
            if (Saved(AgentKind.Codex) is { Source: SourceKind.Hooks } binding)
                await ReviewCodexAsync(binding);
        };
    }

    private void RefreshLanguage()
    {
        if (Persona.Text.Length > 0 && WorkOptions.IsBuiltIn(Persona.Text)) Persona.Text = WorkOptions.Loris;
        ApplyLabels();
        UpdateFooter();
        UpdateAgentHint();
        foreach (var row in _rows) row.Refresh(Saved(row.Kind), row.View);
    }

    private void ApplyLabels()
    {
        var pack = Sets.SelectedValue as string ?? _saved.CompanionPackId;
        var takeover = TakeoverMode.SelectedValue as bool? ?? _saved.Work.AutoTakeover;
        var proxy = ProxyMode.SelectedValue as ChatProxyMode? ?? _saved.Work.Proxy.Mode;
        var agent = MainAgent.SelectedItem is Voice selected ? selected.Agent : _saved.Work.MainAgent;
        var connection = Source.SelectedValue as SourceKind? ?? Saved(AgentKind.Codex)?.Source ?? SourceKind.Hooks;
        PreviewActions.ItemsSource = _previewNames = PreviewNames();
        VersionLabel.Text = $"{PluginInstance.Source(PluginInstance.Location)} · {PluginInstance.Version}";
        VersionLabel.ToolTip = Loc.Format($"插件位置\n{PluginInstance.Location}\n\n存档目录\n{PetData.Root}");
        if (PetData.Isolated)
        {
            CleanHooks.Visibility = Visibility.Collapsed;
            EnvironmentNotice.Visibility = Visibility.Visible;
            EnvironmentText.Text = Loc.Text("开发隔离 · 使用独立的插件设置和对话工作区。游戏养成数据和 Agent 账号用量仍会正常变化。");
            BindingHint.Text = Loc.Text("绑定和解绑只影响本测试存档。钩子与 DeepSeek Harness 使用已有的联动组件。");
            MaintenanceHint.Text = Loc.Text("开发隔离期间共用组件仅供查看。占用统计仅包含测试存档。");
            ListenOnly.IsChecked = true;
            ListenOnly.IsEnabled = false;
            BindAgy.Content = Loc.Text("仅绑定");
            DshTitleHint.Text = Loc.Text("标题同步使用普通模式中已配对的桌面版或 Web 版状态插件。");
            WebProfile.Visibility = DshChat.Visibility = DshInstall.Visibility = Visibility.Collapsed;
        }
        Slot.Text = _slot.Length == 0 ? Loc.Text("主桌宠") : Loc.Format($"桌宠 · {_slot.TrimStart('-')}");
        Sets.ItemsSource = CompanionSets.Options;
        Sets.SelectedValue = pack;
        TakeoverMode.ItemsSource = new Dictionary<bool, string>
        {
            [true] = Loc.Text("自动接管（默认）"),
            [false] = Loc.Text("仅在游戏设置中手动选择")
        };
        TakeoverMode.SelectedValue = takeover;
        ProxyMode.ItemsSource = new Dictionary<ChatProxyMode, string>
        {
            [ChatProxyMode.System] = Loc.Text("系统代理（默认）"),
            [ChatProxyMode.Custom] = Loc.Text("指定代理"),
            [ChatProxyMode.Direct] = Loc.Text("不使用代理")
        };
        ProxyMode.SelectedValue = proxy;
        Voice[] voices = [new(null, Loc.Text("关闭桌宠对话")), new(AgentKind.Codex, "Codex · ChatGPT"),
            new(AgentKind.ClaudeCode, "Claude Code"), new(AgentKind.Antigravity, Loc.Text("Antigravity CLI（实验性）")),
            new(AgentKind.OpenCode, "OpenCode V2"), new(AgentKind.DeepSeek, Loc.Text("DeepSeek Harness · 桌面版"))];
        MainAgent.ItemsSource = voices;
        MainAgent.SelectedItem = voices.FirstOrDefault(v => v.Agent == agent) ?? voices[0];
        Source.ItemsSource = new Dictionary<SourceKind, string>
        {
            [SourceKind.Hooks] = Loc.Text("通用连接 · Codex 钩子（Hook）"),
            [SourceKind.SharedServer] = Loc.Text("本机共享服务"),
            [SourceKind.WebSocket] = Loc.Text("本机 WebSocket")
        };
        Source.SelectedValue = connection;
        UpdateSourceHint(connection);
    }

    private AgentRow CodexRow => _rows.Single(r => r.Kind == AgentKind.Codex);

    private async Task ReviewCodexAsync(Binding binding)
    {
        int version = ++_reviewVersion;
        var token = _lifetime.Token;
        HookReview result;
        try { result = await Task.Run(() => CodexHookCheck.CheckAsync(binding.Address, token, selfTest: false), token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch (Exception) { result = CodexHookCheck.Unknown; }
        if (!token.IsCancellationRequested && version == _reviewVersion && Saved(AgentKind.Codex) == binding)
            CodexRow.SetReview(result);
    }

    private static readonly Lazy<BitmapImage> Portrait = new(() =>
    {
        using var stream = typeof(LinkWindow).Assembly.GetManifestResourceStream("VPetLink.LittleLoris.png");
        var image = new BitmapImage();
        image.BeginInit();
        image.StreamSource = stream;
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.SourceRect = new Int32Rect(89, 20, 110, 110);
        image.EndInit();
        image.Freeze();
        return image;
    });

    private void UpdateFooter()
    {
        bool show = LinkPage.IsSelected || PetsPage.IsSelected || _previewing;
        PreviewButton.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (_installing) { PreviewButton.Visibility = Visibility.Collapsed; return; }
        FooterHint.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        FooterHint.Text = CleanupPage.IsSelected ? Loc.Text("清理操作确认后立即生效") : Loc.Text("设置按桌宠存档独立保存");
    }

    private Binding? Saved(AgentKind kind) => _saved.Bindings.FirstOrDefault(b => b.Agent == kind);

    internal void ShowDuplicateNotice()
    {
        EnvironmentNotice.Visibility = Visibility.Visible;
        if (EnvironmentText.Text.Length > 0) EnvironmentText.Text += "\n";
        EnvironmentText.Text += Loc.Text("检测到重复加载，本宠仅启用一份萝莉链接。");
    }

    internal void ShowWork() => WorkPage.IsSelected = true;

    private void OpenGameSettings(object sender, RoutedEventArgs e) => _showGameSettings();
    private void ResetPersona(object sender, RoutedEventArgs e) => Persona.Text = WorkOptions.Loris;

    private void InsertName(object sender, RoutedEventArgs e)
    {
        var token = (string)((Button)sender).Content;
        var start = Persona.SelectionStart;
        Persona.Focus();
        var warning = Loc.Format($"人格最多可填写 {Persona.MaxLength} 个字符，请先缩短内容。");
        if (Persona.Text.Length - Persona.SelectionLength + token.Length > Persona.MaxLength)
        {
            Error.Text = warning;
            return;
        }
        if (Error.Text == warning) Error.Text = "";
        Persona.SelectedText = token;
        Persona.Select(start + token.Length, 0);
    }

    private void ChangeMainAgent(object sender, SelectionChangedEventArgs e)
        => UpdateAgentHint();

    private void ChangeTakeoverMode(object sender, SelectionChangedEventArgs e) =>
        TakeoverHint.Text = TakeoverMode.SelectedValue is false
            ? Loc.Text("手动模式下不会主动替换聊天栏。若当前由插件自动接管，保存后会恢复原聊天栏。请到「游戏设置 → 系统 → 自定义聊天接口」选择「萝莉链接」。")
            : Loc.Text("启用对话后自动接管聊天栏。你在游戏设置中改选其他接口时，自动接管会暂停。关闭对话或切换到手动模式时，会恢复接管前的聊天栏。");

    private void ClaudeModeChanged(object sender, RoutedEventArgs e) => UpdateAgentHint();

    private void UpdateAgentHint()
    {
        var agent = (MainAgent.SelectedItem as Voice)?.Agent;
        bool localClaude = agent == AgentKind.ClaudeCode && ClaudeApi.IsChecked != true;
        ShareTitles.IsEnabled = PetReactions.IsEnabled = agent != null;
        ClaudeMode.Visibility = agent == AgentKind.ClaudeCode ? Visibility.Visible : Visibility.Collapsed;
        ProxyPanel.Visibility = agent is null or AgentKind.Codex or AgentKind.ClaudeCode or AgentKind.Antigravity
            ? Visibility.Visible : Visibility.Collapsed;
        ClaudeCache.Visibility = agent == AgentKind.ClaudeCode && !localClaude ? Visibility.Visible : Visibility.Collapsed;
        Login.Visibility = agent == AgentKind.Codex || localClaude ? Visibility.Visible : Visibility.Collapsed;
        Login.Content = localClaude ? Loc.Text("检查登录") : Loc.Text("检查 / 登录");
        LoginStatus.Visibility = Visibility.Collapsed;
        SignInAgain.Visibility = Visibility.Collapsed;
        AgentHint.Text = agent switch
        {
            AgentKind.Codex => Loc.Text("自动查找本机 Codex CLI 和商店版。首次使用请点「检查 / 登录」为这只桌宠授权 ChatGPT，之后复用登录。"),
            AgentKind.Antigravity => Loc.Text("需先在官方 agy.exe 登录。发送前检查专用 Agent 和工具范围。CLI 可能保存本地会话并消耗额度。"),
            AgentKind.ClaudeCode when localClaude => Loc.Text("用本机原版 claude.exe 2.1.259+ 的订阅在桌宠内聊天。请先在 Claude Code 中用 /login 登录。发送时消耗账号额度，额外用量以账号设置为准。"),
            AgentKind.ClaudeCode => Loc.Text("桌宠内对话使用官方 claude.exe 2.1.259+ 和 ANTHROPIC_API_KEY。由 Anthropic API 单独计费。"),
            AgentKind.OpenCode => Loc.Text("在「联动」中绑定 OpenCode V2。按本机服务的模型计费，复用独立受限会话，记录保存在该服务中。"),
            AgentKind.DeepSeek => DeepSeekSetup.ChatInstalled
                ? Loc.Text("使用桌面版已登录的 DeepSeek Account 模型。轻量对话消耗账号额度，工具交互明文保存在本宠工作区。")
                : PetData.Isolated ? Loc.Text("请先在普通模式下安装并启用 DSH 桌面版的桌宠对话。")
                : Loc.Text("请完全退出 DSH 桌面版，在「联动 → 高级连接设置」勾选「安装时启用桌宠对话」，安装并绑定后重启 DSH。"),
            _ => Loc.Text("选择主 Agent 并保存即可启用对话。状态联动可以独立使用。")
        };
    }

    private void ProxyChanged(object sender, RoutedEventArgs args)
    {
        CustomProxy.Visibility = ProxyMode.SelectedValue is ChatProxyMode.Custom ? Visibility.Visible : Visibility.Collapsed;
        ProxyProblem.Visibility = LoginStatus.Visibility = SignInAgain.Visibility = Visibility.Collapsed;
    }

    private ChatProxy SelectedProxy()
    {
        if (ProxyPanel.Visibility != Visibility.Visible) return _saved.Work.Proxy;
        var mode = (ChatProxyMode)ProxyMode.SelectedValue;
        return new(mode, mode == ChatProxyMode.Custom ? ProxyAddress.Text.Trim() : "");
    }

    private bool ValidateProxy(ChatProxy proxy)
    {
        if (ProxyPanel.Visibility != Visibility.Visible || proxy.Error() is not { } problem) return true;
        ShowWork();
        ProxyProblem.Text = problem;
        ProxyProblem.Visibility = Visibility.Visible;
        ProxyAddress.BringIntoView();
        ProxyAddress.Focus();
        return false;
    }

    private async void CheckLogin(object sender, RoutedEventArgs args)
    {
        if (_login != null) { _login.Cancel(); return; }
        var proxy = SelectedProxy();
        if (!ValidateProxy(proxy)) return;
        using var login = _login = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        SignInAgain.Visibility = Visibility.Collapsed;
        bool again = sender == SignInAgain;
        bool claude = (MainAgent.SelectedItem as Voice)?.Agent == AgentKind.ClaudeCode;
        LoginStatus.Visibility = Visibility.Visible;
        LoginStatus.Text = claude ? Loc.Text("正在检查本机 Claude Code 登录…") : Loc.Text("正在检查桌宠登录状态，如需授权请在浏览器完成。");
        MainAgent.IsEnabled = ClaudeMode.IsEnabled = ProxyPanel.IsEnabled = false;
        Login.Content = claude ? Loc.Text("取消检查") : Loc.Text("取消登录");
        try
        {
            string directory = PetWorkspace.For(_slot).DirectoryPath();
            if (claude)
            {
                await Task.Run(() => ClaudeChat.CheckLoginAsync(directory, proxy, login.Token), login.Token);
                LoginStatus.Text = Loc.Text("已检测到本机 Claude 订阅。保存设置后可在桌宠头顶发言。");
                return;
            }
            LoginStatus.Text = await Task.Run(() => again
                ? CodexChat.ReauthenticateAsync(directory, proxy, login.Token)
                : CodexChat.LoginAsync(directory, proxy, login.Token), login.Token);
            SignInAgain.Visibility = Visibility.Visible;
        }
        catch (OperationCanceledException) { LoginStatus.Text = Loc.Text("操作已取消或超时。"); }
        catch (Exception e) { LoginStatus.Text = e is IOException ? e.Message :
            claude ? Loc.Text("无法检查登录，请检查 Claude Code 安装。") : Loc.Text("无法登录，请检查 Codex CLI。"); }
        finally
        {
            _login = null;
            MainAgent.IsEnabled = ClaudeMode.IsEnabled = ProxyPanel.IsEnabled = true;
            Login.Content = claude ? Loc.Text("检查登录") : Loc.Text("检查 / 登录");
        }
    }

    internal void Render(LinkView view, PreviewKind? preview, int companionCount, bool visiting, bool attached,
        string? mountNotice = null, bool takeoverPaused = false)
    {
        ResumeTakeover.Visibility = takeoverPaused ? Visibility.Visible : Visibility.Collapsed;
        TalkStatus.Text = !string.IsNullOrWhiteSpace(mountNotice) ? mountNotice :
            _saved.Work.MainAgent == null ? Loc.Text("桌宠对话未开启") :
            attached ? Loc.Text("已接入头顶对话框") :
            _saved.Work.AutoTakeover ? Loc.Text("等待接入头顶对话框") : Loc.Text("请在游戏设置中选择「萝莉链接」");
        foreach (var row in _rows) row.Refresh(Saved(row.Kind), view.Sources?.GetValueOrDefault(row.Kind));
        var pet = view.Pet;
        _previewing = preview != null;
        UpdateFooter();
        PreviewButton.Content = _previewing ? Loc.Text("停止预览") : Loc.Text("预览联动");
        PreviewButton.ToolTip = _previewing ? Loc.Text("恢复实际状态") : Loc.Text("本地预览三只分身和主宠状态");
        var action = preview is { } kind ? _previewNames.GetValueOrDefault(kind, Loc.Text("按上限预览")) : null;
        PreviewHeading.Text = action == null ? Loc.Text("本地预览") : Loc.Format($"正在预览 · {action}");
        StateDot.Fill = _previewing ? Brushes.MediumPurple : pet.Waiting > 0 ? Brushes.DarkOrange :
            pet.HasRunning ? Brushes.MediumSeaGreen : Brushes.LightSlateGray;
        LiveState.Text = preview == PreviewKind.Music ? Loc.Text("预览 · 普通音乐 → 高潮音乐") :
            preview == PreviewKind.Crowd ? Loc.Format($"预览 · {companionCount} 只小小桌宠") :
            preview == PreviewKind.Full ? Loc.Text("预览 · ") + pet.State.Label() :
            action != null ? Loc.Format($"预览 · {action}") :
            view.Ready ? Loc.Format($"{pet.State.Label()}   ·   {pet.Running} 运行   {pet.Waiting} 等待") :
            _saved.Bindings.Length == 0 ? Loc.Text("自由活动") : Loc.Text("等待连接");
        Connection.Text = !_previewing && CodexRow.Warning is { } warning
            ? Loc.Format($"Codex · {warning.Summary}，请查看「指引」")
            : _previewing && string.IsNullOrEmpty(view.Connection)
            ? Loc.Text("正在本地播放，结束时自动恢复实际状态。") : view.Connection;
        if (visiting && companionCount > 0) LiveState.Text += Loc.Format($"   ·   {companionCount} 只在玩");
        else if (!_previewing && view.Ready) LiveState.Text += Loc.Format($"   {companionCount} 分身");
    }

    private void RefreshSource(object sender, SelectionChangedEventArgs args)
    {
        if (Source.SelectedValue is not SourceKind kind || kind == _lastSource) return;
        if (_lastSource == SourceKind.WebSocket) _webSocket = Address.Text;
        if (_lastSource == SourceKind.Hooks) _channel = Address.Text;
        _lastSource = kind;
        Address.Visibility = kind == SourceKind.SharedServer ? Visibility.Collapsed : Visibility.Visible;
        Address.Text = kind == SourceKind.Hooks ? _channel : _webSocket;
        UpdateSourceHint(kind);
    }

    private void UpdateSourceHint(SourceKind kind)
    {
        SourceHint.Text = kind switch
        {
            SourceKind.Hooks when PetData.Isolated => Loc.Text("填写已有的钩子通道名，通常为 default。"),
            SourceKind.Hooks => Loc.Text("通道名通常保留 default。首次安装需在 Codex 的「设置 → 钩子」中确认。"),
            SourceKind.WebSocket => Loc.Text("填写已连接 Codex 客户端的本机回环地址。"),
            _ => Loc.Text("仅显示同一共享服务中的会话。需要本机 Codex CLI 或商店版。")
        };
    }

    private LinkSettings Selection() => _saved with
    {
        Mode = Assistant.IsChecked == true ? LinkMode.Assistant : LinkMode.Companion,
        WorkIdleMinutes = (int)WorkIdle.SelectedItem,
        CompanionPackId = (string)Sets.SelectedValue,
        CompanionLimit = (int)Limit.SelectedItem,
        CompanionSource = BySession.IsChecked == true ? CompanionSource.Session :
            ByAgent.IsChecked == true ? CompanionSource.SubAgent :
            FollowBoth.IsChecked == true ? CompanionSource.Both : CompanionSource.None,
        AmbientVisits = Visits.IsChecked == true,
        Work = new()
        {
            ShowTaskOnHover = HoverTask.IsChecked == true,
            OpenAppOnClick = ClickTask.IsChecked == true,
            MainAgent = (MainAgent.SelectedItem as Voice)?.Agent,
            AutoTakeover = TakeoverMode.SelectedValue is not false,
            Proxy = SelectedProxy(),
            ShareTaskTitles = ShareTitles.IsChecked == true,
            AllowPetReactions = PetReactions.IsChecked == true,
            ShareAcrossAgents = CrossAgent.IsChecked == true,
            ClaudeApi = (MainAgent.SelectedItem as Voice)?.Agent == AgentKind.ClaudeCode && ClaudeApi.IsChecked == true,
            ClaudeHourCache = ClaudeHour.IsChecked == true,
            ContextMinutes = (int)ContextTime.SelectedItem,
            ChangePercent = (int)ContextChange.SelectedItem,
            CooldownMinutes = (int)ContextCooldown.SelectedItem,
            IdleMinutes = (int)IdleTime.SelectedItem,
            Persona = WorkOptions.NormalizePersona(Persona.Text.Trim())
        }
    };

    private void Preview(object sender, RoutedEventArgs e) =>
        StartPreview(_previewing ? null : PreviewKind.Full);

    private void PlayAction(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: PreviewKind kind }) StartPreview(kind);
    }

    private void PlayCrowd(object sender, RoutedEventArgs e) => StartPreview(PreviewKind.Crowd);

    private void StartPreview(PreviewKind? kind)
    {
        string missingLimit = Loc.Text("请先将「最多显示」设为 1 到 20。");
        if (kind == PreviewKind.Crowd && (int)Limit.SelectedItem <= 0)
        {
            Error.Text = missingLimit;
            return;
        }
        if (Error.Text == missingLimit) Error.Text = "";
        _preview(Selection(), kind);
    }

    private void Cancel(object sender, RoutedEventArgs e) => Close();

    private void Save(object sender, RoutedEventArgs e)
    {
        if (_login != null) { Error.Text = Loc.Text("请先完成或取消登录检查。"); return; }
        var next = Selection();
        if (ValidateProxy(next.Work.Proxy) && SaveSettings(next)) Close();
    }

    private bool SaveSettings(LinkSettings next)
    {
        Error.Text = "";
        var previous = _saved;
        _saved = next;
        try
        {
            _save(next);
            if (previous.Bindings.FirstOrDefault(b => b.Agent == AgentKind.Codex) != Saved(AgentKind.Codex))
            {
                _reviewVersion++;
                CodexRow.SetReview(null);
            }
            return true;
        }
        catch (Exception ex)
        {
            _saved = previous;
            Error.Text = Loc.Text("保存失败，请检查本机数据目录的写入权限。") + ex.Message;
            return false;
        }
    }

    // 单行操作只保存连接，其他尚未应用的显示选项保留在窗口内。
    private bool SetBinding(AgentKind kind, Binding? binding)
    {
        if (binding?.Error() is { } problem) { Error.Text = problem; return false; }
        var list = _saved.Bindings.Where(b => b.Agent != kind).ToList();
        if (binding != null) list.Add(binding);
        if (!SaveSettings(_saved with { Bindings = list.OrderBy(b => b.Agent).ToArray() })) return false;
        var row = _rows.Single(r => r.Kind == kind);
        row.Refresh(binding, row.View);
        return true;
    }

    private void ToggleAgent(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: AgentRow row }) return;
        if (Saved(row.Kind) != null) { SetBinding(row.Kind, null); return; }
        switch (row.Kind)
        {
            case AgentKind.Codex: ApplyCodex(sender, e); break;
            case AgentKind.ClaudeCode: SetBinding(row.Kind, new(SourceKind.ClaudeCode, "")); break;
            case AgentKind.OpenCode: ApplyOpenCode(sender, e); break;
            case AgentKind.Antigravity: ApplyAgy(sender, e); break;
            case AgentKind.DeepSeek when PetData.Isolated: ListenDsh(sender, e); break;
            case AgentKind.DeepSeek: InstallDsh(sender, e); break;
        }
    }

    private void ApplyOpenCode(object sender, RoutedEventArgs e) =>
        SetBinding(AgentKind.OpenCode, new(SourceKind.OpenCode, OpenCodeAddress.Text.Trim()));

    private void ApplyCodex(object sender, RoutedEventArgs e)
    {
        var kind = (SourceKind)Source.SelectedValue;
        var binding = new Binding(kind, kind == SourceKind.SharedServer ? "" : Address.Text.Trim());
        if (kind == SourceKind.Hooks) BindHook(binding);
        else SetBinding(AgentKind.Codex, binding);
    }

    private void ApplyAgy(object sender, RoutedEventArgs e) => BindHook(new(SourceKind.Antigravity, ""));

    private async void BindHook(Binding binding)
    {
        if (_installing) return;
        Error.Text = binding.Error() ?? "";
        if (Error.Text.Length > 0) return;
        bool codex = binding.Agent == AgentKind.Codex;
        HookInstall? created = null;
        try
        {
            if (!PetData.Isolated && ListenOnly.IsChecked != true)
            {
                var file = codex ? HookSetup.UserFile() : AntigravitySetup.UserFile();
                string target = codex ? Loc.Format($"Codex 通道 {binding.Address}") : Loc.Text("Antigravity 的 vpetlink 分组");
                string prompt = Loc.Format($"为 {target} 安装钩子并绑定这只桌宠？\n\n将自检并安装当前用户共用的转发器，迁移本插件的旧路径。修改前备份配置。其他使用该配置的桌宠也会生效。\n\n") +
                    (codex ? Loc.Text("在本机缓存状态和标识。首次安装或定义变化后需在 Codex 内确认。") : Loc.Text("仅向本机转发状态和标识，可能需要新开会话。"));
                if (MessageBox.Show(this, Loc.Format($"{prompt}\n\n配置文件（修改前备份已有文件）\n{file}\n\n转发工具\n{HookSetup.Relay}"),
                    Loc.Format($"绑定 {binding.Agent.Name()}"), MessageBoxButton.OKCancel,
                    MessageBoxImage.Information, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;

                SetBusy(true, Loc.Text("正在检查运行环境并配置钩子…"));
                created = await Task.Run(() => HookSetup.Install(file, binding));
                if (_lifetime.IsCancellationRequested) return;
                SetBusy(false);
            }
            if (SetBinding(binding.Agent, binding)) ShowGuide(binding);
            else if (created is { CanEdit: true } && !BindingUsage.Matches(Saved(binding.Agent), binding))
            {
                string failure = Error.Text;
                if (Confirm(Loc.Text("绑定未保存"), Loc.Format($"{failure}\n\n要清理这次新增的 {binding.Agent.Name()} 钩子吗？将重新核对其他桌宠的占用并备份配置。\n\n{created.File}")))
                    await CleanApproved([created], failure);
                else Error.Text += Loc.Text(" 钩子已保留，可稍后在「清理」中移除。");
            }
            else if (ListenOnly.IsChecked != true) Error.Text += Loc.Text(" 钩子已写入，可在「清理」中检查或移除。");
        }
        catch (Exception ex) { Error.Text = Loc.Text("钩子设置失败。") + ex.Message; }
        finally { SetBusy(false); }
    }

    private void OpenGuide(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: AgentRow row } && Saved(row.Kind) is { } binding)
            ShowGuide(binding);
    }

    private void ShowGuide(Binding binding, bool showEntries = false)
    {
        var row = _rows.Single(r => r.Kind == binding.Agent);
        var guide = new HookGuide(binding, () => Saved(binding.Agent) == binding ? row.View : null) { Owner = this };
        if (showEntries) guide.ShowEntries();
        else if (binding.Source == SourceKind.Hooks)
            guide.Reviewed += result =>
            {
                if (Saved(AgentKind.Codex) != binding) return;
                _reviewVersion++;
                row.SetReview(result);
            };
        guide.Resources[typeof(Button)] = Resources[typeof(Button)];
        guide.ShowDialog();
    }

    private void ListenDsh(object sender, RoutedEventArgs e) =>
        SetBinding(AgentKind.DeepSeek, new(SourceKind.DeepSeek, ""));
    private async void InstallDsh(object sender, RoutedEventArgs e) => await ChangeDsh(false);

    private async Task ChangeDsh(bool remove, bool? desktopOverride = null)
    {
        if (_installing || PetData.Isolated) return;
        bool desktop = desktopOverride ?? WebProfile.IsChecked != true;
        bool repair = !remove && desktopOverride.HasValue;
        bool chat = desktop && !remove && (repair ? DeepSeekSetup.ChatInstalled : DshChat.IsChecked == true);
        string profile = desktop ? Loc.Text("桌面版") : "Web";
        string action = remove ? Loc.Text("卸载") : repair ? Loc.Text("修复") : Loc.Text("安装");
        Error.Text = "";
        try
        {
            SetBusy(true, Loc.Text("正在核对 DSH 插件注册…"));
            var registration = await Task.Run(() => DeepSeekSetup.InspectRegistration(desktop));
            if (!IsLoaded) return;
            if (remove ? !registration.CanRemove : !registration.CanInstall)
                throw new IOException(registration.Description + Loc.Text("。请在清理页核对。"));
            if (repair && registration.Kind == DeepSeekSetup.RegistrationKind.Legacy) action = Loc.Text("迁移");
            string? command = DeepSeekSetup.FindCommand(desktop);
            if (command == null)
            {
                var file = new OpenFileDialog
                {
                    Title = Loc.Format($"选择 DeepSeek Harness {profile} 的启动程序"),
                    Filter = desktop ? "DeepSeek Harness|DeepSeek Harness.exe;dsh.cmd" : "DeepSeek Harness CLI|dsh.cmd"
                };
                if (file.ShowDialog(this) != true) return;
                command = file.FileName;
            }
            string prompt = Loc.Format($"使用 DeepSeek Harness {profile}命令行{action}本地插件？\n{registration.Description}\n\n") +
                (repair ? Loc.Text("将使用独立的本机桥接目录并重新配对，保留现有桌宠绑定。共用该配置的桌宠同步生效。\n") : "") +
                (chat ? Loc.Text("允许本机桌宠通过 DSH 的 DeepSeek Account 模型发起对话，消耗账号额度。对话记录和工具结果将保存在桌宠工作区。\n") : "") +
                (desktop ? Loc.Text("请先完全退出 DeepSeek Harness（包括托盘），操作完成后再启动。\n") : Loc.Text("配置将在重启对应服务后生效。\n")) +
                (remove ? Loc.Text("移除本版注册。仅在两版都已确认卸载且没有残留时解除本宠绑定。备份含配对资料，请勿分享。") :
                Loc.Text("插件向本机桌宠转发任务状态和标识，配对后按需附带标题。退订前请在「清理」移除。")) +
                $"\n\n{command}\n{(remove ? DeepSeekSetup.BackupRoot : DeepSeekSetup.Package)}";
            if (MessageBox.Show(this, prompt, action + Loc.Text(" DeepSeek Harness 插件"), MessageBoxButton.OKCancel,
                MessageBoxImage.Information, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
            if (remove && !CanRemoveNow(new(SourceKind.DeepSeek, ""))) return;
            FooterHint.Text = Loc.Format($"正在{action} DeepSeek Harness 插件…");
            var result = await Task.Run(async () =>
            {
                await DeepSeekSetup.UpdateAsync(command, desktop, remove, _lifetime.Token, chat);
                var current = DeepSeekSetup.InspectRegistration(desktop);
                bool detach = remove && current.CanDetach && DeepSeekSetup.InspectRegistration(!desktop).CanDetach;
                return (detach, current.Enabled);
            });
            if (!IsLoaded) return;
            SetBusy(false);
            DshChat.IsChecked = DeepSeekSetup.ChatInstalled;
            UpdateAgentHint();
            bool bound = Saved(AgentKind.DeepSeek) != null;
            if (!repair && (remove ? bound && result.detach : !bound) &&
                !SetBinding(AgentKind.DeepSeek, remove ? null : new(SourceKind.DeepSeek, "")))
            {
                Error.Text += Loc.Format($" DSH 插件已{action}，请在「清理」页核对。");
                return;
            }
            string detail = remove && bound && !result.detach ? Loc.Text("已保留两版共用的桌宠绑定。") :
                !remove && !result.Enabled ? Loc.Text("请在 DSH 的插件列表中检查启用状态。") : "";
            MessageBox.Show(this, Loc.Format($"{profile}插件已{action}。{detail}请重新启动相应的 DeepSeek Harness 客户端。"), Loc.Text("萝莉链接"));
        }
        catch (Exception ex) { Error.Text = Loc.Format($"{action}失败。{ex.Message}"); }
        finally { SetBusy(false); if (CleanupPage.IsSelected && IsLoaded) StartScan(); }
    }

    private sealed class AgentRow(AgentKind kind) : INotifyPropertyChanged
    {
        public AgentKind Kind => kind;
        public string Name => kind.Name();
        public DrawingImage Icon => AgentIcons.Get(kind);
        public Brush IconBackground => IconPlate(kind);
        public bool Bound { get; private set; }
        public HookReview? Warning { get; private set; }
        public Brush Dot => !Bound ? Brushes.Transparent : Warning == null && View?.Ready == true ? Brushes.MediumSeaGreen : Brushes.DarkOrange;
        public Visibility WarningVisibility => Warning == null ? Visibility.Collapsed : Visibility.Visible;
        public LinkView? View { get; private set; }
        public string Action { get; private set; } = Loc.Text("绑定");
        public string ActionLabel => Action + " " + Name;
        public string GuideLabel => Name + Loc.Text(" 绑定指引");
        public Visibility GuideVisibility { get; private set; } = Visibility.Collapsed;
        public string Detail { get; private set; } = "";
        public event PropertyChangedEventHandler? PropertyChanged;

        internal void SetReview(HookReview? review)
        {
            Warning = review is { Verified: false } ? review : null;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        }

        public void Refresh(Binding? binding, LinkView? view)
        {
            View = view;
            Bound = binding != null;
            string action = binding == null ? Loc.Text("绑定") : Loc.Text("解绑");
            var guide = binding?.Source is SourceKind.Hooks or SourceKind.Antigravity ? Visibility.Visible : Visibility.Collapsed;
            string detail = binding == null ? kind switch
            {
                AgentKind.Codex when PetData.Isolated => Loc.Text("桌面端和 CLI · 监听已有钩子"),
                AgentKind.Codex => Loc.Text("桌面端和 CLI · 可配置钩子"),
                AgentKind.ClaudeCode => Loc.Text("只读 CLI 可见的会话 · 免钩子"),
                AgentKind.Antigravity => Loc.Text("通过钩子接收会话和子代理状态"),
                AgentKind.OpenCode => Loc.Text("读取本机 V2 服务 · 免钩子"),
                _ => PetData.Isolated ? Loc.Text("监听已有的本机状态插件") : Loc.Text("安装本地状态插件 · 默认桌面版")
            } : view is { Ready: true } ? Loc.Format($"{view.Pet.State.Label()} · {view.Pet.ActiveSessions} 个活跃会话 · {view.Connection}") :
                view?.Connection ?? Loc.Text("正在连接…");
            if (Detail == detail && Action == action && GuideVisibility == guide) return;
            (Detail, Action, GuideVisibility) = (detail, action, guide);
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        }
    }
}
