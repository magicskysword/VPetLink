using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using VPet_Simulator.Core;

namespace VPet.Plugin.VPetLink;

internal static class StateText
{
    internal static string Label(this PetState state) => state switch
    {
        PetState.Running => Loc.Text("运行中"),
        PetState.Waiting => Loc.Text("等你处理"),
        PetState.Failed => Loc.Text("任务失败"),
        PetState.Completed => Loc.Text("任务完成"),
        _ => Loc.Text("空闲")
    };
}

internal sealed class StatusBadge : IDisposable
{
    private readonly Main _main;
    private readonly TextBlock _text = new() { FontSize = 21, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White };
    private readonly Border _badge;

    internal StatusBadge(Main main)
    {
        _main = main;
        _badge = new Border
        {
            IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 6, 0, 0),
            CornerRadius = new CornerRadius(6), Padding = new Thickness(14, 4, 14, 5),
            Child = _text, Visibility = Visibility.Collapsed
        };
        Panel.SetZIndex(_badge, -1);
        main.UIGrid.Children.Add(_badge);
        main.ToolBar.IsVisibleChanged += OnMenuVisibilityChanged;
        _badge.Opacity = main.ToolBar.IsVisible ? 0 : 1;
    }

    private void OnMenuVisibilityChanged(object sender, DependencyPropertyChangedEventArgs args) =>
        _badge.Opacity = _main.ToolBar.IsVisible ? 0 : 1;

    internal void Render(PetState state, bool preview, string name, bool approval)
    {
        Color? color = state switch
        {
            PetState.Waiting => Color.FromRgb(163, 93, 18),
            PetState.Running when approval => Color.FromRgb(70, 94, 139),
            PetState.Completed => Color.FromRgb(20, 122, 102),
            PetState.Failed => Color.FromRgb(185, 52, 80),
            _ => null
        };
        if (color == null)
        {
            _badge.Visibility = Visibility.Collapsed;
            return;
        }
        _badge.Visibility = Visibility.Visible;
        string label = state == PetState.Running && approval ? Loc.Text("Codex · 收到审批请求") :
            (preview ? Loc.Text("预览") : name) + " · " + state.Label();
        if (_text.Text == label) return;
        _text.Text = label;
        _badge.Background = new SolidColorBrush(color.Value);
    }

    public void Dispose()
    {
        _main.ToolBar.IsVisibleChanged -= OnMenuVisibilityChanged;
        _main.UIGrid.Children.Remove(_badge);
    }
}
