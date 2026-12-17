using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using VPet_Simulator.Core;

namespace VPet.Plugin.VPetLink;

internal sealed class CompanionHost : IDisposable
{
    private readonly Window _owner;
    private readonly Main _main;
    private readonly FrameworkElement _anchor;
    private readonly FrameworkElement? _menu;
    private readonly FrameworkElement? _details;
    private readonly FrameworkElement? _chat;
    private readonly Grid? _backGrid;
    private readonly Canvas _front = new() { IsHitTestVisible = false, ClipToBounds = true };
    private readonly Canvas _back = new() { IsHitTestVisible = false };
    private readonly Canvas _slot = new() { IsHitTestVisible = false };
    private readonly RectangleGeometry _panelClip = new();
    private readonly RectangleGeometry _menuClip = new();
    private readonly RectangleGeometry _chatClip = new();
    private readonly RectangleGeometry _clipBounds = new();
    private readonly CombinedGeometry _visibleArea;
    private readonly DispatcherTimer _motion;
    private static readonly TimeSpan FollowInterval = TimeSpan.FromMilliseconds(6);
    private readonly Stopwatch _clock = new();
    private HwndSource? _surface;
    private CompanionInteraction? _interaction;
    private Rect _screenRect = Rect.Empty;
    private CompanionStage? _stage;
    private CompanionMember[] _members = [];
    private int _stageCapacity;
    private int _limit = LinkSettings.MaxCompanions;
    private LocalPreview? _preview;
    private string? _setId;
    private ICompanionPack? _pack;
    private bool _rendering;
    private TimeSpan? _lastRender;
    private bool _positionDirty;
    private bool _exiting;
    private bool _disposed;

    internal bool HasError { get; private set; }
    public bool ShowTaskOnHover { get; set; }
    public bool OpenAppOnClick { get; set; }
    public event Action<CompanionMember>? OpenRequested;

    internal void Reset()
    {
        if (_pack != null) ReleasePack();
        _members = [];
        HasError = false;
    }

    internal CompanionHost(Window owner, Main main, FrameworkElement? chat)
    {
        _owner = owner;
        _main = main;
        _anchor = main.FindName("MainGrid") as FrameworkElement ?? main;
        _menu = main.ToolBar.FindName("ToolBarMenu") as FrameworkElement;
        _details = main.ToolBar.FindName("BdrPanel") as FrameworkElement;
        _chat = chat;
        _backGrid = main.FindName("UIGrid_Back") as Grid;
        _visibleArea = new(GeometryCombineMode.Exclude, _clipBounds,
            new CombinedGeometry(GeometryCombineMode.Union, _panelClip,
                new CombinedGeometry(GeometryCombineMode.Union, _menuClip, _chatClip)));
        // 外层 Canvas 的期望尺寸为零，浮窗尺寸和位移都不参与宿主布局。
        _slot.Children.Add(_back);
        _motion = new DispatcherTimer(DispatcherPriority.Input, owner.Dispatcher);
        _motion.Tick += Tick;
        main.ToolBar.IsVisibleChanged += VisibilityChanged;
        if (_menu != null) _menu.SizeChanged += Follow;
        if (_details != null) _details.IsVisibleChanged += VisibilityChanged;
        if (_chat != null)
        {
            _chat.IsVisibleChanged += VisibilityChanged;
            _chat.SizeChanged += Follow;
        }
        main.WorkTimer.IsVisibleChanged += VisibilityChanged;
        main.IsVisibleChanged += VisibilityChanged;
        owner.LocationChanged += LocationChanged;
        owner.SizeChanged += Follow;
        owner.StateChanged += Follow;
        owner.DpiChanged += Follow;
        owner.IsVisibleChanged += VisibilityChanged;
        owner.Closed += OwnerClosed;
    }

