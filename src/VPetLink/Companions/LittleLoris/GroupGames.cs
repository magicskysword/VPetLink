using System;
using System.Windows;
using System.Windows.Media;

namespace VPet.Plugin.VPetLink;

internal sealed partial class LittleLorisPack
{
    private sealed partial class GroupPlay
    {
        private static readonly Brush Ink = ColorBrush(0x492F49), Pink = ColorBrush(0xFF6989),
            Gold = ColorBrush(0xFFD361), Aqua = ColorBrush(0x4FDCCA), Blue = ColorBrush(0x5FA6FF),
            Purple = ColorBrush(0xBD98FF), Cream = ColorBrush(0xFFF5DC);
        private static readonly Brush[] Paints = [Pink, Aqua, Gold, Purple, Blue];
        private static readonly Pen Edge = Stroke(Ink, 1.5), Glint = Stroke(Brushes.White, 1.6),
            Cord = Stroke(Ink, 4.25), Braid = Stroke(Pink, 2.3), String = Stroke(Gold, 2.3);

        private static Brush ColorBrush(int rgb)
        {
            var brush = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
            brush.Freeze();
            return brush;
        }

        private static Pen Stroke(Brush color, double width)
        {
            var pen = new Pen(color, width) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            pen.Freeze();
            return pen;
        }

        private static Geometry Shape(string path)
        {
            var shape = Geometry.Parse(path);
            shape.Freeze();
            return shape;
        }

        private static readonly Geometry Shine = Shape("M0,-5 Q1,-1 4,0 Q1,1 0,5 Q-1,1 -4,0 Q-1,-1 0,-5 Z");

        private static void Spark(DrawingContext dc, Point p, double scale, Brush fill)
        {
            if (scale < .05) return;
            dc.PushTransform(new MatrixTransform(scale, 0, 0, scale, p.X, p.Y));
            dc.DrawGeometry(fill, Glint, Shine);
            dc.Pop();
        }

        private static void Burst(DrawingContext dc, Point center, double life, double size)
        {
            if (life < 0 || life >= 1) return;
            for (int i = 0; i < 5; i++)
            {
                double angle = Math.PI * (i / 4.0 + .02);
                double r = size * (.25 + .75 * life) * (i % 2 == 0 ? 1 : .8);
                Spark(dc, center - new Vector(Math.Cos(angle) * r, Math.Sin(angle) * r),
                    (1 - life * life) * .84, Paints[i]);
            }
        }

        // 手心与脚底在每张伸手帧中的高度略有差别。
        private static readonly double[] Soles = [4, 5.5, 5.5, 6.5, 6, 5];
        private static readonly double[] Hands = [22, 23.5, 22, 16.5, 15, 14];

        private Point Hold(int i, Point foot, bool right, int frame)
        {
            _poses[i] = new Pose(foot, Grip + 2 * frame + (right ? 0 : 1), Lift: -Soles[frame]);
            return new Point(foot.X + (right ? 23 : -23), foot.Y - Hands[frame]);
        }

        private static readonly int[] Turning = [1, 2, 3, 4, 5, 4, 3, 0];

