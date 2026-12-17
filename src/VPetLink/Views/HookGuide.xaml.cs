using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace VPet.Plugin.VPetLink;

internal partial class HookGuide : Window
{
    private readonly Binding _binding;
    private readonly Func<LinkView?> _read;
    private readonly CancellationTokenSource _stop = new();
    private bool _checked;
    internal event Action<HookReview>? Reviewed;

    internal HookGuide(Binding binding, Func<LinkView?> read)
    {
        InitializeComponent();
        _binding = binding;
        _read = read;
        MaxHeight = Math.Max(MinHeight, SystemParameters.WorkArea.Height - 48);
        bool codex = binding.Source == SourceKind.Hooks;
        ApplyLabels();
        Loc.Attach(this, ApplyLabels);
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(500) };
        timer.Tick += (_, _) => Refresh();
        Loaded += async (_, _) =>
        {
            Refresh();
            timer.Start();
            if (codex && CheckButton.Visibility == Visibility.Visible) await CheckAsync(false);
        };
        Closed += (_, _) => { timer.Stop(); _stop.Cancel(); _stop.Dispose(); };
    }

    private void ApplyLabels()
    {
        if (Steps.Visibility == Visibility.Collapsed) { ShowEntries(); return; }
        Refresh();
        if (!_checked) Result.Text = Loc.Text("可随时在绑定列表中点击「指引」重新打开。");
        Title = Loc.Format($"{_binding.Agent.Name()} · 绑定指引");
        Heading.Text = Loc.Format($"{_binding.Agent.Name()} 钩子（Hook）");
        bool codex = _binding.Source == SourceKind.Hooks;
        CleanupSection.Visibility = codex ? Visibility.Visible : Visibility.Collapsed;
        if (PetData.Isolated)
        {
            CleanupHeading.Text = Loc.Text("查看活跃状态");
            CleanupHint.Text = Loc.Text("开发隔离模式下，共享通道的会话记录仅供查看。");
            DismissButton.Visibility = Visibility.Collapsed;
        }
        Steps.Text = codex
            ? Loc.Text("1. 打开 Codex 设置，找到「钩子」。英文界面可搜索 Hook。命令行用户可输入 /hooks。\n\n") +
              Loc.Format($"2. 检查当前通道 {_binding.Address} 中调用 VPetLink.Hooks.dll 的项目，确认来源后信任并启用。已信任的项目无需重复操作。\n\n") +
              Loc.Text("3. 返回这里检查绑定。下一次正常使用 Codex 时，桌宠会自动显示收到的事件。")
            : Loc.Text("1. 在 Antigravity 中开启新会话。已打开的客户端可能需要重启才能加载配置。\n\n") +
              Loc.Text("2. 若收不到事件，打开 Hooks 或在命令行输入 /hooks，检查 vpetlink 分组已启用。");
        Scope.Text = codex
            ? Loc.Text("通过本机 Codex 查询钩子信任状态。点击「检查绑定」还会自检转发器。检查不会提交任务或更改授权。")
            : Loc.Text("检查会读取钩子配置并运行本机转发器自检。收到实际事件后，状态会自动更新。");
    }

    internal void ShowEntries()
    {
        Title = Loc.Text("Codex · 会话记录");
        Heading.Text = $"Codex · {_binding.Address}";
        Steps.Visibility = ConnectionStatus.Visibility = Scope.Visibility = CheckButton.Visibility = Visibility.Collapsed;
        CleanupSection.IsExpanded = true;
    }

    private void Refresh()
    {
        var source = _read();
        Live.Text = source?.ReceivedEvent == true ? Loc.Text("已收到本机联动事件") :
            source?.Ready == true ? Loc.Text("已恢复缓存，等待新事件") :
            source is { AwaitingEvent: false } ? source.Connection : Loc.Text("已绑定，等待首个事件");
    }

    private sealed record CacheItem(HookEntry Entry)
    {
        public string Status
        {
            get
            {
                string role = Entry.Agent.ParentId == null ? Loc.Text("主会话") : Loc.Text("子代理");
                string id = Entry.Agent.Id[(Entry.Agent.Id.LastIndexOf('/') + 1)..];
                if (Guid.TryParse(id, out var guid)) role += " " + guid.ToString("N")[^8..];
                return Loc.Format($"{role}   ·   {Entry.Agent.State.Label()}   ·   最近更新 {Entry.Updated.ToLocalTime():MM-dd HH:mm:ss}");
            }
        }
        public string Identity => Entry.Agent.ParentId is { } parent
            ? Loc.Format($"父会话  {parent}\n子代理  {Entry.Agent.Id[(Entry.Agent.Id.LastIndexOf('/') + 1)..]}")
            : Loc.Format($"会话  {Entry.Agent.Id}");
    }

    private void SelectEntry(object sender, RoutedEventArgs e)
    {
        DismissButton.IsEnabled = !PetData.Isolated && Entries.SelectedItem is CacheItem;
        DismissButton.Opacity = DismissButton.IsEnabled ? 1 : .5;
    }

    private async void RefreshEntries(object sender, RoutedEventArgs e) => await UpdateEntriesAsync();

    private async void DismissEntry(object sender, RoutedEventArgs e)
    {
        if (!PetData.Isolated && Entries.SelectedItem is CacheItem selected &&
            MessageBox.Show(this, Loc.Format($"确认清理这一条联动状态？使用同一通道的桌宠都会同步更新。\n\n{selected.Identity}"),
                Loc.Text("清理残留状态"), MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) == MessageBoxResult.OK)
            await UpdateEntriesAsync(selected.Entry);
    }

    private async Task UpdateEntriesAsync(HookEntry? expected = null)
    {
        if (_binding.Source != SourceKind.Hooks || !RefreshButton.IsEnabled) return;
        var token = _stop.Token;
        RefreshButton.IsEnabled = false;
        Entries.SelectedIndex = -1;
        Entries.IsEnabled = false;
        CleanupResult.Text = expected == null ? Loc.Text("正在读取缓存…") : Loc.Text("正在清理…");
        try
        {
            var cache = HookCache.ForRelay(HookSetup.Relay, _binding.Address);
            if (cache == null) { CleanupResult.Text = Loc.Text("此转发器没有共享缓存。"); return; }
            var (changed, items) = await Task.Run(() =>
            {
                bool dismissed = expected != null && !PetData.Isolated && cache.TryDismiss(expected);
                var state = cache.Read();
                state.Prune(DateTime.UtcNow);
                var active = state.Entries.Values.Where(state.Visible)
                    .OrderBy(entry => entry.Updated).Select(entry => new CacheItem(entry)).ToArray();
                return (dismissed, active);
            }, token);
            if (token.IsCancellationRequested) return;
            Entries.ItemsSource = items;
            Entries.SelectedIndex = -1;
            Entries.IsEnabled = true;
            Entries.Visibility = items.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            CleanupResult.Text = changed ? Loc.Text("已清理选中状态，桌宠将在几秒内更新。") :
                expected != null ? Loc.Text("记录已变化或缓存正忙，未清理。请核对刷新后的列表。") :
                items.Length == 0 ? Loc.Text("当前通道没有活跃记录。") : Loc.Format($"共 {items.Length} 条，最早更新的排在前面。");
        }
        catch (Exception)
        {
            if (!token.IsCancellationRequested) CleanupResult.Text = Loc.Text("无法访问本机缓存，请稍后刷新列表。");
        }
        finally
        {
            if (!token.IsCancellationRequested) RefreshButton.IsEnabled = true;
        }
    }

    private async void Check(object sender, RoutedEventArgs args) => await CheckAsync(true);

    private async Task CheckAsync(bool selfTest)
    {
        var token = _stop.Token;
        _checked = true;
        CheckButton.IsEnabled = false;
        Result.Foreground = Foreground;
        Result.Text = Loc.Text("正在检查…");
        try
        {
            if (_binding.Source == SourceKind.Hooks)
            {
                var result = await Task.Run(() => CodexHookCheck.CheckAsync(_binding.Address, token, selfTest), token);
                if (token.IsCancellationRequested) return;
                Result.Text = result.Message;
                Result.Foreground = result.Verified ? Brushes.Teal : Brushes.SaddleBrown;
                Reviewed?.Invoke(result);
            }
            else
            {
                var result = await Task.Run(AntigravitySetup.Check, token);
                if (!token.IsCancellationRequested) Result.Text = result;
            }
        }
        catch (Exception)
        {
            if (!token.IsCancellationRequested) Result.Text = Loc.Text("暂时无法核实配置，请在客户端的钩子设置中查看。");
        }
        finally
        {
            if (!token.IsCancellationRequested) { Refresh(); CheckButton.IsEnabled = true; }
        }
    }
}
