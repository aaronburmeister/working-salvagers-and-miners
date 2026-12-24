using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace SalvagersFindWrecks;

/// <summary>Follows the way through a cave, step by step.</summary>
public sealed class CaveSwimmer
{
    private const float Reached = 50;
    private const float LookInterval = 0.3f;
    private const int MaxLookAhead = 25;
    private const float IceReach = 230;
    private const float SnagCheckInterval = 3;
    private const float SnagDistance = 60;
    private const float BackOffTime = 1;
    private const float MaxTimeOffTrack = 4;
    private const float MaxGoalMovement = 200;

    private readonly CaveMap map;
    private readonly Submarine sub;
    private List<PathPoint> path;
    private int index;
    private Vector2 goal, snagPosition, backOffDirection;
    private float lookTimer, snagTimer, backOffTimer, offTrackTimer;

    /// <summary>The ice that they've run into, if any.</summary>
    public DestructibleLevelWall Ice { get; private set; }

    /// <summary>Whether there's no way to get there at all.</summary>
    public bool IsStranded { get; private set; }

    public CaveSwimmer(CaveMap map, Submarine sub) => (this.map, this.sub) = (map, sub);

    public void Reset()
    {
        path = null;
        Ice = null;
        IsStranded = false;
    }

    /// <summary>The direction to swim in now. Zero if there's ice in the way, or there's no way.</summary>
    public Vector2 GetDirection(Vector2 position, Vector2 to, float deltaTime, Func<Vector2, bool> isGoal = null)
    {
        if (path == null || Vector2.Distance(goal, to) > MaxGoalMovement) { Plan(position, to, isGoal); }
        if (path == null) { IsStranded = true; return Vector2.Zero; }
        if (Ice is { Destroyed: true }) { Ice = null; }

        snagTimer += deltaTime;
        if (snagTimer > SnagCheckInterval)
        {
            if (Ice == null && Vector2.Distance(snagPosition, position) < SnagDistance)
            {
                map.ReportTrouble(path[index].Position);
                Plan(position, to, isGoal);
                backOffTimer = BackOffTime;
                backOffDirection = Rand.Vector(1);
                if (path == null) { IsStranded = true; return Vector2.Zero; }
            }
            snagTimer = 0;
            snagPosition = position;
        }
        if (backOffTimer > 0)
        {
            backOffTimer -= deltaTime;
            return backOffDirection;
        }

        lookTimer -= deltaTime;
        if (lookTimer <= 0)
        {
            lookTimer = LookInterval;
            LookAhead(position);
            if (offTrackTimer > MaxTimeOffTrack)
            {
                Plan(position, to, isGoal);
                if (path == null) { IsStranded = true; return Vector2.Zero; }
            }
        }
        while (index < path.Count - 1 && Vector2.Distance(position, path[index].Position) < Reached && !IsIce(path[index + 1])) { index++; }
        if (Ice != null) { return Vector2.Zero; }
        Vector2 direction = path[index].Position - position;
        return direction.LengthSquared() > 1 ? Vector2.Normalize(direction) : Vector2.Zero;
    }

    private void Plan(Vector2 position, Vector2 to, Func<Vector2, bool> isGoal)
    {
        goal = to;
        path = map.FindPath(position, to, sub, isGoal);
        index = 0;
        Ice = null;
        lookTimer = offTrackTimer = snagTimer = 0;
        snagPosition = position;
    }

    private static bool IsIce(PathPoint point) => point.Ice is { Destroyed: false };

    // Take the shortest way: swim straight to the farthest point that's in sight.
    private void LookAhead(Vector2 position)
    {
        int last = Math.Min(index + MaxLookAhead, path.Count - 1), farthest = -1;
        for (int i = index; i <= last && !IsIce(path[i]); i++)
        {
            if (SwimRoute.IsClear(position, path[i].Position) && map.IsSafeShortcut(position, path, index, i)) { farthest = i; }
        }
        if (farthest >= 0) { index = farthest; }
        offTrackTimer = farthest >= 0 ? 0 : offTrackTimer + LookInterval;

        PathPoint ahead = path[Math.Min(index + 1, path.Count - 1)];
        PathPoint blocked = IsIce(path[index]) ? path[index] : ahead;
        Ice = IsIce(blocked) && Vector2.Distance(position, blocked.Position) < IceReach ? blocked.Ice : null;
    }
}
