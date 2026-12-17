using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace VPet.Plugin.VPetLink;

internal sealed partial class LittleLorisPack : ICompanionPack
{
    private const int Tuck = 106, Breathe = Tuck + 16, SitUp = Breathe + 16;
    private const int Step = SitUp + 16, StepFrames = 16, Jump = Step + StepFrames, JumpFrames = 12;
    private readonly BitmapImage _sheet = LoadSheet("LittleLoris");
    private BitmapImage? _quilt, _music;
    private const int Grip = Jump + JumpFrames;
    private readonly BitmapSource?[] _frames = new BitmapSource?[Grip + 12];
    private readonly Dictionary<string, Figure> _figures = new();
    private (Rect Bounds, Rect Pet, Rect Panel, Rect Menu, int Count, bool Bedtime) _layout;
    private List<Point> _seats = [];
    private IPlay? _play;
    private CompanionCue _cue;
    private double _cueStart;
    private double? _nextPlay;
    private int _round;
    private bool _disposed;
    private readonly List<(TimeSpan Start, Vector Move)> _moves = new();
    private readonly double _paceSeed = Random.Shared.NextDouble();
    private Point? _target;

    public TimeSpan Interval => TimeSpan.FromMilliseconds(125);
    public bool IsExiting => _figures.Values.Any(f => f.Exiting);
    public bool IsFollowing => _moves.Count != 0;
    public bool IsMoving => IsFollowing || _play != null || _figures.Values.Any(f => f.Moving);

    public Point Follow(Point target, TimeSpan elapsed)
    {
        if (_target is Point previous && target != previous)
        {
            // 每段拖动单独缓入缓出，持续拖拽时保留已有速度。
            var delta = target - previous;
            if (_moves.Count > 0 && _moves[^1].Start == elapsed)
                _moves[^1] = (elapsed, _moves[^1].Move + delta);
            else
                _moves.Add((elapsed, delta));
        }
        _target = target;
        // 浮窗跟随最慢的轨迹，成员只在窗内做相对位移。
        for (int i = _moves.Count - 1; i >= 0; i--)
        {
            if ((elapsed - _moves[i].Start).TotalSeconds >= 1.25)
            {
                _moves.RemoveRange(0, i + 1);
                break;
            }
        }
        Point Track(double pace)
        {
            var position = target;
            foreach (var (start, move) in _moves)
            {
                double t = Math.Clamp(((elapsed - start).TotalSeconds - (.25 - .07 * pace)) / (1 - .16 * pace), 0, 1);
                position -= move * (1 - t * t * (3 - 2 * t));
            }
            return position;
        }
        var anchor = Track(0);
        foreach (var figure in _figures.Values)
            figure.Follow(Track(figure.Pace), anchor, IsFollowing);
        return anchor;
    }

    private static BitmapImage LoadSheet(string name)
    {
        var sheet = new BitmapImage();
        using var stream = typeof(LittleLorisPack).Assembly.GetManifestResourceStream($"VPetLink.{name}.png")
            ?? throw new InvalidOperationException(Loc.Text("未找到小小萝莉斯图集。"));
        sheet.BeginInit();
        sheet.CacheOption = BitmapCacheOption.OnLoad;
        sheet.StreamSource = stream;
        sheet.EndInit();
        sheet.Freeze();
        return sheet;
    }

    private BitmapSource Frame(int index)
    {
        if (_frames[index] is { } cached) return cached;
        // 击掌图的两侧各有一只伸手的角色，可单独握住道具。
        var (sheet, cell) = index switch
        {
            >= Grip => (_sheet, 72 + (index - Grip) / 2),
            >= Step => (_music ??= LoadSheet("Music"), index - Step),
            >= Tuck => (_quilt ??= LoadSheet("Quilt"), index - Tuck),
            _ => (_sheet, index)
        };
        var crop = new CroppedBitmap(sheet, new Int32Rect(cell % 8 * 288 + (index >= Grip ? (index - Grip) % 2 * 144 : 0),
            cell / 8 * 176, index >= Grip ? 144 : 288, 176));
        crop.Freeze();
        return _frames[index] = crop;
    }

