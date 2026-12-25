using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace WorkingSalvagersAndMiners;

/// <summary>An opening in a wreck: the waypoint in open water in front of it, and the rooms behind it, nearest first.</summary>
public sealed record Entrance(WayPoint Outside, List<Hull> Rooms, int OpenDirections);

/// <summary>A way out: the waypoint in open water, and the direction to keep going in to get clear of the hull.</summary>
public sealed record Exit(WayPoint Outside, Vector2 Direction);

/// <summary>The first door to cut open on the way to a room (null if there's none), the waypoint in front of it, and all the ones up to there.</summary>
public sealed record Way(Door ShutDoor, WayPoint InFront, List<WayPoint> Path);

/// <summary>Works out which parts of a sub or wreck a bot can get to, by following the waypoints through doors they can open.</summary>
public static class Routes
{
    public static IEnumerable<WayPoint> OutsideOf(Submarine sub) =>
        WayPoint.WayPointList.Where(w => w.Submarine == sub && IsOutside(w) && !Level.Loaded.IsPositionInsideWall(w.WorldPosition));

    /// <summary>
    /// The ways out of a sub or wreck that can be used from where the character is now. Real airlocks come first;
    /// the hatches of docking ports work too, but they tend to flood the room behind them.
    /// </summary>
    public static List<Exit> FindExits(Submarine sub, Character character, WayPoint preferred = null)
    {
        var start = StartingPoints(sub, character);
        var cameFrom = FindReachable(start, sub, character, canCut: false);
        return cameFrom.Keys.Where(IsInOpenWater)
            .OrderByDescending(w => w == preferred)
            .ThenByDescending(w => PathTo(w, cameFrom).FirstOrDefault(p => p.CurrentHull != null)?.CurrentHull.IsAirlock ?? false)
            // Doors before hatches, because those are above a ladder.
            .ThenByDescending(w => PathTo(w, cameFrom).FirstOrDefault(p => p.ConnectedGap != null)?.ConnectedGap.IsHorizontal ?? false)
            .Select(w => new Exit(w, DirectionOf(w, PathTo(w, cameFrom).FirstOrDefault(p => p.ConnectedGap != null || TornDeck.Contains(p)))))
            .ToList();
    }

    // Straight out through the door or hatch.
    private static Vector2 DirectionOf(WayPoint outside, WayPoint doorway)
    {
        Vector2 direction = outside.WorldPosition - (doorway ?? (ISpatialEntity)outside.Submarine).WorldPosition;
        if (doorway?.ConnectedGap == null) { return Vector2.Normalize(direction); }
        return doorway.ConnectedGap.IsHorizontal ? new Vector2(MathF.Sign(direction.X), 0) : new Vector2(0, MathF.Sign(direction.Y));
    }

    /// <summary>
    /// The ways into the wreck, best first, each with the rooms that can be reached from there without going outside again.
    /// Wrecks often lie on rocks, so an opening can be on a side that's impossible to get to.
    /// </summary>
    public static List<Entrance> FindEntrances(Submarine wreck, Submarine home, Character character, bool canCut)
    {
        Vector2 from = home.WorldPosition;
        var entrances = new List<Entrance>();
        foreach (WayPoint outside in OutsideOf(wreck).Where(IsInOpenWater))
        {
            var doorways = LinksOf(outside).Where(w => w.CurrentHull != null || (w.ConnectedGap != null && IsOutside(w)) || TornDeck.Contains(w))
                .Where(w => w.Submarine == wreck && w.IsTraversable && CanPass(w, character, canCut)).ToList();
            var rooms = FindReachable(doorways, wreck, character, canCut).Keys.Select(w => w.CurrentHull).Where(h => h != null).Distinct().ToList();
            if (rooms.Count > 0) { entrances.Add(new Entrance(outside, rooms, CountOpenDirections(outside.WorldPosition))); }
        }
        return entrances
            .OrderByDescending(e => e.OpenDirections >= EnoughOpenDirections)
            .ThenByDescending(e => Parking.HasClearPath(from, e.Outside.WorldPosition))
            .ThenByDescending(e => e.Rooms.Count >= EnoughRooms)
            .ThenBy(e => Vector2.DistanceSquared(from, e.Outside.WorldPosition))
            .ToList();
    }