    internal void Update(IReadOnlyList<ChildStatus> children, string packId, int limit, LocalPreview? preview = null)
    {
        if (_disposed) return;
        if (limit <= 0)
        {
            Reset();
            return;
        }
        _limit = Math.Min(limit, LinkSettings.MaxCompanions);
        if (_setId != packId || _preview != preview)
        {
            if (_pack != null) ReleasePack();
            _setId = packId;
            _preview = preview;
            HasError = false;
        }
        if (children.Count == 0)
        {
            if (_pack == null || _stage == null)
                Reset();
            else if (!_exiting || _stage.Limit != _limit)
            {
                // 离场时保留上一批编号和舞台尺寸，中途返回的成员也能继续沿用。
                _exiting = true;
                _stage = _stage with { Limit = _limit };
                Render();
            }
            return;
        }
        if (HasError) return;

        bool returning = _exiting;
        _exiting = false;
        var candidates = children.DistinctBy(child => child.Id);
        if (children.Count > _limit)
            candidates = candidates.OrderBy(child => child.State switch
            {
                PetState.Waiting => 0,
                PetState.Running => 1,
                _ => 2
            });
        var visible = candidates.Take(_limit).ToArray();
        if (_pack != null && visible.Length == _members.Length &&
            visible.All(child => _members.Any(m => m.Id == child.Id && m.State == child.State &&
                m.Agent == child.Agent && m.SessionId == child.SessionId && m.Title == child.Title &&
                m.IsSubAgent == child.IsSubAgent)))
        {
            if (returning || !_positionDirty && !_pack.IsFollowing) Arrange(returning);
            return;
        }
        // 先保留仍在场的全部编号，避免新来的分身占用稍后才遍历到的旧编号。
        var numbers = _members.Where(m => visible.Any(child => child.Id == m.Id))
            .ToDictionary(m => m.Id, m => m.Number);
        foreach (var child in visible)
            if (!numbers.ContainsKey(child.Id))
                numbers[child.Id] = Enumerable.Range(1, LinkSettings.MaxCompanions).First(n => !numbers.ContainsValue(n));
        _members = visible.Select(child => new CompanionMember(child.Id, numbers[child.Id], child.State,
                child.Agent, child.SessionId, child.Title) { IsSubAgent = child.IsSubAgent })
            .OrderBy(member => member.Number).ToArray();
        // 同一批分身离场时仍需原来的边缘站位，待行为包释放后再缩小浮窗。
        _stageCapacity = Math.Max(_stageCapacity, _members.Length);
        try { _pack ??= CompanionSets.Create(packId); }
        catch (Exception) { Fail(); return; }
        Arrange(true);
    }

    private void LocationChanged(object? sender, EventArgs args)
    {
        if (_disposed || _pack == null || _positionDirty) return;
        // 主窗口会分别写入横纵坐标。只记录变化，等两个坐标更新后再读取位置。
        _positionDirty = true;
        ScheduleMotion();
    }

    private void Follow(object? sender, EventArgs args) => Arrange(false);
    private void VisibilityChanged(object sender, DependencyPropertyChangedEventArgs args) => Arrange(false);
    private void OwnerClosed(object? sender, EventArgs args) => Dispose();

    private void Arrange(bool changed)
    {
        if (_disposed || _pack == null) return;
        changed |= _positionDirty;
        _positionDirty = false;
        try
        {
            var stage = CreateStage();
            if (stage == null)
            {
                if (_exiting) Reset();
                else Suspend();
                return;
            }
            if (_stage != stage || _backGrid != null && !_pack.IsFollowing && _slot.Visibility == Visibility.Collapsed)
            {
                _stage = stage;
                changed = true;
                if (_pack.IsFollowing)
                    _slot.Visibility = Visibility.Collapsed;
                else if (_backGrid != null)
                {
                    if (_slot.Parent == null) _backGrid.Children.Add(_slot);
                    _slot.Visibility = Visibility.Visible;
                    double sx = 500 / stage.Pet.Width, sy = 500 / stage.Pet.Height;
                    _back.Width = stage.Bounds.Width;
                    _back.Height = stage.Bounds.Height;
                    _back.RenderTransform = new MatrixTransform(sx, 0, 0, sy, -stage.Pet.Left * sx, -stage.Pet.Top * sy);
                    _back.Clip = new RectangleGeometry(Rect.Intersect(stage.Bounds, stage.Pet));
                }
            }
            _clock.Start();
            if (changed || _pack.IsFollowing && !_rendering) Render();
        }
        catch (Exception) { Fail(); }
    }