    public void Update(CompanionStage stage, IReadOnlyList<CompanionMember> members, TimeSpan elapsed)
    {
        if (_disposed) return;
        // 轨迹使用带小数的时间，只有选择图集帧时取整。
        double time = elapsed.Ticks / (double)Interval.Ticks;
        foreach (var (id, figure) in _figures.ToArray())
        {
            if (members.Any(m => m.Id == id) || figure.Leave(time)) continue;
            figure.Detach();
            _figures.Remove(id);
        }
        foreach (var member in members)
        {
            // 每批随机起点，按黄金比例错开相邻编号的步速，一次入场期间保持不变。
            if (!_figures.TryGetValue(member.Id, out var figure))
                _figures.Add(member.Id, figure = new Figure(time, (_paceSeed + member.Number * .618) % 1));
            figure.SetStatus(member, time);
        }
        if (_figures.Count == 0)
        {
            StopPlay();
            return;
        }

        // 离场保留原位，舞台空间不足时优先保证活跃成员尤其是提示可见。
        int count = Math.Max(_figures.Count, _figures.Values.Max(f => f.Seat) + 1);
        bool bedtime = stage.Cue == CompanionCue.Sleep ||
            stage.Cue == CompanionCue.None && stage.WorkPanel.IsEmpty && _figures.Values.Any(f => f.InBed);
        bool returning = _layout.Bedtime && !bedtime;
        var slots = Layout(stage, Math.Min(count, stage.Limit), bedtime);
        if (slots.Count < _figures.Count)
        {
            foreach (var pair in _figures.OrderBy(p => p.Value.Priority).Skip(slots.Count).ToArray())
            {
                pair.Value.Detach();
                _figures.Remove(pair.Key);
            }
        }
        foreach (var figure in _figures.Values)
        {
            if (figure.Seat < 0 || figure.Seat >= slots.Count)
                figure.Seat = Enumerable.Range(0, slots.Count).First(i => !_figures.Values.Any(f => f.Seat == i));
            figure.SetHome(stage, slots[figure.Seat], returning);
        }

        if (_cue != stage.Cue)
        {
            _cue = stage.Cue;
            _cueStart = time;
            _nextPlay = time + 24;
        }
        bool canPlay = !IsFollowing && !bedtime && _cue == CompanionCue.None;
        bool group = LocalPreview.GroupSize(stage.Preview) > 0;
        if (_play != null && (!canPlay || time >= _play.End || !_play.Fits(stage, _figures.Values)))
        {
            if (group && time < _play.End) _nextPlay = time + 2;
            StopPlay();
        }
        bool single = group || stage.Preview is PreviewKind.Run or PreviewKind.HighFive;
        _nextPlay ??= time + (single ? 10 : 24);
        bool groupTurn = (stage.Preview is null or PreviewKind.Crowd) && _round % 2 == 0 && _figures.Count >= 3;
        if (canPlay && _play == null && time >= _nextPlay && _figures.Values.Any(f => f.Ready) &&
            !(groupTurn && Gathering(time)))
        {
            bool clap = stage.Preview == PreviewKind.HighFive || !single && _round % 3 == 1;
            if (groupTurn) _play = NextGroup(stage, time);
            _play ??= group ? TryGroup(stage, time, stage.Preview!.Value) : ChoosePlay(stage, time, clap);
            double end = _play?.End ?? time;
            _nextPlay = single ? (_play != null ? double.PositiveInfinity : time + 4)
                : _round == 0 && _figures.Count >= 2
                ? Math.Max(time + 32, end + 4)
                : end + 48 + _round * 11 % 37;
            _round++;
        }

        _play?.Animate(stage, time);
        foreach (var figure in _figures.Values)
        {
            var pose = _play?.PoseFor(figure, time) ?? figure.Rest(time, _cue, time - _cueStart);
            // 背层由主宠窗口裁剪，跑到窗口边缘时仍用前层绘制完整的角色。
            bool behind = pose.Layer switch
            {
                Depth.Back => stage.Pet.Contains(new Rect(pose.Foot.X - 30, pose.Foot.Y - 68, 60, 72)),
                Depth.Front => false,
                _ => stage.WorkPanel.IntersectsWith(Body(pose.Foot))
            };
            var layer = behind && !IsFollowing ? stage.Back : stage.Front;
            figure.Draw(stage, layer, pose, pose.Frame < 0 ? null : Frame(pose.Frame), time);
        }
    }

    // 以脚底为锚点，头顶给入场和离场的轻跳留出空间。
    private const double HalfWidth = 36, Pitch = 74;
    private static Rect Body(Point foot) => new(foot.X - HalfWidth, foot.Y - 80, 2 * HalfWidth, 88);

    // 画布边缘按整张动作图留白，分身之间只检查角色实际占用的空间。
    private static bool TooClose(Point a, Point b)
    {
        double dx = Math.Abs(a.X - b.X), dy = Math.Abs(a.Y - b.Y);
        return dx < 48 && dy < (dx < 23 ? 56 : 42);
    }

    private List<Point> Layout(CompanionStage stage, int count, bool bedtime)
    {
        var key = (stage.Bounds, stage.Pet, stage.WorkPanel, stage.MenuArea, count, bedtime);
        if (_layout == key) return _seats;

        // 浮窗按屏幕整像素定位，拖拽中的舍入误差不应让边缘候选点反复进出。
        if (_layout.Bedtime == bedtime && _layout.Count == count && _layout.Menu == stage.MenuArea &&
            _layout.Bounds == stage.Bounds && _layout.Pet.Size == stage.Pet.Size &&
            (_layout.Pet.Location - stage.Pet.Location).LengthSquared <= 2 &&
            _layout.Panel.Size == stage.WorkPanel.Size && (stage.WorkPanel.IsEmpty ||
                (_layout.Panel.Location - stage.WorkPanel.Location).LengthSquared <= 2 &&
                !_seats.Any(foot => stage.WorkPanel.IntersectsWith(Body(foot)))))
            return _seats;

        _layout = key;
        _seats = bedtime ? Bedside(stage, count) : Seats(stage, count);
        if (!bedtime && !stage.MenuArea.IsEmpty) AvoidMenu(stage, _seats);
        return _seats;
    }