        private void SkipRope(double t, DrawingContext back, DrawingContext front)
        {
            // 六圈逐渐加快。半圈时绳子过脚底，正好处在跳跃抛物线的最高点。
            double u = t / Duration;
            double turns = u * (5.4 + .6 * u);
            double phase = turns % 1;
            double angle = Math.Tau * phase;
            int frame = Turning[(int)(phase * 8)];
            double sway = Math.Sin(angle) * 2.4;
            var a = Hold(0, At(-74 + sway, Math.Cos(angle)), true, frame);
            var b = Hold(2, At(74 - sway, Math.Cos(angle)), false, frame);
            double air = Math.Clamp((phase - .215) / .57, 0, 1);
            double lift = 4 * air * (1 - air) * (20 + ((int)turns % 3) * 2);
            int pose = phase switch { < .23 => 0, < .49 => 1, < .71 => 2, _ => 3 };
            _poses[1] = new Pose(_origin, Jump + (int)turns % 3 * 4 + pose, Lift: lift);

            double apex = _origin.Y - 38 - 41 * Math.Cos(angle);
            double y = a.Y + (apex - a.Y) * 4 / 3;
            var arc = new StreamGeometry();
            using (var line = arc.Open())
            {
                line.BeginFigure(a, false, false);
                line.BezierTo(new Point(a.X + 16, y), new Point(b.X - 16, y), b, true, true);
            }
            arc.Freeze();
            var layer = phase < .5 ? front : back;
            layer.DrawGeometry(null, Cord, arc);
            layer.DrawGeometry(null, Braid, arc);
            front.DrawEllipse(Gold, Edge, a, 2.7, 2.7);
            front.DrawEllipse(Gold, Edge, b, 2.7, 2.7);
            Burst(front, At(0, -1), (phase - .74) * 4, 17);
        }

        private static readonly Geometry BallRed = Shape("M-11,0 A11,11 0 0 1 5.5,-9.526 Q-1,-8 0,0 Q-6,3 -11,0 Z");
        private static readonly int[] Rally = [0, 1, 2, 0, 2, 1, 0];

        private Point BallAt(double t)
        {
            int flight = Math.Clamp((int)(t / 8), 0, Rally.Length - 2);
            double u = Math.Clamp(t / 8 - flight, 0, 1);
            int from = Rally[flight], to = Rally[flight + 1];
            double height = from + to == 2 ? 52 : 39;
            return At((from + (to - from) * u - 1) * 74, -80 - height * 4 * u * (1 - u));
        }

        private void Volley(double t, DrawingContext dc)
        {
            int beat = (int)(t / 8);
            double u = t % 8;
            int striker = Rally[beat], receiver = Rally[beat + 1];
            for (int i = 0; i < 3; i++)
            {
                double dt = i == striker ? u : i == receiver ? 8 - u : 8;
                double hop = 7 * Math.Max(0, 1 - dt * dt / 5);
                int frame = dt < 1.6 ? Jump + 5 : dt < 2.6 ? Jump + 7 : Step + (int)(t * .72 + i * 5) % 16;
                _poses[i] = new Pose(Mark(i, false), frame, Lift: hop);
            }
            for (int i = 3; i >= 1; i--)
            {
                dc.PushOpacity(.7 - .15 * i);
                dc.DrawEllipse(Cream, null, BallAt(t - i * .47), 6 - i, 6 - i);
                dc.Pop();
            }
            var ball = BallAt(t);
            var rotation = Matrix.Identity;
            rotation.Rotate(43 * t);
            rotation.Translate(ball.X, ball.Y);
            dc.PushTransform(new MatrixTransform(rotation));
            dc.DrawEllipse(Cream, null, default, 11, 11);
            dc.DrawGeometry(Pink, null, BallRed);
            dc.PushTransform(new RotateTransform(120));
            dc.DrawGeometry(Aqua, null, BallRed);
            dc.PushTransform(new RotateTransform(120));
            dc.DrawGeometry(Gold, null, BallRed);
            dc.Pop();
            dc.Pop();
            dc.DrawEllipse(null, Edge, default, 11, 11);
            dc.DrawEllipse(Cream, Edge, default, 2.1, 2.1);
            dc.Pop();
            dc.DrawEllipse(Brushes.White, null, ball - new Vector(4, 5), 2, 1.45);
            Burst(dc, At((striker - 1) * 74, -68), u / 3.2, 22);
        }

        private static double TugX(int i) => (i < 2 ? -1 : 1) * (i is 0 or 3 ? 101 : 42);
        private static readonly Geometry Pennant = Shape("M-6,0 L6,0 8,16 1,12 -5,17 Z");