    private CompanionStage? CreateStage()
    {
        if (_pack == null || !_main.IsVisible || !_owner.IsVisible ||
            _owner.WindowState == WindowState.Minimized || _anchor.ActualWidth <= 0 ||
            PresentationSource.FromVisual(_owner) is not HwndSource source || source.IsDisposed)
            return null;

        var monitor = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        var screen = MonitorFromWindow(source.Handle, 0);
        if (screen == 0 || !GetMonitorInfoW(screen, ref monitor)) return null;

        // 对话框可能令整个宿主窗口增高。用主宠正方形自身作锚点，夹紧浮窗时仍保留真实偏移。
        var pet = ScreenBounds(_anchor, _anchor.ActualWidth, _anchor.ActualWidth);
        var work = monitor.Work;
        if (pet.Width <= 0 || pet.Height <= 0 || pet.Right <= work.Left || pet.Left >= work.Right ||
            pet.Bottom <= work.Top || pet.Top >= work.Bottom) return null;
        var offset = _pack.Follow(pet.Location, _clock.Elapsed) - pet.Location;
        pet.Offset(offset);
        var dpi = VisualTreeHelper.GetDpi(_owner);
        var (minWidth, minHeight) = _stageCapacity switch
        {
            <= 2 => (320, 180),
            <= 4 => (460, 256),
            <= 8 => (528, 280),
            <= 12 => (656, 375),
            _ => (792, 456)
        };
        // 本地演示只播放工作动作，按角色配置为工作牌预留同样的位置。
        var previewWork = _preview?.ShowsDesk == true && !_main.WorkTimer.IsVisible
            ? _main.Core.Graph?.GraphConfig.Works.FirstOrDefault(w => w.Graph == "workone" && w.Width > 0)
            : null;
        bool desk = previewWork != null || _main.WorkTimer.IsVisible && _main.WorkTimer.DisplayType != 3;
        minWidth = Math.Max(minWidth, _pack.MinimumStageWidth(_stageCapacity, pet.Width / dpi.DpiScaleX, desk));
        int width = Math.Min(work.Right - work.Left, (int)Math.Ceiling(Math.Max(
            pet.Width + (desk ? 312 : 200) * dpi.DpiScaleX, minWidth * dpi.DpiScaleX)));
        int normalHeight = (int)Math.Ceiling(Math.Max(pet.Height + 56 * dpi.DpiScaleY, minHeight * dpi.DpiScaleY));
        // 给桌前的动作留一排空间，屏幕下沿仍以工作区为界。
        int height = Math.Min(work.Bottom - work.Top, normalHeight + (desk ? (int)Math.Ceiling(80 * dpi.DpiScaleY) : 0));
        int x = Math.Clamp((int)Math.Round(pet.X + (pet.Width - width) / 2), work.Left, work.Right - width);
        int y = Math.Clamp((int)Math.Round(pet.Y + (pet.Height - normalHeight) / 2), work.Top, work.Bottom - height);

        if (_surface is null || _surface.IsDisposed)
        {
            var parameters = new HwndSourceParameters("VPetLink.Companions", width, height)
            {
                ParentWindow = source.Handle,
                PositionX = x, PositionY = y,
                WindowStyle = WsPopup,
                ExtendedWindowStyle = WsExNoActivate | WsExToolWindow | WsExTransparent,
                UsesPerPixelOpacity = true
            };
            _surface = new HwndSource(parameters) { RootVisual = _front };
            _screenRect = Rect.Empty;
        }
        var rect = new Rect(x, y, width, height);
        if (_screenRect != rect)
        {
            uint flags = SwpNoActivate | SwpNoZOrder;
            if (_screenRect.IsEmpty) flags |= SwpShowWindow;
            else if (_screenRect.Size == rect.Size) flags |= SwpNoSize;
            if (!SetWindowPos(_surface.Handle, 0, x, y, width, height, flags))
                return null;
            _screenRect = rect;
        }

        // 跨屏时主宠和浮窗可能采用不同 DPI。先统一到屏幕像素，再转为浮窗 DIP。
        dpi = VisualTreeHelper.GetDpi(_front);
        Rect Local(Rect area) => new((area.X - x) / dpi.DpiScaleX, (area.Y - y) / dpi.DpiScaleY,
            area.Width / dpi.DpiScaleX, area.Height / dpi.DpiScaleY);
        FrameworkElement? timer = _main.WorkTimer;
        if (_main.WorkTimer.DisplayType == 3)
            timer = _main.WorkTimer.FindName("btnSwitch") as FrameworkElement;
        var panel = timer is { IsVisible: true, ActualWidth: > 0, ActualHeight: > 0 }
            ? Local(ScreenBounds(timer, timer.ActualWidth, timer.ActualHeight)) : Rect.Empty;
        // 布局跟随分身的锚点，裁剪则始终保护桌宠当前的计时牌。
        Rect menu = Rect.Empty, chat = Rect.Empty;
        if (_main.ToolBar.IsVisible)
        {
            Rect Region(FrameworkElement? control) => control is { IsVisible: true, ActualWidth: > 0, ActualHeight: > 0 }
                ? Local(ScreenBounds(control, control.ActualWidth, control.ActualHeight)) : Rect.Empty;
            menu = Rect.Union(Region(_menu), Region(_details));
            chat = Region(_chat);
        }
        var cover = Rect.Empty;
        if (!panel.IsEmpty && _pack.IsFollowing)
        {
            if (panel.IntersectsWith(Local(rect))) cover = panel;
            panel.Offset(offset.X / dpi.DpiScaleX, offset.Y / dpi.DpiScaleY);
        }
        Geometry? clip = null;
        if (!cover.IsEmpty || !menu.IsEmpty || !chat.IsEmpty)
        {
            _clipBounds.Rect = Local(rect);
            _panelClip.Rect = cover;
            _menuClip.Rect = menu;
            _chatClip.Rect = chat;
            clip = _visibleArea;
        }
        if (_front.Clip != clip) _front.Clip = clip;
        var localPet = Local(pet);
        if (previewWork != null)
        {
            double unit = localPet.Width / 500;
            panel = new Rect(localPet.Left + previewWork.Left * unit, localPet.Top + previewWork.Top * unit,
                previewWork.Width * unit, 168 * unit);
        }
        bool interactive = _preview == null && !_pack.IsFollowing &&
            ((ShowTaskOnHover || OpenAppOnClick) && _members.Any(m => m.Agent != null) ||
             ShowTaskOnHover && _members.Any(AmbientVisits.IsVisitor));
        if (interactive)
            _interaction ??= new(member => OpenRequested?.Invoke(member));
        else
            _interaction?.Suspend();
        return new(_front, _backGrid == null ? _front : _back, Local(rect), localPet, panel)
            { Limit = _limit, Preview = _preview?.Kind, Dpi = dpi, Cue = _preview?.Cue ?? ReadCue(),
              Interaction = interactive ? _interaction : null,
              MenuArea = _pack.IsFollowing ? Rect.Empty : menu, ChatArea = chat };
    }

