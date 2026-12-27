using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Barotrauma;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace WorkingSalvagersAndMiners;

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
    private const float NearSpot = 1000;

    private sealed class Destination
    {
        public Submarine Wreck; // null if they're not going to one
        public Action Stock; // for those who have been there already, and are traveling on
        public Vector2 Spot;
        public bool Parked, HasArrived;
        public DiveTeam Divers;
        public Vector2 JourneyEnd;
        public ShipCommandManager Commander;
        public bool Leaving;
        public bool HasStocked;
        // Places to pass on the way around the wreck.
        public readonly Queue<Vector2> Detour = new();
        public double DetourEndTime;
        public Navigator Navigator;
        public bool HasFailedToNavigate;
    }

    // Weak keys: entries disappear with the submarine when the level is unloaded.
    private static readonly ConditionalWeakTable<Submarine, Destination> Destinations = new();

    public static void SetParkingSpot(Submarine sub, Submarine wreck, Vector2 spot, Vector2 journeyEnd) =>
        Destinations.AddOrUpdate(sub, new Destination { Wreck = wreck, Spot = spot, Divers = new SalvageTeam(sub, wreck), JourneyEnd = journeyEnd });

    public static void SetParkingSpot(Submarine sub, Mine mine, Vector2 journeyEnd) =>
        Destinations.AddOrUpdate(sub, new Destination { Spot = mine.Spot, Divers = new MiningTeam(sub, mine), JourneyEnd = journeyEnd });

    /// <param name="stock">Puts what they found on board.</param>
    public static void SetTravelingOn(Submarine sub, Vector2 journeyEnd, Action stock) =>
        Destinations.AddOrUpdate(sub, new Destination { JourneyEnd = journeyEnd, Stock = stock });

    public static bool HasDestination(Submarine sub) => sub != null && Destinations.TryGetValue(sub, out _);

    public static void SetCommander(Submarine sub, ShipCommandManager commander)
    {
        if (Destinations.TryGetValue(sub, out Destination destination)) { destination.Commander = commander; }
    }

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

    /// <summary>Whether the sub can get there.</summary>
    public static bool HasRoute(Submarine sub, Vector2 from, Vector2 to)
    {
        Vector2 offset = Parking.CenterOf(sub.GetDockedBorders());
        if (SeaMap.Of(sub).FindPath(from + offset, to + offset) != null) { return true; }
        // The autopilot may still manage.
        SteeringPath path = new PathFinder(WayPoint.WayPointList, false).FindPath(ConvertUnits.ToSimUnits(from), ConvertUnits.ToSimUnits(to));
        return path != null && !path.Unreachable && path.Nodes.Count > 0;
    }

    /// <summary>The spike that the sub's gunners should shoot at, if any.</summary>
    public static LevelWall GetSpikeInTheWay(Submarine sub) =>
        sub != null && Destinations.TryGetValue(sub, out Destination destination) ? destination.Navigator?.SpikeInTheWay : null;

    // The game's autopilot is afraid of ice spikes, avoids side paths, and doesn't know how big the sub is. So steer for it.
    private static bool Navigate(Submarine sub, Destination destination, Vector2 target, out Vector2 place)
    {
        place = target;
        if (destination.HasFailedToNavigate) { return false; }
        Vector2 offset = Parking.CenterOf(sub.GetDockedBorders());
        try
        {
            destination.Navigator ??= new Navigator(SeaMap.Of(sub), destination.Divers?.Name ?? "Travelers", () => Timing.TotalTime);
            if (destination.Navigator.Update(sub.WorldPosition + offset, target + offset) is not { } center) { return false; }
            place = center - offset;
            return true;
        }
        catch (Exception e)
        {
            Plugin.LogError("Couldn't steer the sub, so it's up to the autopilot now", e);
            destination.HasFailedToNavigate = true;
            return false;
        }
    }

    /// <summary>Where the sub should go now, on its way to a target. False if that's up to the game's autopilot.</summary>
    public static bool TrySteer(Submarine sub, Vector2 target, out Vector2 spot)
    {
        spot = target;
        // If the target is something else, they're in a fight. Let them.
        if (sub == null || !Destinations.TryGetValue(sub, out Destination destination)) { return false; }
        if (!HasPlaceToGo(destination) || destination.Leaving)
        {
            return Vector2.DistanceSquared(target, destination.JourneyEnd) <= 1 && (Navigate(sub, destination, target, out spot) || IsPassingWreck(sub, target, destination, out spot));
        }
        if (Vector2.DistanceSquared(target, destination.Spot) > 1) { return false; }

        spot = destination.Spot;
        destination.Divers.Prepare();
        float distance = Vector2.Distance(sub.WorldPosition, spot);
        if (destination.Parked)
        {
            // Pushed away? Then find the way back, instead of going straight for it.
            destination.Parked = distance < NearSpot || (distance < LostSpotDistance && CanGoStraight(sub, destination));
        }
        else if (distance < ParkDistance && CanGoStraight(sub, destination))
        {
            destination.Parked = true;
            if (!destination.HasArrived) { Plugin.Log($"{destination.Divers.Name} have reached {destination.Divers.Place}."); }
            destination.HasArrived = true;
        }
        if (destination.HasArrived) { destination.Divers.Update(distance); }
        if (destination.Divers.IsDone) { Leave(sub, destination); }
        return destination.Parked || Navigate(sub, destination, target, out spot);
    }

    /// <summary>What a crew is up to, for the log. Null if they aren't salvagers or miners.</summary>
    public static string Describe(Submarine sub)
    {
        if (sub == null || !Destinations.TryGetValue(sub, out Destination destination)) { return null; }
        string state = destination switch
        {
            { Divers: null } => "The crew had already been to their wreck or cave, and was traveling on",
            { Leaving: true } => $"{destination.Divers.Name} were done and traveling on",
            { HasArrived: false } => $"{destination.Divers.Name} were still on their way to {destination.Divers.Place}, {Vector2.Distance(sub.WorldPosition, destination.Spot) / 100:0} m away",
            _ => $"{destination.Divers.Name} were at {destination.Divers.Place}. {destination.Divers.Describe()}"
        };
        int alive = Character.CharacterList.Count(c => c.IsHuman && !c.IsDead && !c.Removed && c.Submarine == sub);
        return $"{state}. People alive on board: {alive}.";
    }

    private static bool HasPlaceToGo(Destination destination)
    {
        if (destination.Divers != null) { return true; }
        // They've already been there, so they have something to show for it.
        if (!destination.HasStocked)
        {
            destination.HasStocked = true;
            try { destination.Stock(); }
            catch (Exception e) { Plugin.LogError("Couldn't put the salvage on board", e); }
        }
        return false;
    }

    private const float CloseEnough = 500;
    private const float MaxDetourTime = 120;

    // The divers are done, so carry on to where the sub was going in the first place.
    private static void Leave(Submarine sub, Destination destination)
    {
        if (destination.Commander == null) { return; }
        destination.Leaving = true;
        destination.Commander.PatrolPositions.Clear();
        destination.Commander.PatrolPositions.Add(destination.JourneyEnd);
        if (destination.Wreck != null)
        {
            foreach (Vector2 place in Parking.FindWayAround(sub, destination.Wreck, destination.JourneyEnd)) { destination.Detour.Enqueue(place); }
        }
        destination.DetourEndTime = Timing.TotalTimeUnpaused + MaxDetourTime;
        Plugin.Log($"{destination.Divers.Name} are done, and traveling on.");
    }

    // The autopilot doesn't know that there's a wreck in the way, so steer them around that first.
    private static bool IsPassingWreck(Submarine sub, Vector2 target, Destination destination, out Vector2 place)
    {
        place = target;
        if (destination.Detour.Count == 0 || Vector2.DistanceSquared(target, destination.JourneyEnd) > 1) { return false; }
        if (Vector2.Distance(sub.WorldPosition, destination.Detour.Peek()) < CloseEnough) { destination.Detour.Dequeue(); }
        if (Timing.TotalTimeUnpaused > destination.DetourEndTime) { destination.Detour.Clear(); }
        if (destination.Detour.Count == 0) { return false; }
        place = destination.Detour.Peek();
        return true;
    }

    // Whether the whole sub fits through, including the ends.
    private static bool CanGoStraight(Submarine sub, Destination destination)
    {
        Vector2 offset = Parking.CenterOf(sub.GetDockedBorders());
        SeaMap map = SeaMap.Of(sub);
        return map.Fits(destination.Spot + offset) ? map.IsClear(sub.WorldPosition + offset, destination.Spot + offset) : IsWayClear(sub, destination);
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
        if (wreck == null) { return true; }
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