        private void Tug(double t, DrawingContext back, DrawingContext front)
        {
            double strain = Math.Sin(Math.Tau * t / 13);
            int winner = _players[0].Pace < .5 ? -1 : 1;
            double pull = strain * 9 * (1 - Ease((t - 32) / 6)) + winner * 16 * Ease((t - 32) / 6);
            double finish = Ease((t - 39) / 9);
            pull *= 1 - finish;
            var mid = At(pull, -18);
            if (t < 38)
            {
                back.DrawLine(Edge, At(0, -4), At(0, 4));
                back.DrawLine(Glint, At(0, -3), At(0, 3));
            }
            Point prev = default;
            for (int i = 0; i < 4; i++)
            {
                bool left = i < 2;
                double side = left ? -1 : 1;
                var foot = At(TugX(i) + pull, -Math.Abs(strain) * 1.5 - (i is 0 or 3 ? 2 : 0));
                if (t >= 38)
                {
                    double air = Math.Clamp((t - 39 - i % 2) / 6, 0, 1);
                    _poses[i] = side == winner ? new Pose(foot, Jump + 5 + (int)(air * 2), Lift: 14 * 4 * air * (1 - air))
                        : new Pose(foot, t < 43 ? 34 + (int)(t - 38) : 60 + (int)(t - 43));
                    if (side == winner) Burst(front, foot - new Vector(0, 71), air, 21);
                    continue;
                }
                int frame = side * strain > .4 ? 5 : side * strain < -.4 ? 2 : 3;
                var hand = Hold(i, foot, left, frame);
                if (i > 0)
                {
                    var layer = i == 2 ? front : back;
                    layer.DrawLine(Cord, prev, hand);
                    layer.DrawLine(String, prev, hand);
                    if (i == 2) mid.Y = (prev.Y + hand.Y) * .5;
                }
                prev = hand;
                if (i is 0 or 3)
                {
                    double puff = (t / 5 + i * .5) % 1;
                    back.PushOpacity(1 - puff);
                    back.DrawEllipse(Cream, Edge, foot + new Vector(side * (14 + puff * 10), -puff * 7), 2 + 2 * puff, 2 + puff);
                    back.Pop();
                    if (strain * side < -.4) Spark(front, foot + new Vector(-side * 20, -60), .85, Gold);
                }
            }
            if (t >= 38) return;
            front.PushTransform(new MatrixTransform(1, 0, -.23 * Math.Cos(t * Math.Tau / 13), 1, mid.X, mid.Y + 1));
            front.DrawGeometry(Pink, Edge, Pennant);
            front.DrawEllipse(Gold, Edge, default, 3, 3);
            front.Pop();
        }

        private double CarX(int i, double t) =>
            (i - 1.5) * 50 - 9 + (2 * Ease(t / Duration) - 1) * (_area.Width / 2 - 114);

