using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace WorkingSalvagersAndMiners;

/// <summary>
/// Finds the way through open water to a waypoint outside a sub or wreck. The game's bots swim straight at their target there,
/// and give up if there's a sub in between.
/// </summary>
public sealed class SwimRoute
{
    private const float Reached = 80;
    private const float TightSpotPenalty = 4;
    private const float ShoulderWidth = 40;
    private const int ChecksPerWaypoint = 25;

    // For every waypoint around the two subs, how far it is from there to the goal.
    private readonly Dictionary<WayPoint, float> distances = new();
    // And which one to go to next.
    private readonly Dictionary<WayPoint, WayPoint> nextOf = new();
    private WayPoint current;
    // The ones that turned out to be hard to get to.
    private readonly HashSet<WayPoint> skipped = new();

    public WayPoint Goal { get; }

    public SwimRoute(WayPoint goal, Submarine otherSub)
    {
        Goal = goal;
        var nearby = Around(goal.Submarine);
        distances[goal] = 0;
        // The goal can be tucked away between bits of hull, so also use the waypoints that are in sight of it.
        foreach (WayPoint w in nearby.Where(w => w != goal && IsClear(w.WorldPosition, goal.WorldPosition))) { Set(w, goal, Vector2.Distance(w.WorldPosition, goal.WorldPosition)); }
        Spread(nearby);

        if (otherSub == null) { return; }
        var others = Around(otherSub);
        var acrossTheGap = others.Select(w => (w, next: FindBest(w.WorldPosition, ChecksPerWaypoint))).Where(x => x.next != null).ToList();
        foreach (var (w, next) in acrossTheGap) { Set(w, next, Vector2.Distance(w.WorldPosition, next.WorldPosition) + distances[next]); }
        Spread(others);
    }

    private static HashSet<WayPoint> Around(Submarine sub) => Routes.OutsideOf(sub).Where(Routes.IsInOpenWater).ToHashSet();

    // Follows the links between waypoints to fill in the distances (Dijkstra's algorithm).
    private void Spread(HashSet<WayPoint> waypoints)
    {
        var queue = new PriorityQueue<WayPoint, float>(distances.Where(d => waypoints.Contains(d.Key)).Select(d => (d.Key, d.Value)));
        while (queue.TryDequeue(out WayPoint current, out float distance))
        {
            if (distance > distances[current]) { continue; }
            foreach (WayPoint next in Routes.LinksOf(current).Where(waypoints.Contains))
            {
                float newDistance = distance + Vector2.Distance(current.WorldPosition, next.WorldPosition) * (Routes.IsTight(next) ? TightSpotPenalty : 1);
                if (distances.TryGetValue(next, out float known) && known <= newDistance) { continue; }
                Set(next, current, newDistance);
                queue.Enqueue(next, newDistance);
            }
        }
    }

    private void Set(WayPoint w, WayPoint next, float distance)
    {
        distances[w] = distance;
        nextOf[w] = next;
    }

    /// <summary>
    /// The waypoint to swim to now. Sticks to the same route for as long as that works,
    /// because choosing the best one again and again can make someone go back and forth between two of them.
    /// </summary>
    /// <param name="isInSight">False if they're squeezed in somewhere, so there's no clear way to any waypoint.</param>
    public WayPoint GetNext(Vector2 from, out bool isInSight)
    {
        if (current != null && !IsClear(from, current.WorldPosition)) { current = null; }
        current ??= FindBest(from, int.MaxValue);
        isInSight = current != null;
        if (!isInSight) { return lastResort = distances.Keys.Where(w => !skipped.Contains(w)).DefaultIfEmpty(Goal).MinBy(w => Vector2.DistanceSquared(from, w.WorldPosition)); }
        while (current != Goal && Vector2.DistanceSquared(from, current.WorldPosition) < Reached * Reached)
        {
            current = nextOf[current];
        }
        // Cut corners where possible.
        while (current != Goal && !skipped.Contains(nextOf[current]) && IsClear(from, nextOf[current].WorldPosition)) { current = nextOf[current]; }
        return current;
    }

    /// <summary>The first one on the way from this waypoint that isn't within a certain distance of a place, or the goal.</summary>
    public WayPoint GetNextOutside(WayPoint start, Vector2 center, float radius)
    {
        while (start != Goal && Vector2.Distance(start.WorldPosition, center) < radius) { start = nextOf[start]; }
        return start;
    }

    private WayPoint lastResort;

    /// <summary>Call this when they're not getting any closer, for example because they're snagged on a corner.</summary>
    public void TryAnotherWay()
    {
        if ((current ?? lastResort) is { } blocked) { skipped.Add(blocked); }
        if (skipped.Count >= distances.Count) { skipped.Clear(); }
        current = null;
    }

    private WayPoint FindBest(Vector2 from, int maxChecks) => distances.Keys
        .Where(w => !skipped.Contains(w))
        .OrderBy(w => Vector2.Distance(from, w.WorldPosition) + distances[w])
        .Take(maxChecks)
        .FirstOrDefault(w => IsClear(from, w.WorldPosition));

    // Whether someone in a diving suit can swim there in a straight line, without bumping into rocks or hulls.
    public static bool IsClear(Vector2 from, Vector2 to)
    {
        if (Vector2.DistanceSquared(from, to) < 1) { return true; }
        Vector2 direction = Vector2.Normalize(to - from);
        Vector2 side = new Vector2(-direction.Y, direction.X) * ShoulderWidth;
        return Check(Vector2.Zero) && Check(side) && Check(-side);

        bool Check(Vector2 offset) => Submarine.PickBody(ConvertUnits.ToSimUnits(from + offset), ConvertUnits.ToSimUnits(to + offset),
            collisionCategory: Physics.CollisionLevel | Physics.CollisionWall) == null;
    }
}