    private static List<Point> Bedside(CompanionStage stage, int count)
    {
        var (bounds, pet) = (stage.Bounds, stage.Pet);
        var seats = new List<Point>(count);
        if (bounds.Width < 2 * HalfWidth || bounds.Height < 88 || count == 0) return seats;

        // 萝莉斯侧睡时头枕在右边，第一床靠着被沿，后面的床向两侧和后排展开。
        var pillow = new Rect(pet.Left + pet.Width * .66, pet.Top + pet.Height * .54, pet.Width * .34, pet.Height * .46);
        double first = Math.Clamp(pillow.Left - HalfWidth - 2, bounds.Left + HalfWidth, bounds.Right - HalfWidth);
        double floor = Math.Clamp(pet.Bottom - 4, bounds.Top + 80, bounds.Bottom - 8);
        const double pitch = 69;
        var options = new List<Point>();
        for (int row = (int)((bounds.Top + 80 - floor) / 60); floor + row * 60 <= bounds.Bottom - 8; row++)
        {
            double y = floor + row * 60;
            for (int col = 0; col * pitch < bounds.Width; col++)
            {
                double distance = pitch * (col + (row & 1) * .5);
                var left = new Point(first - distance, y);
                var right = new Point(pillow.Right + HalfWidth + 2 + distance, y);
                if (bounds.Contains(Body(left)) && !pillow.IntersectsWith(Body(left))) options.Add(left);
                if (bounds.Contains(Body(right))) options.Add(right);
            }
        }
        foreach (var foot in options.OrderBy(p => stage.MenuArea.IntersectsWith(Body(p)))
                     .ThenBy(p => Math.Abs(p.Y - floor) > 61)
                     .ThenBy(p => Math.Abs(p.X - first) + Math.Abs(p.Y - floor) * 2.5))
        {
            if (stage.WorkPanel.IntersectsWith(Body(foot))) continue;
            seats.Add(foot);
            if (seats.Count == count) break;
        }
        return seats;
    }

    private static void AvoidMenu(CompanionStage stage, List<Point> seats)
    {
        var menu = stage.MenuArea;
        if (seats.Count == 0 || !seats.Any(p => menu.IntersectsWith(Body(p)))) return;
        double offset = seats.Max(p => p.Y) - menu.Top + 10;
        if (seats.All(p => stage.Bounds.Contains(Body(new Point(p.X, p.Y - offset))) &&
            !stage.WorkPanel.IntersectsWith(Body(new Point(p.X, p.Y - offset)))))
        {
            for (int i = 0; i < seats.Count; i++) seats[i] = new Point(seats[i].X, seats[i].Y - offset);
            return;
        }
        for (int i = 0; i < seats.Count; i++)
        {
            var foot = seats[i];
            if (!menu.IntersectsWith(Body(foot))) continue;
            // 只挪动挡住工具栏的分身，先尝试相邻的空位。
            Point[] options = [new(foot.X, menu.Top - 10), new(menu.Left - HalfWidth - 2, foot.Y),
                new(menu.Right + HalfWidth + 2, foot.Y), new(foot.X, menu.Bottom + 82)];
            foreach (var candidate in options.OrderBy(p => (p - foot).LengthSquared))
            {
                var area = Body(candidate);
                if (!stage.Bounds.Contains(area) || stage.WorkPanel.IntersectsWith(area) ||
                    seats.Any(p => p != foot && TooClose(p, candidate))) continue;
                seats[i] = candidate;
                break;
            }
        }
    }

