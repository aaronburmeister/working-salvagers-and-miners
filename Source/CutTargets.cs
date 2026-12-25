using System;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace WorkingSalvagersAndMiners;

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
    /// <summary>How close to get to it, and how close is too close.</summary>
    public virtual float MaxDistance => 150;
    public virtual float MinDistance => 90;
    /// <summary>Whether to wait until somebody's standing guard.</summary>
    public virtual bool NeedsCover => true;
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

/// <summary>Ice or crystals that are in the way in a cave.</summary>
public sealed record ObstacleTarget(Obstacle Obstacle, CaveMap Map) : CutTarget
{
    public override bool IsDone => Obstacle.IsGone;
    public override bool NeedsCover => Obstacle.TakesTime;
    public override Vector2 Position => Obstacle.Position;
    public override Vector2 AimPoint(Vector2 from) => Obstacle.NearestPoint(from);
    // Stay out of reach of anything that bursts when it's touched.
    public override float MaxDistance => Obstacle is Shards ? 180 : base.MaxDistance;
    public override float MinDistance => Obstacle is Shards ? 140 : base.MinDistance;
    // It's faster to go around, or do without, than to keep trying.
    public override void GiveUp() => Map.Uncuttable.Add(Obstacle);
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
