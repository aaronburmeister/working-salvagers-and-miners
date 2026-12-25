using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace WorkingSalvagersAndMiners;

/// <summary>
/// Steers a sub along a route on its <see cref="SeaMap"/>, by telling the helm to go to a point a bit further ahead all the time.
/// </summary>
public sealed class Navigator
{
    private const float ThinkInterval = 0.3f;
    private const float LookAhead = 5000;
    private const float Reached = 500;
    private const float Arrived = 400;
    private const float MaxPause = 5; // since the last update, for example because of a fight
    private const float MaxTimeOffRoute = 8;
    private const float RefreshInterval = 5;
    private const float StuckCheckInterval = 14;
    private const float StuckDistance = 250;
    private const float BackOffTime = 9;
    private const float BackOffDistance = 2500;
    private const int MaxTimesStuck = 5;
    private const float ProgressDistance = 4000; // after this much they're not considered stuck anymore
    private const float TimeOnAutopilot = 45;
    private const float ShootingDistance = 400, WaitingDistance = 1200; // between the hull and the spike
    private const float MaxShootingTime = 120;
    private const float MaxWaitForSub = 20;

    private readonly SeaMap map;
    private readonly Func<double> now;
    private readonly string name;
    private readonly List<Vector2> trail = new(); // where they've been
    private List<SeaPoint> path;
    private Vector2 goal, aim, stuckPosition, lastTroublePosition;
    private int index, timesStuck;
    private double lastUpdate = double.MinValue, thinkTime, refreshTime, stuckTime, backOffEnd, offRouteSince, autopilotEnd, shootingSince;
    private bool isRetreating, isWaiting;

    /// <summary>A spike that has to go, because there's no good way around it.</summary>
    public LevelWall SpikeInTheWay { get; private set; }

    public Navigator(SeaMap map, string name, Func<double> now) => (this.map, this.name, this.now) = (map, name, now);

    /// <summary>Where to steer to right now. Null if it's better to leave it to the game's autopilot.</summary>
    /// <param name="position">The center of the sub.</param>
    public Vector2? Update(Vector2 position, Vector2 to)
    {
        double time = now();
        if (time < autopilotEnd) { lastUpdate = time; return null; }
        if (time > lastUpdate + MaxPause || Vector2.Distance(goal, to) > 1) { path = null; }
        lastUpdate = time;
        if (path != null && time < thinkTime) { return aim; }
        thinkTime = time + ThinkInterval;

        if (time > refreshTime)
        {
            refreshTime = time + RefreshInterval;
            map.Refresh();
        }
        if (path == null)
        {
            Plan(position, to);
            if (path == null)
            {
                Plugin.Log($"{name} can't find a route, so they're leaving it to the autopilot.");
                autopilotEnd = time + TimeOnAutopilot;
                return null;
            }
        }
        if (trail.Count == 0 || Vector2.Distance(trail[^1], position) > 400)
        {
            trail.Add(position);
            if (trail.Count > 20) { trail.RemoveAt(0); }
        }

        CheckIfStuck(position, to, time);
        if (path == null) { return null; }
        if (time < backOffEnd) { return aim; }
        aim = Follow(position, time);
        return aim;
    }

    private void Plan(Vector2 position, Vector2 to)
    {
        goal = to;
        map.Refresh();
        path = map.FindPath(position, to);
        index = 0;
        stuckTime = offRouteSince = now();
        stuckPosition = position;
        isWaiting = false;
        SpikeInTheWay = null;
    }

    private Vector2 Follow(Vector2 position, double time)
    {
        // Take the shortest way: the farthest point that they can go to in a straight line.
        int farthest = -1;
        for (int i = index; i < path.Count && !path[i].IsBlocked && Vector2.Distance(position, path[i].Position) < LookAhead; i++)
        {
            if (map.IsClear(position, path[i].Position)) { farthest = i; }
        }
        if (farthest >= 0)
        {
            index = farthest;
            offRouteSince = time;
        }
        else if (time > offRouteSince + MaxTimeOffRoute && !isWaiting)
        {
            // Pushed away, or something has changed.
            Plan(position, goal);
            return path?[0].Position ?? position;
        }
        while (index < path.Count - 1 && !path[index + 1].IsBlocked && Vector2.Distance(position, path[index].Position) < Reached) { index++; }

        if (index < path.Count - 1 && path[index + 1].IsBlocked && Vector2.Distance(position, path[index].Position) < Reached * 2) { return Wait(position, time); }
        isWaiting = false;
        SpikeInTheWay = null;
        return path[index].Position;
    }