    private static List<Point> Seats(CompanionStage stage, int count)
    {
        var (bounds, pet) = (stage.Bounds, stage.Pet);
        var seats = new List<Point>(count);
        if (bounds.Width < 2 * HalfWidth || bounds.Height < 88 || count == 0) return seats;
        double center = pet.Left + pet.Width / 2;
        double floor = Math.Clamp(Math.Min(pet.Bottom - 9, pet.Top + .966 * pet.Height),
            bounds.Top + 80, bounds.Bottom - 8);
        double gap = Math.Max(Pitch, .175 * pet.Width + 20);
        if (stage.WorkPanel.IntersectsWith(Body(new Point(center, floor))))
            gap = Math.Max(gap, Math.Max(center - stage.WorkPanel.Left, stage.WorkPanel.Right - center) + HalfWidth + 4);
        // 整圈共用一条脚底线，贴底时预留前半圈，避免跑到一半被屏幕截平。
        floor = Math.Min(floor, Math.Max(bounds.Top + 80, bounds.Bottom - 8 - OrbitDepth(gap)));
        // 靠近屏幕角落时，在宽敞的一侧为两只伙伴预留碰头的位置。
        bool corner = !stage.WorkPanel.IsEmpty && stage.WorkPanel.Bottom + 90 > bounds.Bottom &&
            Math.Min(center - bounds.Left, bounds.Right - center) < gap + HalfWidth + 58;
        for (int lane = 0; lane < 3 && seats.Count < 2; lane++)
        for (int side = -1; side <= 1; side += 2)
        {
            double margin = corner && lane > 0 ? 58 : 0;
            var foot = new Point(center + side * (gap + Pitch * lane + margin), floor);
            var area = Body(foot);
            if (bounds.Contains(area) && !stage.WorkPanel.IntersectsWith(area)) seats.Add(foot);
            if (seats.Count == count) return seats;
            if (seats.Count == 2) break;
        }

        // 两侧按半个身位错开。先围住脚边，再往外添座，保持已有成员的位置。
        const double spacing = 56;
        double inner = Math.Max(gap, pet.Width * .185 + 26);
        bool sideClap = !stage.WorkPanel.IsEmpty && stage.WorkPanel.Bottom + 90 > bounds.Bottom;
        double rowStep = Math.Max(sideClap ? 59 : 0, 49 + OrbitDepth(gap) * .36);
        int reserved = center - gap - HalfWidth - 58 >= bounds.Left + 2 ? -1 : 1;
        bool Free(Point foot)
        {
            var area = Body(foot);
            if (!bounds.Contains(area) || stage.WorkPanel.IntersectsWith(area)) return false;
            foreach (var seat in seats)
                if (TooClose(foot, seat)) return false;
            return true;
        }

        for (int col = 0; col * spacing < bounds.Width; col++)
        for (int row = 0; row < 3; row++)
        {
            int lane = row == 2 ? col - 1 : col;
            if (lane < 0 || row == 0 && lane == 0) continue;
            double step = lane + (row == 1 ? .5 : 0);
            for (int side = -1; side <= 1; side += 2)
            {
                // 屏幕底部的击掌要用到桌侧的空位。
                if (sideClap && side == reserved && row == 0 && lane == 1) continue;
                double rise = row * rowStep + Math.Min(14, step * 3);
                var foot = new Point(center + side * (inner + step * spacing), floor - rise);
                if (!Free(foot)) continue;
                seats.Add(foot);
                if (seats.Count == count) return seats;
            }
        }

        var path = Rect.Union(Body(new Point(center - gap, floor)), Body(new Point(center + gap, floor)));
        path.Inflate(0, OrbitDepth(gap));
        if (sideClap) path.Union(new Point(center + reserved * (gap + HalfWidth + 58), floor));
        else if (!stage.WorkPanel.IsEmpty) path.Union(new Point(center, stage.WorkPanel.Bottom + 90));
        var core = new Rect(center - pet.Width * .185, pet.Top + .09 * pet.Height, .37 * pet.Width, .75 * pet.Height);

        // 贴边时先补齐剩余空间，再考虑收紧队形。
        var alternatives = new List<Point>();
        int columns = 1 + (int)((bounds.Width - 2 * HalfWidth) / Pitch);
        for (double y = bounds.Bottom - 8; y >= bounds.Top + 80; y -= 90)
        for (int col = 0; col < columns; col++)
        {
            int opposite = columns - col - 1;
            double x = col == opposite ? bounds.Left + bounds.Width / 2 :
                col < opposite ? bounds.Left + HalfWidth + col * Pitch : bounds.Right - HalfWidth - opposite * Pitch;
            var foot = new Point(x, y);
            if (!stage.WorkPanel.IntersectsWith(Body(foot))) alternatives.Add(foot);
        }
        var ordered = alternatives
            .OrderBy(p => path.IntersectsWith(Body(p)))
            .ThenBy(p => core.IntersectsWith(Body(p)))
            .ThenBy(p => Math.Abs(p.Y - floor) + Math.Abs(p.X - center))
            .ToList();
        // 能在既有位置旁边补齐时，保留原先的站位。
        foreach (var foot in ordered)
        {
            if (!Free(foot)) continue;
            seats.Add(foot);
            if (seats.Count == count) return seats;
        }
        return ordered.Count <= seats.Count ? seats : ordered.Take(count).ToList();
    }

