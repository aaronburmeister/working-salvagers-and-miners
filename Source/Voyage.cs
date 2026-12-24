using System;
using System.Linq;
using System.Runtime.CompilerServices;
using Barotrauma;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace SalvagersFindWrecks;

/// <summary>Where the salvagers start, and when they switch from traveling to parking.</summary>
public static class Voyage
{
    // Same distance the game keeps transports from the level start.
    private const float MinDistFromLevelStart = 12000;
    private const float MinDistFromOtherSubs = 3000;
    private const float DistFromExit = 5000;

    // A wreck that's only slightly behind them, or right below, still counts as one they're heading to.
    private const float BehindMargin = 3000;

    // Start parking within this distance, and go back to normal navigation if pushed farther away than the second one.
    private const float ParkDistance = 6000;
    private const float LostSpotDistance = 9000;

    private sealed class Destination
    {
        public Submarine Wreck; // null if they're traveling on instead of heading to a wreck
        public Vector2 Spot;
        public bool Parked;
        public DiveTeam Divers;
    }

    // Weak keys: entries disappear with the submarine when the level is unloaded.
    private static readonly ConditionalWeakTable<Submarine, Destination> Destinations = new();

    public static void SetParkingSpot(Submarine sub, Submarine wreck, Vector2 spot) =>
        Destinations.AddOrUpdate(sub, new Destination { Wreck = wreck, Spot = spot, Divers = new DiveTeam(sub, wreck) });

    public static void SetTravelingOn(Submarine sub) => Destinations.AddOrUpdate(sub, new Destination());

    public static bool HasDestination(Submarine sub) => sub != null && Destinations.TryGetValue(sub, out _);

    /// <summary>How far along they are, 0-1. This is the same number the campaign map uses to draw the sub's icon.</summary>
    public static float ProgressOf(int worldStepsSinceUnlocked, int timeLimit) =>
        timeLimit <= 0 ? 0.5f : MathHelper.Clamp(worldStepsSinceUnlocked / (float)timeLimit, 0, 1);

    // Which way they travel through the level.
    private static (Vector2 from, Vector2 to) GetJourney(Mission mission)
    {
        Level level = Level.Loaded;
        return mission.Locations[0] == level.EndLocation ?
            (level.EndPosition, level.StartPosition) :
            (level.StartPosition, level.EndPosition);
    }

    public static bool IsBehind(Mission mission, Vector2 start, Vector2 wreck)
    {
        (Vector2 from, Vector2 to) = GetJourney(mission);
        return (wreck.X - start.X) * Math.Sign(to.X - from.X) < -BehindMargin;
    }

    /// <summary>The same place transports go: the main path position closest to the exit, but not right at it.</summary>
    public static Vector2 GetJourneyEnd(Mission mission)
    {
        Vector2 to = GetJourney(mission).to;
        return Level.Loaded.PositionsOfInterest
            .Where(p => p.PositionType == Level.PositionType.MainPath)
            .Select(p => p.Position.ToVector2())
            .Where(p => Vector2.Distance(p, to) > DistFromExit)
            .OrderBy(p => Vector2.Distance(p, to))
            .DefaultIfEmpty(to)
            .First();
    }

    public static bool TryFindStart(Mission mission, Submarine sub, out Vector2 start)
    {
        start = Vector2.Zero;
        Level level = Level.Loaded;
        (Vector2 from, Vector2 to) = GetJourney(mission);
        float targetX = MathHelper.Lerp(from.X, to.X, ProgressOf(mission.WorldStepsSinceUnlocked, mission.Prefab.TimeLimitWorldSteps));

        Rectangle borders = sub.GetDockedBorders();
        Vector2 size = new(borders.Width, borders.Height);
        foreach (var position in level.PositionsOfInterest
            .Where(p => p.PositionType == Level.PositionType.MainPath)
            .OrderBy(p => Math.Abs(p.Position.X - targetX)))
        {
            Vector2 center = position.Position.ToVector2();
            if (Vector2.Distance(center, level.StartPosition) < MinDistFromLevelStart ||
                level.IsCloseToStart(center, Parking.MinDistFromLevelEnds) ||
                level.IsCloseToEnd(center, Parking.MinDistFromLevelEnds) ||
                Parking.OverlapsAnotherSub(sub, center, size, MinDistFromOtherSubs) ||
                !Parking.IsOpenWater(level, center, size))
            {
                continue;
            }
            start = center - Parking.CenterOf(borders);
            return true;
        }
        return false;
    }

    public static bool HasRoute(Vector2 from, Vector2 to)
    {
        var pathFinder = new PathFinder(WayPoint.WayPointList, false);
        SteeringPath path = pathFinder.FindPath(ConvertUnits.ToSimUnits(from), ConvertUnits.ToSimUnits(to));
        return path != null && !path.Unreachable && path.Nodes.Count > 0;
    }

    public static bool ShouldPark(Submarine sub, Vector2 target, out Vector2 spot)
    {
        spot = target;
        // If the target is something else, they're in a fight. Let them.
        if (sub == null || !Destinations.TryGetValue(sub, out Destination destination) || destination.Wreck == null || Vector2.DistanceSquared(target, destination.Spot) > 1) { return false; }

        spot = destination.Spot;
        float distance = Vector2.Distance(sub.WorldPosition, spot);
        if (destination.Parked)
        {
            destination.Parked = distance < LostSpotDistance;
        }
        else if (distance < ParkDistance && IsWayClear(sub, destination))
        {
            destination.Parked = true;
            Plugin.Log("Salvagers have reached the wreck.");
        }
        if (destination.Parked) { destination.Divers.Update(distance); }
        return destination.Parked;
    }

    // "Maintain position" steers in a straight line without avoiding anything, so make sure the whole sub fits through.
    private static bool IsWayClear(Submarine sub, Destination destination)
    {
        if (Vector2.Distance(sub.WorldPosition, destination.Spot) < 100) { return true; }
        Rectangle borders = sub.GetDockedBorders();
        Vector2 offset = Parking.CenterOf(borders);
        Vector2 from = sub.WorldPosition + offset, to = destination.Spot + offset;
        Vector2 halfHeight = new(0, borders.Height / 2f);
        if (!Parking.HasClearPath(from, to) ||
            !Parking.HasClearPath(from + halfHeight, to + halfHeight) ||
            !Parking.HasClearPath(from - halfHeight, to - halfHeight))
        {
            return false;
        }

        Submarine wreck = destination.Wreck;
        Vector2 wreckCenter = wreck.WorldPosition + Parking.CenterOf(wreck.Borders);
        for (int i = 0; i <= 10; i++)
        {
            Vector2 distance = Vector2.Lerp(from, to, i / 10f) - wreckCenter;
            if (Math.Abs(distance.X) < (borders.Width + wreck.Borders.Width) / 2f &&
                Math.Abs(distance.Y) < (borders.Height + wreck.Borders.Height) / 2f)
            {
                return false;
            }
        }
        return true;
    }
}
