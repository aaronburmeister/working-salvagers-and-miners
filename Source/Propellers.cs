using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace WorkingSalvagersAndMiners;

/// <summary>Keeps swimmers away from the propellers of subs. They can start turning at any time.</summary>
public static class Propellers
{
    /// <param name="Outward">Away from the sub. That's the side where there's room to go around it.</param>
    public readonly record struct Hazard(Vector2 Center, Vector2 Outward, float Radius);

    private const float Margin = 250;
    private const float MaxDistance = 3000;
    // How far around the circle to aim, and how far out. If there's a fin in the way, another one may still work.
    private static readonly (float angle, float distance)[] Options =
        { (0.8f, 1.2f), (0.4f, 1.2f), (0.8f, 1.6f), (0.4f, 1.6f), (1.2f, 1.6f), (0, 1.6f), (1.2f, 2.2f), (0.6f, 2.2f), (0, 2.2f) };

    public static List<Engine> FindEngines() => Item.ItemList.Where(i => i.Submarine is { Info: not { IsWreck: true } })
        .Select(i => i.GetComponent<Engine>()).Where(e => e is { DisablePropellerDamage: false } && DamageOf(e) != null).ToList();

    public static IEnumerable<Hazard> Near(Vector2 position, List<Engine> engines)
    {
        foreach (Engine engine in engines)
        {
            if (engine.Item.Removed || engine.Item.Submarine is not { } sub || Vector2.Distance(engine.Item.WorldPosition, position) > MaxDistance) { continue; }
            Vector2 center = engine.Item.WorldPosition + (Vector2)GetRotatedVector.Invoke(engine, new object[] { engine.PropellerPos, false }) * engine.Item.Scale;
            Vector2 outward = center - engine.Item.WorldPosition;
            outward = outward.LengthSquared() > 1 ? Vector2.Normalize(outward) : new Vector2(MathF.Sign(center.X - sub.WorldPosition.X), 0);
            yield return new Hazard(center, outward, DamageOf(engine).DamageRange * engine.Item.Scale + Margin);
        }
    }

    /// <summary>Where to swim to right now, to get to the target without passing too close, or null if there's no way.</summary>
    public static Vector2? GoAround(Vector2 position, Vector2 target, Hazard hazard, Func<Vector2, bool> isClear)
    {
        if (!IsInTheWay(position, target, hazard) && isClear(target)) { return target; }
        foreach (var (angle, distance) in Options)
        {
            Vector2 place = PlaceAround(position, target, hazard, angle, distance);
            if (Vector2.Distance(place, position) > MinStep && isClear(place)) { return place; }
        }
        return null;
    }

    private const float MinStep = 60;

    private static Vector2 PlaceAround(Vector2 position, Vector2 target, Hazard hazard, float lookAhead, float distance)
    {
        Vector2 offset = position - hazard.Center;
        // Go around in a circle, on the side that's away from the hull.
        float angle = AngleTo(offset, hazard.Outward), targetAngle = AngleTo(target - hazard.Center, hazard.Outward);
        float step = MathF.Sign(targetAngle - angle) * lookAhead;
        // Already behind the sub and too close? Then just get away from it.
        float next = offset.Length() < hazard.Radius * 0.8f ? angle : angle + step;
        Vector2 side = new(-hazard.Outward.Y, hazard.Outward.X);
        // Cutting the corner between two points on a circle brings them closer to the middle, so aim a bit further out.
        return hazard.Center + (hazard.Outward * MathF.Cos(next) + side * MathF.Sin(next)) * hazard.Radius * distance;
    }

    public static bool IsInTheWay(Vector2 position, Vector2 target, Hazard hazard)
    {
        Vector2 way = target - position;
        float along = way.LengthSquared() < 1 ? 0 : MathHelper.Clamp(Vector2.Dot(hazard.Center - position, way) / way.LengthSquared(), 0, 1);
        // Getting away from it is always fine.
        return along > 0 && Vector2.Distance(position + way * along, hazard.Center) < hazard.Radius;
    }

    // From -pi to pi, where 0 is straight out from the sub, and the hull is on the other side.
    private static float AngleTo(Vector2 offset, Vector2 outward) =>
        MathF.Atan2(-outward.Y * offset.X + outward.X * offset.Y, Vector2.Dot(offset, outward));

    private static readonly AccessTools.FieldRef<Engine, Attack> DamageOf = AccessTools.FieldRefAccess<Engine, Attack>("propellerDamage");
    private static readonly System.Reflection.MethodInfo GetRotatedVector = AccessTools.DeclaredMethod(typeof(Engine), "GetRotatedVector");
}