    /// <summary>Places around the wreck with plenty of room, nearest first.</summary>
    public static IEnumerable<WayPoint> FindOpenWater(Submarine wreck, Vector2 near) =>
        OutsideOf(wreck).Where(w => IsInOpenWater(w) && CountOpenDirections(w.WorldPosition) >= EnoughOpenDirections)
            .OrderBy(w => Vector2.DistanceSquared(near, w.WorldPosition));

    private const int Directions = 8;
    private const int EnoughOpenDirections = 6;
    private const int EnoughRooms = 4;
    private const float RoomNeeded = 400;

    // In how many of the directions around this position there's no rock nearby.
    public static bool IsTight(WayPoint w) => CountOpenDirections(w.WorldPosition) < EnoughOpenDirections;

    private static int CountOpenDirections(Vector2 position) => Enumerable.Range(0, Directions).Count(i =>
    {
        float angle = MathHelper.TwoPi * i / Directions;
        return Parking.HasClearPath(position, position + new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * RoomNeeded);
    });

    // Connections that go through rock or a wall are marked as obstructed.
    public static IEnumerable<WayPoint> LinksOf(WayPoint w) => w.linkedTo.OfType<WayPoint>().Where(next => !w.ObstructedConnections.Contains(next));

    // Waypoints in doorways between two rooms aren't in any room, but they're not outside.
    private static bool IsOutside(WayPoint w) => w.CurrentHull == null && w.ConnectedGap is not { IsRoomToRoom: true };

    // Waypoints in doorways aren't in any room either, but a bot standing inside, in front of the closed door, is already close enough to them.
    public static bool IsInOpenWater(WayPoint w) => HasNoRoom(w) && !TornDeck.Contains(w);

    /// <summary>Whether it's not in a room or doorway, so to the game, it's outside.</summary>
    public static bool HasNoRoom(WayPoint w) => w.CurrentHull == null && w.ConnectedGap == null && FindUnlinkedGap(w) == null;

    // Some wrecks have waypoints in the middle of a hatch that aren't connected to it.
    private static Gap FindUnlinkedGap(WayPoint w) => w.ConnectedGap != null ? null :
        Gap.GapList.FirstOrDefault(g => g.Submarine == w.Submarine && Submarine.RectContains(g.WorldRect, w.WorldPosition));

    // Bots only open the doors that their waypoints are connected to.
    private static bool CanPass(WayPoint w, Character character, bool canCut)
    {
        Door door = FindDoor(w);
        return door == null || !IsShut(w, door, character) || (canCut && CanBeCut(door));
    }

    private static Door FindDoor(WayPoint w) => w.ConnectedGap != null ? w.ConnectedDoor : FindUnlinkedGap(w)?.ConnectedDoor;

    private static bool IsShut(WayPoint w, Door door, Character character) => w.ConnectedGap != null ? !CanOpen(door, character) : !door.CanBeTraversed;

    private static bool CanBeCut(Door door) =>
        door.Item.Prefab.DamagedByRepairTools && !door.Item.Indestructible && !door.Item.InvulnerableToDamage && !Uncuttable.Contains(door);

    /// <summary>Doors that somebody has tried to cut open for a long time, without success.</summary>
    public static readonly HashSet<Door> Uncuttable = new();

    /// <summary>
    /// The way from a waypoint outside (or if that's null, from where the character is) to a room, or null if there isn't one.
    /// If a door on the way has to be cut open, only goes up to that one.
    /// </summary>
    public static Way FindWay(Submarine wreck, Hull room, Character character, WayPoint outside, bool canCut)
    {
        if (outside != null) { return FindWay(new List<WayPoint> { outside }, wreck, room, character, canCut); }
        var start = StartingPoints(wreck, character);
        if (start.Count > 0) { return FindWay(start, wreck, room, character, canCut); }
        return FindWayFromNearby(wreck, room, character, canCut, onlyInSight: false);
    }