    private CompanionCue ReadCue()
    {
        var graph = _main.DisplayType;
        if (graph != null && string.Equals(graph.Name, "music", StringComparison.OrdinalIgnoreCase))
            return graph.Animat switch
            {
                GraphInfo.AnimatType.Single => CompanionCue.MusicPeak,
                GraphInfo.AnimatType.C_End => CompanionCue.None,
                _ => CompanionCue.Music
            };
        if (_main.State == Main.WorkingState.Sleep || graph?.Type == GraphInfo.GraphType.Sleep)
            return CompanionCue.Sleep;
        return graph?.Type is GraphInfo.GraphType.Touch_Head or GraphInfo.GraphType.Touch_Body
            ? CompanionCue.Pat : CompanionCue.None;
    }

    private static Rect ScreenBounds(FrameworkElement element, double width, double height) =>
        new(element.PointToScreen(default), element.PointToScreen(new Point(width, height)));

    private void Tick(object? sender, EventArgs args)
    {
        if (_positionDirty || _pack?.IsFollowing == true) Arrange(true);
        else Render();
    }

    private void OnRendering(object? sender, EventArgs args)
    {
        if (!_rendering || args is not RenderingEventArgs frame || frame.RenderingTime == _lastRender) return;
        _lastRender = frame.RenderingTime;
        Render();
    }