    private Play? ChoosePlay(CompanionStage stage, double tick, bool clap)
    {
        double center = stage.Pet.Left + stage.Pet.Width / 2;
        var ready = _figures.Values.Where(f => f.Ready)
            .OrderBy(f => Math.Abs(f.Home.X - center)).ToArray();
        bool Fits(Play play) => play.Fits(stage, _figures.Values);

        if (clap)
        {
            foreach (var left in ready)
            foreach (var right in ready)
            {
                var a = left.Home;
                var b = right.Home;
                if (a.Y != b.Y || b.X - a.X < 58) continue;
                if (a.X < center && b.X > center && a.Y < stage.Pet.Bottom - 48) continue;
                var mid = new Point((a.X + b.X) / 2, a.Y);
                if (!stage.WorkPanel.IntersectsWith(Rect.Union(Body(a), Body(b))))
                {
                    if (b.X - a.X > 270) continue;
                    var pair = HighFive(left, right, tick, mid);
                    if (Fits(pair)) return pair;
                    continue;
                }

                mid.Y = stage.WorkPanel.Bottom + 82;
                var front = HighFive(left, right, tick, mid);
                if (Fits(front)) return front;

                // 贴着屏幕下沿时到桌侧集合，远端伙伴从桌后过来。
                foreach (double x in new[] { a.X - 29, b.X + 29 })
                {
                    var side = HighFive(left, right, tick, new Point(x, a.Y), true);
                    if (Fits(side)) return side;
                }
            }
            if (stage.Preview == PreviewKind.HighFive) return null;
        }

        if (_round % 2 != 0) Array.Reverse(ready);
        foreach (var figure in ready)
        {
            var home = figure.Home;
            if (home.Y < stage.Pet.Bottom - 48 || Math.Abs(center - home.X) < HalfWidth) continue;
            double farX = Math.Clamp(2 * center - home.X, stage.Bounds.Left + HalfWidth, stage.Bounds.Right - HalfWidth);
            var far = new Point(farX, home.Y);
            var partner = ready.FirstOrDefault(f => (f.Home - far).LengthSquared < .01);
            var orbit = Orbit(figure, partner, tick, farX, stage.Bounds);
            if (orbit != null && Fits(orbit)) return orbit;
        }
        return null;
    }

    private enum Depth { Standing, Back, Front }

    private readonly record struct Pose(Point Foot, int Frame, Depth Layer = Depth.Standing, double Offset = 0,
        double Opacity = 1, double Lift = 0, double? MusicPhase = null);

    private static double OrbitDepth(double radius) => Math.Clamp(radius * .23, 12, 26);

    private static Play? Orbit(Figure first, Figure? second, double tick, double farX, Rect bounds)
    {
        var home = first.Home;
        double center = (home.X + farX) / 2;
        double radius = home.X - center;
        double depth = Math.Min(OrbitDepth(Math.Abs(radius)),
            Math.Min(home.Y - bounds.Top - 80, bounds.Bottom - 8 - home.Y));
        if (depth < 2 || Math.Abs(radius) < 20) return null;

        // 以脚底为锚，前后层在椭圆两端切换。两只共用相位时钟，始终相隔半圈。
        int half = Math.Clamp((int)Math.Ceiling(Math.Abs(radius) / 7), 12, 16);
        return new Play(tick, first, second, half * 2, (other, frame) =>
        {
            double phase = (frame + (other ? half : 0)) % (half * 2);
            double angle = Math.PI * phase / half;
            // 端点直接使用站位，避免浮点舍入让贴边的一帧越出工作区。
            var foot = phase switch
            {
                0 => home,
                _ when phase == half => new Point(farX, home.Y),
                _ => new Point(center + radius * Math.Cos(angle), home.Y - depth * Math.Sin(angle))
            };
            bool back = phase < half;
            return (other ? second! : first).Running(foot, frame, (radius < 0) == back, back ? Depth.Back : Depth.Front);
        });
    }

    private static Play HighFive(Figure left, Figure right, double tick, Point mid, bool side = false)
    {
        int steps = side ? 12 : Math.Clamp((int)Math.Ceiling(
            ((right.Home.X - left.Home.X - 58) / 2 + mid.Y - left.Home.Y) / 12), 1, 12);
        return new Play(tick, left, right, 2 * steps + 18, (other, frame) =>
        {
            var home = other ? right.Home : left.Home;
            var target = new Point(mid.X + (other ? 29 : -29), mid.Y);
            if (frame >= steps && frame < steps + 18)
            {
                // 双人图以两只的中点为锚。
                return new Pose(target, other ? -1 : 66 + (int)frame - steps, Offset: mid.X - target.X);
            }
            bool outward = frame < steps;
            double t = (outward ? frame : 2 * steps + 18 - frame) / steps;
            double angle = t * Math.PI / 2;
            var foot = new Point(home.X + (target.X - home.X) * (1 - Math.Cos(angle)),
                home.Y + (mid.Y - home.Y) * Math.Sin(angle));
            bool behind = side && Math.Abs(target.X - home.X) > 58;
            if (behind) foot.Y -= 20 * Math.Sin(Math.PI * t);
            return (other ? right : left).Running(foot, frame, (target.X > home.X) == outward, behind ? Depth.Back : Depth.Front);
        });
    }

