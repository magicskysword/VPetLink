using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace VPet.Plugin.VPetLink;

internal sealed class MusicNotes
{
    private static readonly Geometry[] Shapes =
    [
        Shape("M12,2 H16 V16 C16,22 5,25 5,18 C5,14 9,12 12,13 Z"),
        Shape("M10,2 H13 C15,7 23,6 19,14 Q18,10 14,10 V17 C14,23 3,25 3,18 Q3,13 10,14 Z"),
        Shape("M6,5 L21,2 V15 C21,21 12,22 12,16 Q12,12 18,12 V8 L9,10 V18 C9,24 0,24 0,19 Q0,15 6,15 Z"),
        Shape("M6,4 L22,1 V15 C22,21 13,22 13,16 Q13,12 19,12 V10 L9,12 V18 C9,24 0,24 0,19 Q0,15 6,15 Z M9,7 V9 L19,7 V5 Z")
    ];
    private static readonly Brush[] Colors =
        [Brushes.DeepPink, Brushes.DodgerBlue, Brushes.DarkOrange, Brushes.MediumSeaGreen,
         Brushes.MediumPurple, Brushes.DeepSkyBlue, Brushes.Crimson, Brushes.DarkTurquoise];

    private static Geometry Shape(string path)
    {
        var shape = Geometry.Parse(path);
        shape.Freeze();
        return shape;
    }

    private sealed class Symbol
    {
        public readonly MatrixTransform Transform = new();
        public readonly Path Icon;
        public double Scale, Tilt, Side;

        public Symbol()
        {
            Icon = new Path
            {
                Stroke = Brushes.White, StrokeThickness = 1.5, StrokeLineJoin = PenLineJoin.Round,
                IsHitTestVisible = false, RenderTransform = Transform
            };
            // 密排时让所有分身挡在音符前面。
            Panel.SetZIndex(Icon, -1);
        }
    }

    private readonly Symbol[] _symbols = [new(), new(), new()];
    private int _group = -1, _count;
    private bool _peak;

    public void Show(Canvas layer, Rect bounds, double x, double y, double phase, bool peak)
    {
        double cycle = phase / (peak ? 6 : 8);
        int group = (int)cycle;
        if (_group != group || _peak != peak)
        {
            _group = group;
            _peak = peak;
            _count = Random.Shared.Next(1, 4);
            int shape = Random.Shared.Next(Shapes.Length);
            int color = Random.Shared.Next(Colors.Length);
            int side = Random.Shared.Next(2) == 0 ? -1 : 1;
            for (int i = 0; i < _symbols.Length; i++)
            {
                var note = _symbols[i];
                note.Icon.Visibility = i < _count ? Visibility.Visible : Visibility.Hidden;
                if (i >= _count) continue;
                note.Icon.Data = Shapes[(shape + i) % Shapes.Length];
                note.Icon.Fill = Colors[(color + i * 3) % Colors.Length];
                note.Scale = Random.Shared.Next(14, 23) / 24.0;
                note.Side = i switch { 0 => side, 1 => -side, _ => 0 };
                note.Tilt = Random.Shared.Next(-14, 15);
            }
        }

        double progress = cycle - group;
        for (int i = 0; i < _count; i++)
        {
            var note = _symbols[i];
            if (note.Icon.Parent != layer)
            {
                (note.Icon.Parent as Canvas)?.Children.Remove(note.Icon);
                layer.Children.Add(note.Icon);
            }
            double t = Math.Clamp((progress - .055 * i) / .89, 0, 1);
            double scale = note.Scale * (.75 + .25 * Math.Min(1, t * 6));
            double sway = Math.Sin(t * Math.PI + i);
            double cx = x + note.Side * (22 + 10 * t) + 3 * sway;
            double cy = y - (i == 2 ? 74 : 56) - (peak ? 27 : 21) * t;
            var transform = Matrix.Identity;
            transform.Translate(-12, -12);
            transform.Scale(scale, scale);
            transform.Rotate(note.Tilt + 15 * sway);
            transform.Translate(Math.Clamp(cx, bounds.Left + 13, bounds.Right - 13),
                Math.Clamp(cy, bounds.Top + 13, bounds.Bottom - 13));
            note.Transform.Matrix = transform;
            note.Icon.Opacity = Math.Min(1, Math.Min(t * 8, (1 - t) * 4));
        }
    }

    public void Clear()
    {
        if (_group < 0) return;
        _group = -1;
        foreach (var note in _symbols) (note.Icon.Parent as Canvas)?.Children.Remove(note.Icon);
    }
}