    /// <summary>
    /// For someone in a doorway, or in some corner between the rooms. The nearest waypoint can be on the wrong side, so this tries the others too.
    /// </summary>
    public static Way FindWayFromNearby(Submarine wreck, Hull room, Character character, bool canCut, bool onlyInSight)
    {
        return WayPoint.WayPointList.Where(w => w.Submarine == wreck && Vector2.Distance(w.WorldPosition, character.WorldPosition) < MaxDistanceToStart)
            .Select(w => (w, isInSight: SwimRoute.IsClear(character.WorldPosition, w.WorldPosition)))
            .Where(x => x.isInSight || !onlyInSight)
            .OrderByDescending(x => x.isInSight)
            .ThenBy(x => Vector2.DistanceSquared(x.w.WorldPosition, character.WorldPosition))
            .Select(x => x.w)
            .Select(w => FindWay(new List<WayPoint> { w }, wreck, room, character, canCut))
            .FirstOrDefault(way => way != null);
    }

    private const float MaxDistanceToStart = 600;

    private static Way FindWay(List<WayPoint> start, Submarine wreck, Hull room, Character character, bool canCut)
    {
        var cameFrom = FindReachable(start, wreck, character, canCut);
        WayPoint end = cameFrom.Keys.FirstOrDefault(w => w.CurrentHull == room);
        if (end == null) { return null; }
        var path = PathTo(end, cameFrom).Reverse().ToList();
        for (int i = 0; i < path.Count; i++)
        {
            if (FindDoor(path[i]) is { } door && IsShut(path[i], door, character)) { return new Way(door, path[Math.Max(i - 1, 0)], path.Take(Math.Max(i, 1)).ToList()); }
        }
        return new Way(null, end, path);
    }

    /// <summary>From where the character is to the water outside, or null if there's no way out. Prefers the way they came in.</summary>
    public static List<WayPoint> FindPathOut(Submarine wreck, Character character, WayPoint preferred)
    {
        var cameFrom = FindReachable(StartingPoints(wreck, character), wreck, character, canCut: false);
        WayPoint end = preferred != null && cameFrom.ContainsKey(preferred) ? preferred : cameFrom.Keys.FirstOrDefault(IsInOpenWater);
        return end == null ? null : PathTo(end, cameFrom).Reverse().ToList();
    }

    // The waypoints in the room where the character is.
    private static List<WayPoint> StartingPoints(Submarine sub, Character character)
    {
        // The game can take a while to notice that someone's left a room, so check for this first.
        if (TornDeck.IsIn(sub, character.WorldPosition)) { return new List<WayPoint> { TornDeck.FindNearest(sub, character.WorldPosition) }; }
        return WayPoint.WayPointList.Where(w => w.Submarine == sub && w.CurrentHull != null && w.CurrentHull == character.CurrentHull).ToList();
    }

    // Goes backwards, from the given waypoint to where the search started.
    private static IEnumerable<WayPoint> PathTo(WayPoint end, Dictionary<WayPoint, WayPoint> cameFrom)
    {
        for (WayPoint w = end; w != null; w = cameFrom[w]) { yield return w; }
    }

    // Returns every waypoint that can be reached, nearest first, and the one before it on the way there.
    private static Dictionary<WayPoint, WayPoint> FindReachable(IEnumerable<WayPoint> start, Submarine sub, Character character, bool canCut)
    {
        var found = new List<WayPoint>(start);
        var cameFrom = found.ToDictionary(w => w, _ => (WayPoint)null);
        for (int i = 0; i < found.Count; i++)
        {
            WayPoint current = found[i];
            if (cameFrom[current] != null && IsInOpenWater(current)) { continue; }
            foreach (WayPoint next in LinksOf(current))
            {
                if (next.Submarine != sub || !next.IsTraversable || cameFrom.ContainsKey(next) || !CanPass(next, character, canCut)) { continue; }
                cameFrom.Add(next, current);
                found.Add(next);
            }
        }
        return cameFrom;
    }

    private static bool CanOpen(Door door, Character character) =>
        door == null || door.CanBeTraversed || (!door.IsStuck && !door.IsJammed && ((HumanAIController)character.AIController).PathSteering.CanAccessDoor(door));
}
