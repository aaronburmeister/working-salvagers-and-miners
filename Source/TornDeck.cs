using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace WorkingSalvagersAndMiners;

/// <summary>
/// The parts of a wreck that are so badly damaged that they don't have rooms anymore, such as the middle deck of the Barsuk.
/// To the game, that's the same as the water outside, but there can be more rooms behind them.
/// </summary>
public static class TornDeck
{
    private const float MaxDistance = 300; // from the nearest waypoint

    private sealed record Layout(List<Rectangle> Parts, HashSet<WayPoint> WayPoints);

    private static readonly ConditionalWeakTable<Submarine, Layout> Layouts = new();

    public static bool Contains(WayPoint w) => IsWreck(w.Submarine) && GetLayout(w.Submarine).WayPoints.Contains(w);

    public static bool IsIn(Submarine wreck, Vector2 position)
    {
        if (!IsWreck(wreck) || FindNearest(wreck, position) is not { } nearest) { return false; }
        return Vector2.Distance(nearest.WorldPosition, position) < MaxDistance && IsEnclosed(position - wreck.WorldPosition, GetLayout(wreck).Parts);
    }

    public static WayPoint FindNearest(Submarine wreck, Vector2 position) =>
        GetLayout(wreck).WayPoints.MinBy(w => Vector2.DistanceSquared(w.WorldPosition, position));

    private static bool IsWreck(Submarine sub) => sub?.Info is { IsWreck: true };

    private static Layout GetLayout(Submarine wreck) => Layouts.GetValue(wreck, _ => CreateLayout(wreck));

    private static Layout CreateLayout(Submarine wreck)
    {
        var parts = Structure.WallList.Where(s => s.HasBody && !s.IsPlatform).Cast<MapEntity>().Concat(Hull.HullList).Concat(Gap.GapList)
            .Where(e => e.Submarine == wreck).Select(e => e.WorldRect).ToList();
        for (int i = 0; i < parts.Count; i++)
        {
            Rectangle rect = parts[i];
            rect.Location -= wreck.WorldPosition.ToPoint();
            parts[i] = rect;
        }
        var all = WayPoint.WayPointList.Where(w => w.Submarine == wreck).ToList();
        var water = all.Where(Routes.HasNoRoom).ToHashSet();
        var sections = FindGroups(all.Where(w => !water.Contains(w)).ToHashSet());
        var enclosed = FindGroups(water.Where(w => IsEnclosed(w.WorldPosition - wreck.WorldPosition, parts)).ToHashSet());
        // The water under an overhang looks the same. But a torn deck connects parts of the wreck that are cut off from each other otherwise.
        var torn = enclosed.Where(g => sections.Count(s => s.Any(w => w.CurrentHull != null) && s.Any(w => Routes.LinksOf(w).Any(g.Contains))) > 1);
        return new Layout(parts, torn.SelectMany(g => g).ToHashSet());
    }

    // Splits them up into groups that are connected.
    private static List<HashSet<WayPoint>> FindGroups(HashSet<WayPoint> wayPoints)
    {
        var groups = new List<HashSet<WayPoint>>();
        var left = new HashSet<WayPoint>(wayPoints);
        while (left.Count > 0)
        {
            var group = new HashSet<WayPoint>();
            var toCheck = new Queue<WayPoint>();
            toCheck.Enqueue(left.First());
            while (toCheck.TryDequeue(out WayPoint w))
            {
                if (!left.Remove(w)) { continue; }
                group.Add(w);
                foreach (WayPoint next in Routes.LinksOf(w)) { toCheck.Enqueue(next); }
            }
            groups.Add(group);
        }
        return groups;
    }

    // Whether there's a part of the wreck above it and another one below, and it isn't in a room or doorway.
    private static bool IsEnclosed(Vector2 position, List<Rectangle> parts)
    {
        bool above = false, below = false;
        foreach (Rectangle rect in parts)
        {
            if (position.X < rect.X || position.X > rect.Right) { continue; }
            // In this game, Y is the top edge.
            if (rect.Y - rect.Height / 2f >= position.Y) { above = true; } else { below = true; }
        }
        return above && below;
    }
}