    private interface IPlay
    {
        double End { get; }
        bool Fits(CompanionStage stage, ICollection<Figure> all);
        Pose? PoseFor(Figure figure, double time);
        void Animate(CompanionStage stage, double time) { }
        void Detach() { }
    }

    private void StopPlay()
    {
        _play?.Detach();
        _play = null;
    }

    private sealed class Play(double start, Figure first, Figure? second, int length, Func<bool, double, Pose> sample) : IPlay
    {
        private readonly Point _home = first.Home;
        private readonly Point? _other = second?.Home;
        public double End => start + length;

        public bool Fits(CompanionStage stage, ICollection<Figure> all)
        {
            if (!first.Free || first.Home != _home || !all.Contains(first)) return false;
            if (second != null && (!second.Free || second.Home != _other || !all.Contains(second))) return false;
            // 穿过工作牌的动作具有明确的前后层，停下时给面板留出空间。
            bool Clear(Pose pose)
            {
                var body = Body(pose.Foot);
                if (!stage.Bounds.Contains(body)) return false;
                if (pose.Layer == Depth.Standing && stage.WorkPanel.IntersectsWith(body)) return false;
                foreach (var other in all)
                    if (other != first && other != second &&
                        (TooClose(pose.Foot, other.Home) || TooClose(pose.Foot, other.Foot))) return false;
                return true;
            }
            for (int i = 0; i < length; i++)
                if (!Clear(sample(false, i)) || second != null && !Clear(sample(true, i))) return false;
            return true;
        }

        public Pose? PoseFor(Figure figure, double time) => figure == first || figure == second
            ? sample(figure == second, time - start) : null;
    }

    private sealed class Figure
    {
        private enum Pastime { None, Nap, Bedtime, Wake, Wave, Hop }
        private static readonly int[] Wave = [94, 95, 96, 97, 98, 99, 100, 101, 100, 99, 98, 97, 96, 95, 94];
        private static readonly int[] Hop = [34, 35, 91, 103, 104, 105, 87, 88, 89, 90, 91, 92, 93];
        private readonly Image _sprite = new() { Width = 144, Height = 88, Stretch = Stretch.Fill, IsHitTestVisible = false };
        private MusicNotes? _notes;
        private readonly TextBlock _label = new()
        {
            FontSize = 11, Foreground = Brushes.White, FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center, IsHitTestVisible = false
        };
        private readonly Border _badge;
        private CompanionMember? _member;
        private double? _arrival, _departure;
        private Pastime _pastime;
        private double _idleStart, _nextIdle;
        private bool _dancing;
        private int _wakeFrame;
        public bool InBed => _pastime is Pastime.Bedtime or Pastime.Wake;
        private double _lastDraw;
        private Point? _position;
        private Vector _shift;
        private bool _running, _right = true;
        public double Pace { get; }
        public int Seat = -1;
        public Point Home { get; private set; }
        public Point Foot { get; private set; }
        public int Number => _member!.Number;
        public bool Exiting => _departure.HasValue;
        private bool Ordinary => _member?.State is PetState.Running or PetState.Idle;
        public int Priority => Exiting ? 2 : Ordinary ? 1 : 0;
        public bool CanJoin => Ordinary && !_arrival.HasValue && !Exiting;
        public bool Free => CanJoin && _pastime == Pastime.None;
        public void WaitForFriends(double tick) => _nextIdle = Math.Max(_nextIdle, tick + 2);
        public bool Ready => Free && Foot == Home;
        public bool Moving => Exiting || Foot != Home || _dancing;

        public Figure(double tick, double pace)
        {
            _arrival = tick;
            Pace = pace;
            RenderOptions.SetBitmapScalingMode(_sprite, BitmapScalingMode.HighQuality);
            _badge = new Border { Child = _label, Width = 16, Height = 16, CornerRadius = new CornerRadius(8), IsHitTestVisible = false };
            Panel.SetZIndex(_badge, int.MaxValue);
        }

        public void Follow(Point position, Point anchor, bool following)
        {
            var delta = position - (_position ?? anchor);
            if (Math.Abs(delta.X) > .001) _right = delta.X > 0;
            _running = following && delta.LengthSquared > .000001;
            _position = position;
            _shift = position - anchor;
        }

        public Pose Running(Point foot, double frame, bool right, Depth layer = Depth.Standing) =>
            new(foot, (right ? 24 : 16) + (int)((frame * (.8 + .2 * Pace) + 8 * Pace) % 8), layer);

        public void SetHome(CompanionStage stage, Point home, bool returning)
        {
            if (!returning || _arrival.HasValue) Foot += home - Home;
            if (stage.Cue == CompanionCue.Sleep) Foot = home;
            Home = home;
            var area = Body(Foot);
            if (!stage.Bounds.Contains(area) || returning && stage.WorkPanel.IntersectsWith(area)) Foot = Home;
        }

