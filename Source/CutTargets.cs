using System;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;
using Voronoi2;

namespace SalvagersFindWrecks;

/// <summary>Something that can be cut with a plasma cutter.</summary>
public abstract record CutTarget
{
    public abstract bool IsDone { get; }
    public abstract Vector2 Position { get; }
    /// <summary>The nearest part of it, to aim at.</summary>
    public abstract Vector2 AimPoint(Vector2 from);
    /// <summary>How far someone is from it, given the vector to the point they're aiming at.</summary>
    public virtual float Distance(Vector2 toTarget) => toTarget.Length();
    /// <summary>The direction that leads away from it.</summary>
    public virtual Vector2 Away(Vector2 fromTarget) => fromTarget.LengthSquared() > 1 ? Vector2.Normalize(fromTarget) : Vector2.UnitY;
    /// <summary>Called when it takes way too long.</summary>
    public abstract void GiveUp();
}

/// <summary>A door or hatch in a wreck.</summary>
public sealed record DoorTarget(Door Door) : CutTarget
{
    public override bool IsDone => Door.CanBeTraversed;
    public override Vector2 Position => Door.Item.WorldPosition;

    public override Vector2 AimPoint(Vector2 from)
    {
        Rectangle rect = Door.Item.WorldRect;
        const float margin = 20;
        return Door.IsHorizontal
            ? new Vector2(Clamp(from.X, rect.X + margin, rect.Right - margin), Door.Item.WorldPosition.Y)
            : new Vector2(Door.Item.WorldPosition.X, Clamp(from.Y, rect.Y - rect.Height + margin, rect.Y - margin));
    }

    // Only look at how far they are from the plane of the door, because they might be floating in a corner.
    public override float Distance(Vector2 toTarget) => Door.IsHorizontal ? MathF.Abs(toTarget.Y) : MathF.Abs(toTarget.X);

    // Straight away from the door.
    public override Vector2 Away(Vector2 fromTarget) =>
        Door.IsHorizontal ? new Vector2(0, fromTarget.Y >= 0 ? 1 : -1) : new Vector2(fromTarget.X >= 0 ? 1 : -1, 0);

    public override void GiveUp() => Routes.Uncuttable.Add(Door);

    private static float Clamp(float value, float min, float max) => min > max ? (min + max) / 2 : MathHelper.Clamp(value, min, max);
}

/// <summary>A chunk of ice that blocks a cave.</summary>
public sealed record IceTarget(DestructibleLevelWall Ice, CaveMap Map) : CutTarget
{
    public override bool IsDone => Ice.Destroyed;
    public override Vector2 Position => Ice.Cells.Count > 0 ? Ice.Cells[0].Center : Ice.WorldPosition;

    public override Vector2 AimPoint(Vector2 from)
    {
        Vector2 nearest = Position;
        foreach (VoronoiCell cell in Ice.Cells)
        {
            foreach (GraphEdge edge in cell.Edges)
            {
                Vector2 point = NearestOnLine(from, edge.Point1 + cell.Translation, edge.Point2 + cell.Translation);
                if (Vector2.DistanceSquared(point, from) < Vector2.DistanceSquared(nearest, from)) { nearest = point; }
            }
        }
        return nearest;
    }

    // It's faster to go around, or do without, than to keep trying.
    public override void GiveUp() => Map.Uncuttable.Add(Ice);

    private static Vector2 NearestOnLine(Vector2 p, Vector2 a, Vector2 b)
    {
        Vector2 line = b - a;
        float length = line.LengthSquared();
        return length < 1 ? a : a + line * MathHelper.Clamp(Vector2.Dot(p - a, line) / length, 0, 1);
    }
}

/// <summary>A piece of ore that's stuck to a cave wall.</summary>
public sealed record OreTarget(Item Ore, Vein Vein) : CutTarget
{
    public override bool IsDone => !Vein.IsAttached(Ore);
    public override Vector2 Position => Ore.WorldPosition;
    public override Vector2 AimPoint(Vector2 from) => Ore.WorldPosition;
    public override Vector2 Away(Vector2 fromTarget) => Vein.Normal;
    public override void GiveUp() => Vein.Skip(Ore);
}
