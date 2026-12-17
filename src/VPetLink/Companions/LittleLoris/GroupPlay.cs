using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace VPet.Plugin.VPetLink;

internal sealed partial class LittleLorisPack
{
    private static readonly PreviewKind[] Games =
        [PreviewKind.SkipRope, PreviewKind.Tug, PreviewKind.Volley, PreviewKind.Train, PreviewKind.Pyramid];
    private int _nextGame;

    // 贴着屏幕下沿时，工作牌或主宠两侧也要有整组道具的空间。
    public int MinimumStageWidth(int count, double petWidth, bool desk)
    {
        if (count < 3) return 0;
        int lane = count == 3 ? 230 : 311;
        return (int)Math.Ceiling(petWidth * (desk ? .72 : .38) + 2 * lane);
    }

    private bool Gathering(double tick)
    {
        // 让已经在打盹或挥手的伙伴自然收尾，集合期间不再各自开始下一轮待机动作。
        int required = Math.Min(LocalPreview.GroupSize(Games[_nextGame]), _figures.Values.Count(f => f.CanJoin));
        if (required < 3 || _figures.Values.Count(f => f.Ready) >= required) return false;
        foreach (var f in _figures.Values)
            if (f.CanJoin) f.WaitForFriends(tick);
        return true;
    }

    private IPlay? NextGroup(CompanionStage stage, double tick)
    {
        int count = _figures.Values.Count(f => f.Ready);
        if (count < 3) return null;
        for (int i = 0; i < Games.Length; i++)
        {
            int index = (_nextGame + i) % Games.Length;
            var kind = Games[index];
            if (count < LocalPreview.GroupSize(kind) || TryGroup(stage, tick, kind) is not { } play) continue;
            _nextGame = (index + 1) % Games.Length;
            return play;
        }
        return null;
    }

    private GroupPlay? TryGroup(CompanionStage stage, double tick, PreviewKind kind)
    {
        int count = LocalPreview.GroupSize(kind);
        if (count == 0 || _figures.Values.Count(f => f.Ready) < count) return null;
        var (bounds, pet) = (stage.Bounds, stage.Pet);
        var (half, height) = kind switch
        {
            PreviewKind.SkipRope => (110, 99),
            PreviewKind.Volley => (108, 146),
            PreviewKind.Tug => (148, 100),
            PreviewKind.Train => (151, 118),
            _ => (90, 159)
        };
        if (bounds.Width < 2 * half + 2 || bounds.Height < height + 10) return null;
        double center = pet.Left + pet.Width / 2;
        double bottom = bounds.Bottom - 9;
        double floor = Math.Clamp(pet.Bottom + 3, bounds.Top + height + 1, bottom);
        var face = new Rect(center - pet.Width * .19, pet.Top + pet.Height * .08, pet.Width * .38, pet.Height * .45);
        // 从脚边开始找完整的活动区域，工作时优先使用桌侧，贴边时让到宽敞的一侧。
        double left = bounds.Left + half + 1, right = bounds.Right - half - 1;
        double side = Math.Max(pet.Width * .19, stage.WorkPanel.IsEmpty ? 0 : stage.WorkPanel.Width / 2);
        double[] xs = [Math.Clamp(center, left, right), center - half * .6, center + half * .6,
            center - side - half - 4, center + side + half + 4, left, right];
        double[] ys = [floor, bottom, stage.MenuArea.Top - 10, stage.WorkPanel.Top - 10];
        foreach (double y in ys)
        {
            if (!double.IsFinite(y) || y < bounds.Top + height || y > bottom) continue;
            foreach (double x in xs)
            {
                if (x < left || x > right) continue;
                var area = new Rect(x - half, y - height, 2 * half, height + 8);
                if (!GroupPlay.Clear(stage, area) || face.IntersectsWith(area)) continue;
                // 优先让本来就站在场内的分身参加，其他分身留在原位。
                double Distance(Figure f) => Math.Abs(f.Home.X - x) + Math.Abs(f.Home.Y - y);
                var players = _figures.Values.Where(f => f.Ready)
                    .OrderByDescending(f => area.IntersectsWith(Body(f.Home))).ThenBy(Distance)
                    .Take(count).OrderBy(f => f.Home.X).ToArray();
                if (_figures.Values.Any(f => !players.Contains(f) && GroupPlay.Obstructs(f, area))) continue;
                if (kind == PreviewKind.Train)
                {
                    // 有余地时延长轨道，保留起点和终点附近的停靠空间。
                    for (int n = 0; n < 9; n++)
                    {
                        var wider = Rect.Inflate(area, 10, 0);
                        if (!GroupPlay.Clear(stage, wider) || face.IntersectsWith(wider) ||
                            _figures.Values.Any(f => !players.Contains(f) && GroupPlay.Obstructs(f, wider))) break;
                        area = wider;
                    }
                }
                return new GroupPlay(kind, tick, players, area);
            }
        }
        return null;
    }

