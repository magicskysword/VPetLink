using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace VPet.Plugin.VPetLink;

internal sealed class CompanionInteraction(Action<CompanionMember> open) : FrameworkElement
{
    private readonly record struct Target(CompanionMember Member, Rect Area, int Depth);
    private readonly List<Target> _targets = [];
    private readonly List<Rect> _drawnAreas = [];
    private readonly Brush _hitBrush = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
    private readonly CompanionTaskLabel _label = new();
    private HwndSource? _input;
    private Rect _screen = Rect.Empty;
    private string? _pressed;
    private Point _down;

    internal void BeginFrame() => _targets.Clear();

    internal bool Occupied(Rect area)
    {
        foreach (var target in _targets)
            if (area.IntersectsWith(target.Area)) return true;
        return false;
    }

    internal void Add(CompanionStage stage, CompanionMember member, Rect area, int depth, bool behind = false)
    {
        if (member.Agent == null && !AmbientVisits.IsVisitor(member) ||
            stage.MenuArea.IntersectsWith(area) || stage.WorkPanel.IntersectsWith(area) ||
            stage.ChatArea.IntersectsWith(area)) return;
        if (behind)
        {
            // 环绕到背面时，给主宠及其拖拽区域留出空间。
            var pet = stage.Pet;
            pet.Inflate(-pet.Width * .22, 0);
            if (pet.IntersectsWith(area) || !stage.Pet.Contains(area)) return;
            depth = int.MinValue + depth;
        }
        _targets.Add(new(member, area, depth));
    }

    internal void EndFrame(CompanionStage stage, HwndSource surface, Rect screen, bool hover, bool click)
    {
        if (_targets.Count == 0)
        {
            Suspend();
            return;
        }
        if (click && _targets.Exists(target => target.Member.Agent != null))
            UpdateInput(surface, screen);
        else
            CloseInput();

        // 悬停沿用动画时钟。纯展示时浮窗保持鼠标穿透。
        if (hover && GetCursorPos(out var cursor) && screen.Contains(cursor.X, cursor.Y) &&
            Find(stage.Front.PointFromScreen(new Point(cursor.X, cursor.Y))) is { } target)
            _label.Show(stage, target.Member, target.Area);
        else
            _label.Hide();
    }

    private Target? Find(Point point)
    {
        Target? hit = null;
        foreach (var target in _targets)
            if (target.Area.Contains(point) && (hit == null || target.Depth >= hit.Value.Depth))
                hit = target;
        return hit;
    }

    // 透明分层窗口只在着色像素上接收输入。将点击区域与文字、乐符及透明画布分开。
    private void UpdateInput(HwndSource surface, Rect screen)
    {
        if (_input == null || _input.IsDisposed)
        {
            Cursor = Cursors.Hand;
            _input = new HwndSource(new HwndSourceParameters("VPetLink.Tasks", (int)screen.Width, (int)screen.Height)
            {
                ParentWindow = surface.Handle,
                WindowStyle = WsPopup,
                ExtendedWindowStyle = WsExNoActivate | WsExToolWindow,
                UsesPerPixelOpacity = true,
                PositionX = (int)screen.Left, PositionY = (int)screen.Top
            }) { RootVisual = this };
            _screen = Rect.Empty;
        }
        if (_screen != screen)
        {
            if (!SetWindowPos(_input.Handle, 0, (int)screen.Left, (int)screen.Top, (int)screen.Width,
                (int)screen.Height, SwpNoActivate | SwpNoZOrder | SwpShowWindow))
            {
                CloseInput();
                return;
            }
            _screen = screen;
        }
        int i = 0;
        foreach (var target in _targets)
        {
            if (target.Member.Agent == null) continue;
            if (i == _drawnAreas.Count || _drawnAreas[i] != target.Area)
            {
                InvalidateVisual();
                return;
            }
            i++;
        }
        if (i != _drawnAreas.Count) InvalidateVisual();
    }

    protected override void OnRender(DrawingContext context)
    {
        _drawnAreas.Clear();
        foreach (var target in _targets)
        {
            if (target.Member.Agent == null) continue;
            _drawnAreas.Add(target.Area);
            context.DrawRoundedRectangle(_hitBrush, null, target.Area, 10, 10);
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        var point = e.GetPosition(this);
        if (Find(point) is not { Member.Agent: not null } target || !CaptureMouse()) return;
        _pressed = target.Member.Id;
        _down = point;
        e.Handled = true;
    }

    private bool IsClick(Point point) =>
        Math.Abs(point.X - _down.X) < SystemParameters.MinimumHorizontalDragDistance &&
        Math.Abs(point.Y - _down.Y) < SystemParameters.MinimumVerticalDragDistance;

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_pressed != null && !IsClick(e.GetPosition(this))) ReleaseMouseCapture();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        var point = e.GetPosition(this);
        var id = _pressed;
        ReleaseMouseCapture();
        e.Handled = true;
        if (IsClick(point) && Find(point) is { Member.Agent: not null } target && target.Member.Id == id)
            open(target.Member);
    }

    protected override void OnLostMouseCapture(MouseEventArgs e) => _pressed = null;

    internal void Suspend()
    {
        _targets.Clear();
        _label.Hide();
        CloseInput();
    }

    private void CloseInput()
    {
        if (_input == null) return;
        if (IsMouseCaptured) ReleaseMouseCapture();
        if (!_input.IsDisposed) _input.RootVisual = null;
        _input.Dispose();
        _input = null;
        _drawnAreas.Clear();
    }

    private const int WsPopup = unchecked((int)0x80000000), WsExNoActivate = 0x08000000, WsExToolWindow = 0x80;
    private const uint SwpNoActivate = 0x10, SwpNoZOrder = 0x4, SwpShowWindow = 0x40;

    [StructLayout(LayoutKind.Sequential)]
    private struct ScreenPoint { public int X, Y; }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out ScreenPoint point);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);
}
