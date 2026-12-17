using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace VPet.Plugin.VPetLink;

internal sealed class StatusMarkerPack : ICompanionPack
{
    private CompanionMember[] _members = [];

    public TimeSpan Interval => TimeSpan.FromMilliseconds(125);
    public bool IsMoving => _members.Length > 0;

    public void Update(CompanionStage stage, IReadOnlyList<CompanionMember> members, TimeSpan elapsed)
    {
        if (!_members.SequenceEqual(members))
        {
            _members = members.ToArray();
            stage.Front.Children.Clear();
            foreach (var member in members)
                stage.Front.Children.Add(Marker(member));
        }

        var pet = stage.Pet;
        var bounds = stage.Bounds;
        double width = Math.Min(bounds.Width, Math.Max(pet.Width + 72, 176));
        double height = Math.Min(bounds.Height, Math.Max(pet.Height + 50, 160));
        double x = Math.Clamp(pet.Left + (pet.Width - width) / 2, 0, bounds.Width - width);
        double y = Math.Clamp(pet.Top + (pet.Height - height) / 2, 0, bounds.Height - height);
        double phase = Math.Tau * elapsed.TotalMinutes;
        for (int i = 0; i < members.Count; i++)
        {
            var marker = (FrameworkElement)stage.Front.Children[i];
            double angle = phase + Math.Tau * i / members.Count;
            Canvas.SetLeft(marker, x + (width - marker.Width) / 2 * (1 + Math.Cos(angle)));
            Canvas.SetTop(marker, y + (height - marker.Height) / 2 * (1 + Math.Sin(angle)));
            stage.Interaction?.Add(stage, members[i],
                new Rect(Canvas.GetLeft(marker), Canvas.GetTop(marker), marker.Width, marker.Height), i);
        }
    }

    private static Border Marker(CompanionMember member)
    {
        var (glyph, color) = member.State switch
        {
            PetState.Running => ("▶", Color.FromRgb(51, 110, 202)),
            PetState.Waiting => ("Ⅱ", Color.FromRgb(178, 109, 24)),
            PetState.Failed => ("!", Color.FromRgb(205, 54, 87)),
            PetState.Completed => ("✓", Color.FromRgb(25, 139, 112)),
            _ => ("•", Color.FromRgb(112, 119, 141))
        };
        var badge = new Border
        {
            Width = 17, Height = 17, CornerRadius = new CornerRadius(9),
            Background = new SolidColorBrush(color),
            Child = new TextBlock
            {
                FontFamily = new FontFamily("Segoe UI Symbol"), FontSize = 11,
                Foreground = Brushes.White, Text = glyph,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            }
        };
        var label = new TextBlock
        {
            Text = member.Number.ToString(), Foreground = Brushes.White,
            FontFamily = new FontFamily("Segoe UI"), FontWeight = FontWeights.SemiBold, FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 1, 0)
        };
        var content = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        content.Children.Add(badge);
        content.Children.Add(label);
        return new Border
        {
            Width = 40, Height = 25, CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(Color.FromRgb(43, 48, 66)),
            BorderBrush = Brushes.White, BorderThickness = new Thickness(1),
            Child = content
        };
    }

    public void Dispose() => _members = [];
}