    private sealed partial class GroupPlay : IPlay
    {
        private const int Duration = 48;
        private readonly PreviewKind _kind;
        private readonly Figure[] _players;
        private readonly Point[] _homes;
        private readonly Pose[] _poses;
        private readonly Rect _area;
        private readonly Point _origin;
        private readonly double _start, _travel;
        private readonly PropLayer _behind = new(-1), _front = new(int.MaxValue - 1);

        public double End => _start + 2 * _travel + Duration;

        public GroupPlay(PreviewKind kind, double start, Figure[] players, Rect area)
        {
            _kind = kind;
            _start = start;
            _players = players;
            _homes = players.Select(f => f.Home).ToArray();
            _poses = new Pose[players.Length];
            _area = area;
            _origin = new Point(area.Left + area.Width / 2, area.Bottom - 8);
            double longest = 0;
            for (int i = 0; i < players.Length; i++)
                longest = Math.Max(longest, Math.Max((_homes[i] - Mark(i, false)).Length, (_homes[i] - Mark(i, true)).Length));
            _travel = Math.Clamp(Math.Ceiling(longest / 15), 5, 16);
        }

        internal static bool Clear(CompanionStage stage, Rect area) =>
            stage.Bounds.Contains(area) && !stage.WorkPanel.IntersectsWith(area) &&
            !stage.MenuArea.IntersectsWith(area) && !stage.ChatArea.IntersectsWith(area);

        internal static bool Obstructs(Figure f, Rect area) =>
            area.IntersectsWith(Body(f.Home)) || area.IntersectsWith(Body(f.Foot));

        public bool Fits(CompanionStage stage, ICollection<Figure> all)
        {
            if (!Clear(stage, _area)) return false;
            for (int i = 0; i < _players.Length; i++)
                if (!_players[i].Free || _players[i].Home != _homes[i] || !all.Contains(_players[i])) return false;
            foreach (var f in all)
                if (Array.IndexOf(_players, f) < 0 && Obstructs(f, _area)) return false;
            return true;
        }

        private Point At(double x, double y = 0) => new(_origin.X + x, _origin.Y + y);
        private static double Ease(double t)
        {
            t = Math.Clamp(t, 0, 1);
            return t * t * (3 - 2 * t);
        }

        private Point Mark(int i, bool returning) => _kind switch
        {
            PreviewKind.Tug => At(TugX(i)),
            PreviewKind.Train => At(CarX(i, returning ? Duration : 0)),
            PreviewKind.Pyramid => At((i - 1) * 56),
            _ => At((i - 1) * 74)
        };

        public void Animate(CompanionStage stage, double time)
        {
            double t = time - _start - _travel;
            if (t < 0 || t >= Duration)
            {
                Detach();
                bool returning = t >= Duration;
                double u = Ease((returning ? End - time : time - _start) / _travel);
                for (int i = 0; i < _players.Length; i++)
                {
                    var home = _homes[i];
                    var path = Mark(i, returning) - home;
                    var foot = home + u * path;
                    double arc = Math.Min(i % 2 == 0 ? 11 : 20, path.Length * .25);
                    foot.Y = Math.Max(stage.Bounds.Top + 80, foot.Y - arc * Math.Sin(Math.PI * u));
                    bool behind = stage.WorkPanel.IntersectsWith(Body(foot));
                    _poses[i] = path.Length < 5 ? new Pose(foot, 0) :
                        _players[i].Running(foot, time - _start, (path.X > 0) != returning, behind ? Depth.Back : Depth.Front);
                }
                return;
            }

            using var back = _behind.Open(stage.Front);
            using var front = _front.Open(stage.Front);
            double fade = Math.Min(Ease(t / 2), Ease((Duration - t) / 2));
            back.PushOpacity(fade);
            front.PushOpacity(fade);
            switch (_kind)
            {
                case PreviewKind.SkipRope: SkipRope(t, back, front); break;
                case PreviewKind.Volley: Volley(t, front); break;
                case PreviewKind.Tug: Tug(t, back, front); break;
                case PreviewKind.Train: Train(t, back, front); break;
                case PreviewKind.Pyramid: Pyramid(t, back, front); break;
            }
            back.Pop();
            front.Pop();
        }

        public Pose? PoseFor(Figure figure, double time)
        {
            int index = Array.IndexOf(_players, figure);
            return index < 0 ? null : _poses[index];
        }

        public void Detach()
        {
            _front.Detach();
            _behind.Detach();
        }

        // 前后两层复用同一对视觉对象，绳子转到身后时不必更换角色层级。
        private sealed class PropLayer : FrameworkElement
        {
            private readonly DrawingVisual _visual = new();

            internal PropLayer(int z)
            {
                IsHitTestVisible = false;
                Panel.SetZIndex(this, z);
                AddVisualChild(_visual);
            }

            protected override int VisualChildrenCount => 1;
            protected override Visual GetVisualChild(int index) => _visual;

            public DrawingContext Open(Canvas layer)
            {
                if (Parent != layer)
                {
                    Detach();
                    layer.Children.Add(this);
                }
                return _visual.RenderOpen();
            }

            public void Detach() => (Parent as Canvas)?.Children.Remove(this);
        }
    }
}
