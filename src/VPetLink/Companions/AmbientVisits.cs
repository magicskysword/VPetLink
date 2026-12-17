using System;
using System.Collections.Generic;

namespace VPet.Plugin.VPetLink;

internal sealed class AmbientVisits
{
    private const string IdPrefix = "visit/";
    private readonly List<ChildStatus> _visitors = [];
    private double? _next;
    private int _target;

    internal static bool IsVisitor(CompanionMember member) =>
        member.Agent == null && member.Id.StartsWith(IdPrefix, StringComparison.Ordinal);

    internal void Reset()
    {
        _visitors.Clear();
        _target = 0;
        _next = null;
    }

    internal IReadOnlyList<ChildStatus> Read(double seconds, int limit)
    {
        if (limit <= 0)
        {
            Reset();
            return _visitors;
        }
        if (_visitors.Count > limit) _visitors.RemoveRange(limit, _visitors.Count - limit);
        _target = Math.Min(limit, _target);
        _next ??= seconds + Random.Shared.Next(8, 19);
        if (seconds < _next) return _visitors;

        // 每次只进出一只，菜单收起或暂停恢复时也不会一次补齐整场动作。
        if (_visitors.Count == 0) _target = PickCount(limit);
        if (_visitors.Count < _target)
            _visitors.Add(new($"{IdPrefix}{_visitors.Count + 1}", PetState.Idle));
        else
        {
            _target = 0;
            _visitors.RemoveAt(_visitors.Count - 1);
        }
        _next = seconds + (_visitors.Count == 0 ? Random.Shared.Next(55, 151)
            : _visitors.Count == _target ? Random.Shared.Next(22, 56)
            : 1.8 + Random.Shared.NextDouble() * 2.2);
        return _visitors;
    }

    private static int PickCount(int limit)
    {
        double total = 0;
        for (int n = 1; n <= limit; n++) total += 1.0 / n;
        double draw = Random.Shared.NextDouble() * total;
        for (int n = 1; n < limit; n++)
            if ((draw -= 1.0 / n) < 0) return n;
        return limit;
    }
}
