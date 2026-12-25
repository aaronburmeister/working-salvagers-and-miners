using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;

namespace WorkingSalvagersAndMiners;

/// <summary>
/// Follows a route through a <see cref="TornDeck"/>. The game's own pathfinding goes around in circles there, because
/// it can't decide if someone's inside the wreck or outside.
/// </summary>
public sealed class DeckCrossing
{
    private const float ArrivedDistance = 60;
    private const float MaxPassingDistance = 130;
    private const float MaxDistance = 500;
    private const float DistanceBeyond = 400;
    private const float SnagCheckInterval = 3, SnagDistance = 60, BackOffTime = 0.8f;

    private readonly List<Vector2> route;
    private int next;
    private Vector2 snagPosition;
    private float snagTimer, backOffTimer;
    private Vector2 backOffDirection;

    /// <summary>What it leads to: a room, or null for the water outside.</summary>
    public object Goal { get; }

    /// <param name="route">World positions, starting near the diver.</param>
    public DeckCrossing(object goal, IEnumerable<Vector2> route, Vector2 position)
    {
        Goal = goal;
        this.route = route.ToList();
        // The last point can be right in a doorway. So keep going in the same direction, to get all the way into the room, or clear of the hull.
        if (this.route.Count > 1)
        {
            Vector2 direction = this.route[^1] - this.route[^2];
            if (direction.LengthSquared() > 1) { this.route.Add(this.route[^1] + Vector2.Normalize(direction) * DistanceBeyond); }
        }
        snagPosition = position;
    }

    /// <summary>Whether they've been chased away from the route, so they need a new one.</summary>
    public bool IsLost(Vector2 position) => next < route.Count && Vector2.Distance(route[next], position) > MaxDistance;

    /// <summary>The direction to swim in, or zero at the end.</summary>
    public Vector2 GetDirection(Vector2 position, float deltaTime, Func<Vector2> randomDirection)
    {
        while (next < route.Count && HasReached(position)) { next++; }
        if (next >= route.Count) { return Vector2.Zero; }

        snagTimer += deltaTime;
        if (snagTimer > SnagCheckInterval)
        {
            if (Vector2.Distance(snagPosition, position) < SnagDistance)
            {
                backOffTimer = BackOffTime;
                backOffDirection = randomDirection();
            }
            snagTimer = 0;
            snagPosition = position;
        }
        if (backOffTimer > 0)
        {
            backOffTimer -= deltaTime;
            return backOffDirection * 100;
        }
        return route[next] - position;
    }

    private bool HasReached(Vector2 position)
    {
        Vector2 target = route[next];
        float distance = Vector2.Distance(target, position);
        if (distance < ArrivedDistance) { return true; }
        // Don't turn back for a place that they've already passed.
        return distance < MaxPassingDistance && next + 1 < route.Count && Vector2.Dot(route[next + 1] - target, position - target) > 0 && IsNearLeg(position);
    }

    private bool IsNearLeg(Vector2 position)
    {
        Vector2 from = route[next], leg = route[next + 1] - from;
        float length = leg.Length();
        if (length < 1) { return true; }
        leg /= length;
        Vector2 offset = position - from;
        return MathF.Abs(offset.X * leg.Y - offset.Y * leg.X) < ArrivedDistance;
    }
}