        private void Train(double t, DrawingContext back, DrawingContext front)
        {
            double ride = Ease(t / 3) * Ease((Duration - t) / 3);
            Point prev = default;
            for (int i = 0; i < 4; i++)
            {
                double x = CarX(i, t);
                double phase = t * Math.Tau / 15 + i * 1.35;
                double y = (-10 + 7 * Math.Sin(phase)) * ride;
                var car = At(x, y - 11);
                int wave = (int)((t + 4 * i) % 16);
                int frame = wave < 8 ? 94 + wave : Jump + (wave % 4) + (i % 3) * 4;
                _poses[i] = new Pose(At(x, y), frame, Lift: ride * (12 + 1.5 * Math.Cos(phase)));
                if (i > 0) back.DrawLine(Cord, prev, car);
                prev = car;

                front.PushTransform(new TranslateTransform(car.X, car.Y));
                if (i == 3)
                {
                    front.DrawRoundedRectangle(Pink, Edge, new Rect(14, -14, 26, 17), 6, 6);
                    front.DrawRoundedRectangle(Gold, Edge, new Rect(27, -25, 7, 12), 2, 2);
                    front.DrawRoundedRectangle(Pink, Edge, new Rect(24, -29, 13, 6), 2, 2);
                    front.DrawEllipse(Cream, Edge, new Point(39, -8), 4, 4);
                    for (int j = 0; j < 3; j++)
                    {
                        double life = (t / 10 + j / 3.0) % 1;
                        double radius = 2.8 + life * 4;
                        front.PushOpacity(.92 * (1 - life));
                        front.DrawEllipse(Brushes.White, Edge,
                            new Point(30 - 12 * life * life, -34 - 35 * life), radius, radius);
                        front.Pop();
                    }
                }
                var paint = Paints[(i + 1) % 4];
                front.DrawRoundedRectangle(paint, Edge, new Rect(-21, -10, 42, 14), 4, 4);
                front.DrawRoundedRectangle(Cream, Edge, new Rect(-22, -12, 44, 4), 2, 2);
                front.DrawLine(Glint, new Point(-15, -5), new Point(-9, -5));
                Spark(front, new Point(0, -3), .72, Gold);
                for (int j = 0; j < (i == 3 ? 3 : 2); j++)
                {
                    var hub = new Point(j == 2 ? 31 : j == 1 ? 13 : -13, 5);
                    front.DrawEllipse(Ink, null, hub, 5.6, 5.6);
                    front.DrawEllipse(Gold, null, hub, 3.7, 3.7);
                    double angle = x / 5.6;
                    front.DrawLine(Edge, hub, hub + new Vector(2.9 * Math.Cos(angle), 2.9 * Math.Sin(angle)));
                }
                front.Pop();
            }
        }

        private static readonly Geometry Crown = Shape("M-9,-1 L-12,-11 -5,-7 0,-14 5,-7 12,-11 9,-1 Z");

        private void Pyramid(double t, DrawingContext back, DrawingContext front)
        {
            // 先起跳、再合拢，落在两侧伙伴上方。散开时按相反顺序让出落点。
            double edge = Math.Min(t, Duration - t);
            double close = Ease((edge - 5) / 6);
            double flight = Math.Clamp((edge - 3) / 10, 0, 1);
            double settle = Math.Clamp((edge - 13) / 3, 0, 1);
            double squash = 5 * Math.Sin(settle * Math.PI);
            double wobble = Math.Sin((t - 13) * Math.Tau / 11) * settle;
            double lift = 55 * flight + 4 * 42 * flight * (1 - flight) - squash;
            for (int i = 0; i < 3; i += 2)
            {
                int sign = i - 1;
                double x = sign * (56 - 31 * close);
                bool support = edge >= 10;
                _poses[i] = support ? new Pose(At(x), Jump + (wobble * sign > 0 ? 5 : 1),
                    Lift: -squash + sign * wobble * 1.5) :
                    edge > 5 ? _players[i].Running(At(x), t, (i == 0) == (t < Duration / 2)) :
                    new Pose(At(x), 94 + (int)edge);
            }
            int top = edge < 3 ? 32 + (int)edge : edge < 13 ? Jump + 5 :
                t < 16 ? Jump + 7 : Jump + (int)(t / 4) % 3 * 4 + 1 + (int)(t / 2) % 2;
            _poses[1] = new Pose(_origin, top, Offset: 4 * wobble, Lift: lift);
            if (edge <= 13) return;
            Burst(back, At(-37, -85), (t - 14) / 8, 28);
            Burst(back, At(37, -85), (t - 14) / 8, 28);
            front.PushOpacity(settle);
            front.PushTransform(new TranslateTransform(_origin.X + 4 * wobble, _origin.Y - lift - 62));
            front.DrawGeometry(Gold, Edge, Crown);
            front.DrawEllipse(Pink, Edge, new Point(0, -5), 2, 2);
            front.Pop();
            for (int i = 0; i < 6; i++)
            {
                double life = (t / 10 + i * .27) % 1;
                Spark(front, At((i % 2 == 0 ? -1 : 1) * (31 + i * 4), -109 + life * 41),
                    .9 * Math.Sin(life * Math.PI), Paints[i % 5]);
            }
            front.Pop();
        }
    }
}