    // There's a spike or another sub in the way.
    private Vector2 Wait(Vector2 position, double time)
    {
        if (!map.IsObstructed(path[index + 1].Position))
        {
            // It's gone.
            Plan(position, goal);
            return path?[0].Position ?? position;
        }
        if (!isWaiting)
        {
            isWaiting = true;
            shootingSince = time;
            Vector2 blocked = path[index + 1].Position;
            SpikeInTheWay = SeaMap.Spikes.Where(s => DistanceTo(s, blocked) < 5000).OrderBy(s => DistanceTo(s, blocked)).FirstOrDefault();
            Plugin.Log(SpikeInTheWay != null ? $"{name} have an ice spike in their way, and are going to shoot it." : $"{name} are waiting for another sub to get out of the way.");
        }
        if (time > shootingSince + (SpikeInTheWay != null ? MaxShootingTime : MaxWaitForSub))
        {
            if (SpikeInTheWay != null) { Plugin.Log($"{name} couldn't get rid of the ice spike."); }
            autopilotEnd = time + TimeOnAutopilot;
            isWaiting = false;
            SpikeInTheWay = null;
            return position;
        }
        if (SpikeInTheWay == null) { return path[index].Position; }
        // Gunners only shoot at spikes that the sub is moving towards. So creep up on it, and move back when it gets too close.
        Vector2 toSpike = PointOn(SpikeInTheWay, position) - position;
        float gap = map.GapTo(position, position + toSpike);
        if (gap < ShootingDistance) { isRetreating = true; }
        else if (gap > WaitingDistance) { isRetreating = false; }
        Vector2 direction = toSpike.LengthSquared() > 1 ? Vector2.Normalize(toSpike) : Vector2.UnitX;
        return isRetreating ? path[index].Position - direction * 600 : position + direction * 450;
    }

    private static float DistanceTo(LevelWall spike, Vector2 from) => Vector2.Distance(PointOn(spike, from), from);

    /// <summary>The nearest point of a spike.</summary>
    public static Vector2 PointOn(LevelWall spike, Vector2 from) => spike.Cells
        .SelectMany(c => c.Edges.Select(e => MathUtils.GetClosestPointOnLineSegment(e.Point1 + c.Translation, e.Point2 + c.Translation, from)))
        .OrderBy(p => Vector2.DistanceSquared(p, from)).First();

    private void CheckIfStuck(Vector2 position, Vector2 to, double time)
    {
        if (time < backOffEnd || isWaiting || Vector2.Distance(position, path[^1].Position) < Arrived)
        {
            stuckTime = time;
            stuckPosition = position;
            return;
        }
        if (time < stuckTime + StuckCheckInterval) { return; }
        bool isStuck = Vector2.Distance(position, stuckPosition) < StuckDistance;
        stuckTime = time;
        stuckPosition = position;
        if (!isStuck)
        {
            if (Vector2.Distance(position, lastTroublePosition) > ProgressDistance) { timesStuck = 0; }
            return;
        }
        timesStuck++;
        lastTroublePosition = position;
        if (timesStuck > MaxTimesStuck)
        {
            Plugin.Log($"{name} keep getting stuck, so they're leaving it to the autopilot for a while.");
            timesStuck = 0;
            autopilotEnd = time + TimeOnAutopilot;
            path = null;
            return;
        }
        Plugin.Log($"{name} are stuck, so they're backing off to try another way.");
        // Mark the spot in front of them, not where they are.
        Vector2 ahead = path[index].Position - position;
        map.ReportTrouble(position + (ahead.LengthSquared() > 1 ? Vector2.Normalize(ahead) * Math.Min(1200, ahead.Length()) : Vector2.Zero));
        // Back to where they came from.
        aim = trail.LastOrDefault(t => Vector2.Distance(t, position) > BackOffDistance / 2);
        if (aim == Vector2.Zero) { aim = position - (ahead.LengthSquared() > 1 ? Vector2.Normalize(ahead) : Vector2.UnitX) * BackOffDistance; }
        Vector2 back = aim;
        Plan(position, to);
        aim = back;
        backOffEnd = time + BackOffTime;
    }
}
