using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using ToolBar = VPet_Simulator.Core.ToolBar;

namespace VPet.Plugin.VPetLink;

internal sealed class PetTalkPlacement : IDisposable
{
    private readonly PetTalk _anchor;
    private readonly Popup _popup;
    private readonly FrameworkElement _panel;
    private readonly TextBox _draft;
    private readonly ScrollViewer _log;
    private readonly double _maxLogHeight;
    private readonly ScaleTransform _zoom = new();
    private Window? _window;
    private ToolBar? _bar;
    private bool _expanded;

    internal PetTalkPlacement(PetTalk anchor, Popup popup, TextBox draft, ScrollViewer log)
    {
        _anchor = anchor;
        _popup = popup;
        _panel = (FrameworkElement)popup.Child;
        _panel.LayoutTransform = _zoom;
        _draft = draft;
        _log = log;
        _maxLogHeight = log.MaxHeight;
        _popup.PlacementTarget = anchor;
        _popup.Placement = PlacementMode.Custom;
        _popup.CustomPopupPlacementCallback = Place;
        _anchor.IsVisibleChanged += VisibilityChanged;
        _anchor.Loaded += Loaded;
        _anchor.Unloaded += Unloaded;
    }

    internal void Open()
    {
        _expanded = true;
        Attach();
        if (_popup.IsOpen) _draft.Focus();
    }

    internal void Close()
    {
        _expanded = false;
        Detach();
    }

    private void Loaded(object sender, RoutedEventArgs args) => Attach();
    private void Unloaded(object sender, RoutedEventArgs args) => Detach();
    private void VisibilityChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (_anchor.IsVisible) Attach();
        else Detach();
    }

    private void Attach()
    {
        if (!_expanded || !_anchor.IsLoaded || !_anchor.IsVisible || _window != null ||
            Window.GetWindow(_anchor) is not { } window) return;
        _window = window;
        _window.LocationChanged += Reposition;
        _window.SizeChanged += Reposition;
        _window.DpiChanged += Reposition;
        _window.StateChanged += Reposition;
        _panel.SizeChanged += Fit;
        _anchor.SizeChanged += Reposition;
        _bar = (_anchor.Parent as Grid)?.Parent as ToolBar;
        if (_bar != null)
        {
            // 弹窗与菜单使用独立的 HWND，跨过标题栏时宿主会启动自动收起计时。
            _bar.MouseLeave += Hold;
            _bar.CloseTimer.Stop();
            Application.Current.Activated += Hold;
            Application.Current.Deactivated += Release;
        }
        Reposition(null, EventArgs.Empty);
    }

    private void Hold(object? sender, EventArgs args) => _bar?.CloseTimer.Stop();
    private void Release(object? sender, EventArgs args)
    {
        if (_bar is { IsVisible: true, IsMouseOver: false }) _bar.CloseTimer.Start();
    }

    private void Detach()
    {
        if (_window == null) return;
        _window.LocationChanged -= Reposition;
        _window.SizeChanged -= Reposition;
        _window.DpiChanged -= Reposition;
        _window.StateChanged -= Reposition;
        _panel.SizeChanged -= Fit;
        _anchor.SizeChanged -= Reposition;
        if (_bar != null)
        {
            _bar.MouseLeave -= Hold;
            Application.Current.Activated -= Hold;
            Application.Current.Deactivated -= Release;
            Release(null, EventArgs.Empty);
            _bar = null;
        }
        _popup.IsOpen = false;
        _zoom.ScaleX = _zoom.ScaleY = 1;
        _log.MaxHeight = _maxLogHeight;
        _window = null;
    }

    private void Reposition(object? sender, EventArgs args)
    {
        if (_window == null || !_anchor.IsVisible || _window.WindowState == WindowState.Minimized)
        {
            _popup.IsOpen = false;
            return;
        }
        if (!_popup.IsOpen)
        {
            _popup.IsOpen = true;
            return;
        }
        Fit(sender, args);
        // WPF 不会随宿主移动重新定位。空矩形与目标边界等价，切换两者可触发重新求解。
        _popup.PlacementRectangle = _popup.PlacementRectangle.IsEmpty ? new Rect(_anchor.RenderSize) : Rect.Empty;
    }

    private Rect WorkArea()
    {
        if (PresentationSource.FromVisual(_anchor) is not HwndSource source) return Rect.Empty;
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfoW(MonitorFromWindow(source.Handle, 2), ref info)) return Rect.Empty;
        var bounds = info.Work;
        return new Rect(bounds.Left, bounds.Top, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top);
    }

    private void Fit(object? sender, EventArgs args)
    {
        if (_anchor.ActualWidth <= 0 || _panel.ActualWidth <= 0 ||
            PresentationSource.FromVisual(_anchor) == null || PresentationSource.FromVisual(_panel) == null) return;
        var origin = _anchor.PointToScreen(default);
        double width = _anchor.PointToScreen(new Point(_anchor.ActualWidth, 0)).X - origin.X;
        double rendered = _panel.PointToScreen(new Point(_panel.ActualWidth, 0)).X - _panel.PointToScreen(default).X;
        if (width <= 0 || rendered <= 0) return;
        // Popup 打开时继承 Viewbox 缩放，保持打开期间还要跟上游戏的缩放变化。
        if (Math.Abs(width - rendered) > 1)
            _zoom.ScaleX = _zoom.ScaleY = _zoom.ScaleX * width / rendered;

        var work = WorkArea();
        if (work.IsEmpty) return;
        double available = (origin.Y - work.Top - 1) * _anchor.ActualWidth / width;
        double room = Math.Floor(available - (_panel.ActualHeight - _log.ActualHeight));
        _log.MaxHeight = room >= 76 ? Math.Min(_maxLogHeight, room) : _maxLogHeight;
    }

    private CustomPopupPlacement[] Place(Size size, Size target, Point offset)
    {
        if (PresentationSource.FromVisual(_anchor) == null) return [];
        var origin = _anchor.PointToScreen(default);
        return [new(Offset(origin, size, target, WorkArea()), PopupPrimaryAxis.None)];
    }

    private static Point Offset(Point origin, Size size, Size target, Rect work)
    {
        double x = origin.X + (target.Width - size.Width) / 2, y = origin.Y - size.Height;
        if (!work.IsEmpty)
        {
            if (y < work.Top)
            {
                double left = origin.X - work.Left, right = work.Right - origin.X - target.Width;
                if (Math.Max(left, right) >= size.Width)
                {
                    x = right >= left ? origin.X + target.Width : origin.X - size.Width;
                    y = origin.Y + target.Height - size.Height;
                }
                else if (origin.Y + target.Width + size.Height <= work.Bottom)
                    y = origin.Y + target.Width;
                else
                    x = right >= left ? work.Right - size.Width : work.Left;
            }
            x = Math.Clamp(x, work.Left, Math.Max(work.Left, work.Right - size.Width));
            y = Math.Clamp(y, work.Top, Math.Max(work.Top, work.Bottom - size.Height));
        }
        return new Point(x - origin.X, y - origin.Y);
    }

    public void Dispose()
    {
        _anchor.IsVisibleChanged -= VisibilityChanged;
        _anchor.Loaded -= Loaded;
        _anchor.Unloaded -= Unloaded;
        Close();
    }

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
}