    private void ScheduleMotion()
    {
        if (_pack == null) return;
        // 移动透明浮窗会引发新的合成。追赶时与输入同优先级调度，避免合成回调挤占拖拽。
        bool following = _positionDirty || _pack.IsFollowing;
        SetRendering(!following && _pack.IsMoving);
        var interval = following ? FollowInterval : _pack.Interval;
        if (_motion.Interval != interval) _motion.Interval = interval;
        _motion.IsEnabled = !_rendering;
    }

    private void SetRendering(bool enabled)
    {
        if (_rendering == enabled) return;
        _rendering = enabled;
        _lastRender = null;
        if (enabled) CompositionTarget.Rendering += OnRendering;
        else CompositionTarget.Rendering -= OnRendering;
    }

    private void Render()
    {
        if (_stage == null || _pack == null) return;
        try
        {
            _stage.Interaction?.BeginFrame();
            _pack.Update(_stage, _exiting ? Array.Empty<CompanionMember>() : _members, _clock.Elapsed);
            _stage.Interaction?.EndFrame(_stage, _surface!, _screenRect, ShowTaskOnHover, OpenAppOnClick);
            if (_exiting && !_pack.IsExiting)
            {
                Reset();
                return;
            }
            ScheduleMotion();
        }
        catch (Exception) { Fail(); }
    }

    private void Fail()
    {
        HasError = true;
        ReleasePack();
    }

    private void Suspend()
    {
        _positionDirty = false;
        SetRendering(false);
        _motion.Stop();
        _clock.Stop();
        _stage = null;
        _slot.Visibility = Visibility.Collapsed;
        _interaction?.Suspend();
        if (_surface is { IsDisposed: false }) _surface.RootVisual = null;
        _surface?.Dispose();
        _surface = null;
    }

    private void ReleasePack()
    {
        _exiting = false;
        _stageCapacity = 0;
        Suspend();
        _clock.Reset();
        if (_slot.Parent != null) _backGrid?.Children.Remove(_slot);
        try { _pack?.Dispose(); }
        catch (Exception) { HasError = true; }
        _pack = null;
        _front.Children.Clear();
        _back.Children.Clear();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _main.ToolBar.IsVisibleChanged -= VisibilityChanged;
        if (_menu != null) _menu.SizeChanged -= Follow;
        if (_details != null) _details.IsVisibleChanged -= VisibilityChanged;
        if (_chat != null)
        {
            _chat.IsVisibleChanged -= VisibilityChanged;
            _chat.SizeChanged -= Follow;
        }
        _main.WorkTimer.IsVisibleChanged -= VisibilityChanged;
        _main.IsVisibleChanged -= VisibilityChanged;
        _owner.LocationChanged -= LocationChanged;
        _owner.SizeChanged -= Follow;
        _owner.StateChanged -= Follow;
        _owner.DpiChanged -= Follow;
        _owner.IsVisibleChanged -= VisibilityChanged;
        _owner.Closed -= OwnerClosed;
        _motion.Tick -= Tick;
        ReleasePack();
        _members = [];
    }

    private const int WsPopup = unchecked((int)0x80000000);
    private const int WsExNoActivate = 0x08000000, WsExToolWindow = 0x80, WsExTransparent = 0x20;
    private const uint SwpNoSize = 0x1, SwpNoActivate = 0x10, SwpNoZOrder = 0x4, SwpShowWindow = 0x40;

    [StructLayout(LayoutKind.Sequential)]
    private struct Bounds { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public Bounds Monitor, Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint window, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);
}
