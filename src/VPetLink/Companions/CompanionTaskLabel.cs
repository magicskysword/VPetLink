using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace VPet.Plugin.VPetLink;

internal sealed class CompanionTaskLabel : Border
{
    private readonly TranslateTransform _position = new();
    private readonly Image _agent = new() { Width = 16, Height = 16, Margin = new Thickness(0, 0, 6, 0) };
    private readonly Image _branch = new()
    {
        Source = CompanionRoles.Branch, Width = 14, Height = 14, Margin = new Thickness(0, 0, 5, 0)
    };
    private readonly Ellipse _state = new() { Width = 7, Height = 7, Margin = new Thickness(7, 0, 0, 0) };
    private readonly TextBlock _title = new()
    {
        Foreground = Brushes.White, FontSize = 12, FontWeight = FontWeights.Medium,
        VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
        FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI")
    };
    private CompanionMember? _shown;
    private string? _language;

    internal CompanionTaskLabel()
    {
        IsHitTestVisible = false;
        Background = new SolidColorBrush(Color.FromArgb(245, 31, 39, 58));
        BorderBrush = new SolidColorBrush(Color.FromArgb(195, 223, 232, 247));
        BorderThickness = new Thickness(1);
        Padding = new Thickness(8, 4, 9, 4);
        CornerRadius = new CornerRadius(9);
        RenderTransform = _position;
        Panel.SetZIndex(this, int.MaxValue);
        DockPanel.SetDock(_state, Dock.Right);
        Child = new DockPanel { Children = { _agent, _branch, _state, _title } };
    }

    private static string Caption(CompanionMember member)
    {
        if (member.Agent is not { } agent) return Loc.Text("游荡中……");
        if (!string.IsNullOrWhiteSpace(member.Title))
            return member.Title.Trim().ReplaceLineEndings(" ").Replace('\t', ' ');
        // 子代理可能与主会话共享跳转目标，显示各自的成员编号。
        var id = member.Id.AsSpan(member.Id.LastIndexOf('/') + 1);
        var suffix = Guid.TryParse(id, out var guid) ? guid.ToString("N")[^8..] : member.Number.ToString();
        return $"{agent.ShortName()} · {suffix}";
    }

    internal void Show(CompanionStage stage, CompanionMember member, Rect body)
    {
        if (member.Agent == null && !AmbientVisits.IsVisitor(member)) return;
        double maxWidth = Math.Min(246, stage.Bounds.Width);
        if (_shown != member || MaxWidth != maxWidth || _language != Loc.Language)
        {
            _language = Loc.Language;
            _shown = member;
            MaxWidth = maxWidth;
            _agent.Visibility = _state.Visibility = member.Agent == null ? Visibility.Collapsed : Visibility.Visible;
            _branch.Visibility = member.Agent != null && member.IsSubAgent ? Visibility.Visible : Visibility.Collapsed;
            _agent.Source = member.Agent is { } agent ? AgentIcons.Get(agent) : null;
            _state.Fill = member.State switch
            {
                PetState.Running => Brushes.DeepSkyBlue,
                PetState.Waiting => Brushes.Orange,
                PetState.Failed => Brushes.LightCoral,
                PetState.Completed => Brushes.MediumSpringGreen,
                _ => Brushes.LightSteelBlue
            };
            _title.Text = Caption(member);
            Measure(stage.Bounds.Size);
        }
        double width = DesiredSize.Width, height = DesiredSize.Height;
        double x = Math.Clamp(body.Left + (body.Width - width) / 2, 0, Math.Max(0, stage.Bounds.Width - width));
        double gap = member.State is PetState.Waiting or PetState.Completed or PetState.Failed ? 22 : 9;
        var area = new Rect(x, body.Top - height - gap, width, height);
        // 密排时向上避让前一排的脸，仍尽量对齐当前分身。
        var anchor = area;
        for (int i = 0; i < 3 && (!Fits() || stage.Interaction?.Occupied(area) == true); i++)
            area.Y -= height + 4;
        if (!Fits() || stage.Interaction?.Occupied(area) == true)
            area = anchor;
        if (!Fits()) area.Y = body.Bottom + 6;
        if (!Fits())
        {
            area.X = stage.Pet.Left + stage.Pet.Width / 2 < body.Left ? stage.Bounds.Right - width : 0;
            area.Y = Math.Max(0, anchor.Top);
        }
        if (!Fits())
        {
            Hide();
            return;
        }
        if (Parent == null) stage.Front.Children.Add(this);
        _position.X = Math.Round(area.X);
        _position.Y = Math.Round(area.Y);

        bool Fits() => stage.Bounds.Contains(area) && !stage.MenuArea.IntersectsWith(area) && !stage.ChatArea.IntersectsWith(area) &&
            !stage.WorkPanel.IntersectsWith(area) && !area.IntersectsWith(body);
    }

    internal void Hide()
    {
        if (Parent is Canvas layer) layer.Children.Remove(this);
        _shown = null;
    }
}