        public bool Leave(double tick)
        {
            _pastime = Pastime.None;
            _arrival = null;
            _departure ??= tick;
            return tick - _departure.Value < 12;
        }

        public void SetStatus(CompanionMember member, double tick)
        {
            if (_departure is double exit)
            {
                // 挥手期间可以直接接回任务，已经跳走则重新落地。
                _departure = null;
                if (tick - exit >= 9) _arrival = tick;
                _nextIdle = tick + 96;
            }
            if (_arrival is double entry && tick - entry >= 10) _arrival = null;
            bool stateChanged = _member?.State != member.State;
            _member = member;
            if (!stateChanged) return;
            if (!Ordinary) _pastime = Pastime.None;
            _nextIdle = tick + Random.Shared.Next(88, 145);
            var (mark, color) = member.State switch
            {
                PetState.Waiting => ("?", Brushes.DarkGoldenrod),
                PetState.Completed => ("✓", Brushes.Teal),
                PetState.Failed => ("!", Brushes.Crimson),
                _ => ("", Brushes.DarkSlateBlue)
            };
            _label.Text = mark;
            _badge.Background = color;
            _badge.Visibility = Ordinary ? Visibility.Collapsed : Visibility.Visible;
        }

        public Pose Rest(double tick, CompanionCue cue, double beat)
        {
            if (_departure is double exit)
            {
                int frame = (int)(tick - exit);
                double jump = Math.Max(0, tick - exit - 8);
                return new Pose(Foot, 94 + frame, Opacity: 1 - jump / 4, Lift: jump * 2);
            }
            if (_arrival is double entry)
            {
                int frame = (int)(tick - entry);
                return new Pose(Foot, 84 + frame, Opacity: Math.Min(1, (frame + 1) * .28));
            }

            // 被打断后按经过的时间跑回原位，速度与屏幕刷新率无关。
            var remaining = Home - Foot;
            double step = (tick - _lastDraw) * (10 + 2 * Pace);
            if (remaining.Length > step)
                return Running(Foot + remaining * (step / remaining.Length), tick, remaining.X > 0);
            if (_running || !Ordinary)
            {
                _pastime = Pastime.None;
                _nextIdle = tick + 80 + 48 * Pace;
                return _running ? Running(Home, tick, _right) : Idle(tick);
            }
            return AtHome(tick, cue, beat);
        }

        private Pose AtHome(double tick, CompanionCue cue, double beat)
        {
            double speed = .88 + .12 * Pace;
            if (cue == CompanionCue.Sleep && _pastime != Pastime.Bedtime)
            {
                _pastime = Pastime.Bedtime;
                _idleStart = tick;
            }
            else if (cue != CompanionCue.Sleep && _pastime == Pastime.Bedtime)
            {
                // 刚坐下就被叫醒时，从最接近当前姿势的起身帧开始。
                _wakeFrame = Math.Max(0, 26 - (int)((tick - _idleStart) * speed));
                _pastime = Pastime.Wake;
                _idleStart = tick;
            }
            if (cue is CompanionCue.Music or CompanionCue.MusicPeak or CompanionCue.Pat)
            {
                _pastime = Pastime.None;
                _nextIdle = tick + 80 + 48 * Pace;
                if (cue == CompanionCue.Pat)
                    return new Pose(Home, Wave[(int)(beat * (.8 + .2 * Pace)) % Wave.Length]);

                // 按整拍错开不同分身在舞步中的起点，共用落脚节奏。
                bool peak = cue == CompanionCue.MusicPeak;
                int length = peak ? JumpFrames : StepFrames;
                double phase = beat + 4 * (int)(Pace * (length / 4)) + Pace * .8;
                int image = (peak ? Jump : Step) + (int)phase % length;
                // 四帧一拍，屈膝和落地时脚底贴地，腾空时沿抛物线移动。
                double air = Math.Clamp((phase % 4 - .6) / 2.8, 0, 1);
                double lift = 4 * air * (1 - air) * (peak ? 9 + Pace : 2 + Pace);
                double sway = peak ? 3 * Math.Sin(phase * Math.Tau / 8) : -5 * Math.Sin(phase * Math.Tau / 16);
                return new Pose(Home, image, Offset: sway, Lift: lift, MusicPhase: phase);
            }
            if (_pastime == Pastime.None && tick >= _nextIdle)
            {
                _pastime = Random.Shared.Next(3) switch { 0 => Pastime.Wave, 1 => Pastime.Hop, _ => Pastime.Nap };
                _idleStart = tick;
            }
            if (_pastime == Pastime.None) return Idle(tick);
            int frame = (int)((tick - _idleStart) * speed);
            switch (_pastime)
            {
                case Pastime.Bedtime or Pastime.Nap when frame < 10: return new Pose(Home, 32 + frame);
                case Pastime.Bedtime when frame < 26: return new Pose(Home, Tuck + frame - 10);
                case Pastime.Bedtime: return new Pose(Home, Breathe + (frame - 26) / 2 % 16);
                case Pastime.Nap when frame < 34: return new Pose(Home, 42 + (frame - 10) / 2 % 12);
                case Pastime.Nap when frame < 46: return new Pose(Home, 54 + frame - 34);
                case Pastime.Wake when frame + _wakeFrame < 16: return new Pose(Home, SitUp + frame + _wakeFrame);
                case Pastime.Wake when frame + _wakeFrame < 28: return new Pose(Home, 54 + frame + _wakeFrame - 16);
                case Pastime.Wave when frame < Wave.Length: return new Pose(Home, Wave[frame]);
                case Pastime.Hop when frame < Hop.Length: return new Pose(Home, Hop[frame]);
            }
            _pastime = Pastime.None;
            _nextIdle = tick + Random.Shared.Next(72, 137);
            return Idle(tick);
        }

