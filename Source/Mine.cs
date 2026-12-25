using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Extensions;
using Microsoft.Xna.Framework;

namespace WorkingSalvagersAndMiners;

/// <summary>Everything miners need to know about where they're going: where to park, and the way to the ore.</summary>
/// <param name="Mouth">Where they gather before they go in.</param>
/// <param name="Length">How far it is from the sub to the ore.</param>
/// <param name="Effort">The same, but in how much oxygen it takes: gas counts for more.</param>
/// <param name="Bottom">The lowest place on the way.</param>
public sealed record Mine(Level.Cave Cave, CaveMap Map, Vector2 Spot, Vector2 Mouth, Vein Vein, float Length, float Effort, float Bottom)
{
    private const float MaxDistanceToMouth = 15000;
    private const float MaxLength = 22000; // they have to get back too
    private const int MaxSpotsToTry = 8;
    private const float MinDistanceBetweenSpots = 1000;
    private const float MinDistanceToMouth = 1000;

    /// <summary>Finds a cave, a place to park nearby and a wall to put the ore on.</summary>
    /// <param name="isOnTheWay">Whether they'd still go to a spot, instead of having been there already.</param>
    public static Mine Find(Submarine sub, Vector2? start, bool preferIce, Func<Vector2, bool> isOnTheWay)
    {
        Level level = Level.Loaded;
        var map = CaveMap.Of(level);
        var caves = level.Caves.Where(c => !c.IsAbyssCave).ToList();
        caves.Shuffle(Rand.RandSync.Unsynced);
        // For testing, start with the ones where it's most likely that there's something to cut.
        if (preferIce) { caves = caves.OrderByDescending(c => CountIce(level, c)).ToList(); }
        foreach (Level.Cave cave in caves)
        {
            // The first tunnel starts here.
            if (map.FindOpenPlace(cave.StartPos.ToVector2(), 1200) is not { } mouth) { continue; }
            if (FindSpot(sub, start, map, mouth) is not var (spot, approach) || !isOnTheWay(spot)) { continue; }
            float distance = CaveMap.LengthOf(approach);
            Rectangle area = cave.Area;
            area.Inflate(600, 600);
            var reach = map.Explore(mouth, area);
            Vein vein = Vein.Find(cave, map, reach, MaxLength - distance, preferIce, out var path);
            if (vein == null) { continue; }
            var mine = new Mine(cave, map, spot, FindMeetingPoint(approach), vein, distance + CaveMap.LengthOf(path), CaveMap.EffortOf(approach) + CaveMap.EffortOf(path),
                approach.Concat(path).Min(p => p.Position.Y));
            int danger = approach.Concat(path).Count(p => p.IsDangerous);
            if (danger > 0) { Plugin.Log($"There's no way to avoid all the gas or other dangers in that cave ({danger * CaveMap.Step / 100:0} m of it)."); }
            int ice = path.Select(p => p.Obstacle).OfType<IceChunk>().Distinct().Count(), shards = path.Select(p => p.Obstacle).OfType<Shards>().Distinct().Count();
            if (shards > 0) { Plugin.Log("There are some sharp crystals to clear away."); }
            Plugin.Log($"There's some extra ore in a cave: {vein.Description}, a {mine.Length / 100:0} m swim from where the miners will park" +
                (ice > 0 ? $", behind {ice} {(ice == 1 ? "chunk" : "chunks")} of ice." : "."));
            return mine;
        }
        return null;
    }

    // Near the entrance, but not where there's gas coming out.
    private static Vector2 FindMeetingPoint(List<PathPoint> approach) =>
        approach.LastOrDefault(p => !p.IsDangerous) is { Position: var safe } && safe != Vector2.Zero ? safe : approach[^1].Position;

    private static int CountIce(Level level, Level.Cave cave) =>
        level.ExtraWalls.Count(w => w is DestructibleLevelWall && w.Cells.Any(c => cave.Area.Contains(c.Center)));

    // As close to the cave as the sub fits, without blocking the entrance.
    private static (Vector2 spot, List<PathPoint> path)? FindSpot(Submarine sub, Vector2? start, CaveMap map, Vector2 mouth)
    {
        Rectangle borders = sub.GetDockedBorders();
        Vector2 size = new(borders.Width, borders.Height), offset = Parking.CenterOf(borders);
        Level level = Level.Loaded;
        SeaMap sea = SeaMap.Of(sub);
        var tried = new List<Vector2>();
        (Vector2 spot, List<PathPoint> path)? best = null;
        float bestDistance = float.MaxValue;
        foreach (Vector2 center in sea.FindRoomyPlaces(start + offset)
            .Where(p => Vector2.Distance(p, mouth) < MaxDistanceToMouth && sea.GapTo(p, mouth) > MinDistanceToMouth)
            .OrderBy(p => sea.GapTo(p, mouth)))
        {
            // Something farther away can still be a shorter swim, if there's a wall in between. But not if it's this far.
            if (tried.Count >= MaxSpotsToTry || sea.GapTo(center, mouth) > bestDistance) { break; }
            if (tried.Any(t => Vector2.Distance(t, center) < MinDistanceBetweenSpots) ||
                level.IsCloseToStart(center, Parking.MinDistFromLevelEnds) || level.IsCloseToEnd(center, Parking.MinDistFromLevelEnds) ||
                !Parking.IsOpenWater(level, center, size) || Parking.OverlapsAnotherSub(sub, center, size, 600))
            {
                continue;
            }
            tried.Add(center);
            if (map.FindPath(center, mouth, maxLength: MaxDistanceToMouth * 1.5f) is not { } path) { continue; }
            float distance = CaveMap.LengthOf(path);
            if (distance < bestDistance) { (best, bestDistance) = ((center - offset, path), distance); }
        }
        return best;
    }
}