        private Pose Idle(double tick) => new(Home, (int)((tick * (.5 + .12 * Pace) + Number * 3) % 16));

        public void Draw(CompanionStage stage, Canvas layer, Pose pose, BitmapSource? frame, double time)
        {
            _lastDraw = time;
            Foot = pose.Foot;
            double x = Foot.X, y = Foot.Y;
            if (_shift != default)
            {
                x += Travel(_shift.X / stage.Dpi.DpiScaleX, x - stage.Bounds.Left - HalfWidth, stage.Bounds.Right - HalfWidth - x);
                y += Travel(_shift.Y / stage.Dpi.DpiScaleY, y - stage.Bounds.Top - 80, stage.Bounds.Bottom - 8 - y);
            }
            int depth = (int)Math.Round(y);
            if (Panel.GetZIndex(_sprite) != depth) Panel.SetZIndex(_sprite, depth);
            bool grip = pose.Frame >= Grip;
            double width = grip ? 72 : 144;
            if (_sprite.Width != width) _sprite.Width = width;
            double anchor = !grip ? 72 : (pose.Frame - Grip) % 2 == 0 ? 47 : 25;
            Place(layer, _sprite, x + pose.Offset - anchor, y - 80 - pose.Lift);
            _dancing = pose.MusicPhase.HasValue;
            if (pose.MusicPhase is double phase)
            {
                _notes ??= new MusicNotes();
                _notes.Show(layer, stage.Bounds, x, y, phase, stage.Cue == CompanionCue.MusicPeak);
            }
            else _notes?.Clear();
            if (_sprite.Source != frame) _sprite.Source = frame;
            _sprite.Opacity = pose.Opacity;
            _badge.Opacity = pose.Opacity * .96;
            double airborne = pose.Frame switch
            {
                84 => 11, 85 or 86 => 13, 87 => 6,
                >= 103 and <= 105 => pose.Lift * 2,
                _ => 0
            };
            // 击掌的两只共用一张图，标记和鼠标命中仍以各自的脚底为锚。
            double cx = x + (pose.Frame is -1 or >= 66 and < 84 ? 0 : pose.Offset);
            double height = pose.Frame switch
            {
                >= Tuck + 13 and < SitUp + 5 => 42,
                >= Tuck and < Step or >= 36 and <= 60 => 54,
                _ => 62
            };
            var body = new Rect(cx - 22, y - height - pose.Lift - airborne, 44, height);
            if (!Ordinary) Place(layer, _badge, cx - 8, Math.Max(stage.Bounds.Top, body.Top - 18));
            if (!Exiting) stage.Interaction?.Add(stage, _member!, body, depth, layer != stage.Front);
        }

        // 长距离拖动时逐渐收窄队形，避免分身突然钉在浮窗边缘。
        private static double Travel(double distance, double before, double after)
        {
            double room = distance < 0 ? before : after;
            if (room <= 0) return 0;
            double span = room / 2;
            double excess = Math.Abs(distance) - span;
            return excess <= 0 ? distance : Math.CopySign(span + span * excess / (span + excess), distance);
        }

        private static void Place(Canvas layer, FrameworkElement item, double x, double y)
        {
            if (item.Parent != layer)
            {
                (item.Parent as Canvas)?.Children.Remove(item);
                layer.Children.Add(item);
            }
            if (item.RenderTransform is not TranslateTransform position)
                item.RenderTransform = position = new TranslateTransform();
            position.X = x;
            position.Y = y;
        }

        public void Detach()
        {
            (_sprite.Parent as Canvas)?.Children.Remove(_sprite);
            (_badge.Parent as Canvas)?.Children.Remove(_badge);
            _notes?.Clear();
        }
    }

    public void Dispose()
    {
        _disposed = true;
        StopPlay();
        foreach (var figure in _figures.Values) figure.Detach();
        _figures.Clear();
        Array.Clear(_frames);
    }
}
