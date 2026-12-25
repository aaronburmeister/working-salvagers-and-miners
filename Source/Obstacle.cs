using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;
using Voronoi2;

namespace WorkingSalvagersAndMiners;

/// <summary>Something in a cave that can be cut out of the way.</summary>
public abstract class Obstacle
{
    public abstract bool IsGone { get; }
    public abstract Vector2 Position { get; }
    /// <summary>Where it might be in the way. Can be a bit too big.</summary>
    public abstract Rectangle Area { get; }
    /// <summary>What it costs to go through it instead of around it, per step on the map.</summary>
    public abstract float Penalty { get; }
    /// <summary>Whether it takes long enough to cut that somebody should stand guard.</summary>
    public abstract bool TakesTime { get; }
    /// <summary>How far to stay away from it, on top of the room that someone needs to swim.</summary>
    public virtual float Margin => 0;
    public abstract string Name { get; }
    public abstract bool Has(Body body);
    public abstract Vector2 NearestPoint(Vector2 from);
    /// <summary>Called when a plasma cutter has been on it for a moment.</summary>
    public virtual void Shatter(Character attacker, float deltaTime) { }
}

/// <summary>A chunk of ice that closes off a tunnel.</summary>
public sealed class IceChunk : Obstacle
{
    private const float MaxHealth = 150; // more than that takes forever

    private readonly DestructibleLevelWall wall;

    private IceChunk(DestructibleLevelWall wall)
    {
        this.wall = wall;
        var corners = wall.Cells.SelectMany(c => c.Edges.SelectMany(e => new[] { e.Point1 + c.Translation, e.Point2 + c.Translation })).ToList();
        const int margin = 100;
        int left = (int)corners.Min(c => c.X) - margin, bottom = (int)corners.Min(c => c.Y) - margin;
        Area = new Rectangle(left, bottom, (int)corners.Max(c => c.X) + margin - left, (int)corners.Max(c => c.Y) + margin - bottom);
    }

    // Only the ones that are stuck in place. The chunks that float around in open water will drift off or can be pushed.
    public static IEnumerable<Obstacle> FindAll(IEnumerable<LevelWall> walls) => walls.OfType<DestructibleLevelWall>()
        .Where(w => !w.Destroyed && w.Body.BodyType == BodyType.Static && w.MaxHealth <= MaxHealth && w.Cells.Count > 0).Select(w => new IceChunk(w));

    public override bool IsGone => wall.Destroyed;
    public override Vector2 Position => wall.Cells.Count > 0 ? wall.Cells[0].Center : wall.WorldPosition;
    public override Rectangle Area { get; }
    public override float Penalty => 400; // so a typical chunk is worth a detour of about 30 m
    public override bool TakesTime => true;
    public override string Name => "the ice";
    public override bool Has(Body body) => wall.Body == body;

    public override Vector2 NearestPoint(Vector2 from)
    {
        Vector2 nearest = Position;
        foreach (VoronoiCell cell in wall.Cells)
        {
            foreach (GraphEdge edge in cell.Edges)
            {
                Vector2 point = MathUtils.GetClosestPointOnLineSegment(edge.Point1 + cell.Translation, edge.Point2 + cell.Translation, from);
                if (Vector2.DistanceSquared(point, from) < Vector2.DistanceSquared(nearest, from)) { nearest = point; }
            }
        }
        return nearest;
    }
}

/// <summary>
/// Sharp crystals, or the ice shards that look like them. They burst when somebody touches them, which stuns and injures everyone nearby.
/// But it's safe to break them from a distance.
/// </summary>
public sealed class Shards : Obstacle
{
    private const float AimDepth = 15;

    private readonly LevelObject shards;
    private readonly LevelTrigger trigger;

    private Shards(LevelObject shards, LevelTrigger trigger) => (this.shards, this.trigger) = (shards, trigger);

    public static IEnumerable<Obstacle> FindAll(IEnumerable<LevelObject> objects) =>
        objects.Where(o => o != null && o.Prefab.TakeLevelWallDamage && o.Health > 0).Select(o => (shards: o, trigger: o.Triggers?.FirstOrDefault(IsSolid)))
            .Where(s => s.trigger != null).Select(s => new Shards(s.shards, s.trigger));

    /// <summary>Whether people bump into it, instead of being able to swim through.</summary>
    public static bool IsSolid(LevelTrigger trigger) => trigger.PhysicsBody?.FarseerBody.FixtureList.Any(f => !f.IsSensor) ?? false;

    // Also when somebody bumped into them.
    public override bool IsGone => shards.Health <= 0 || !trigger.PhysicsBody.Enabled;
    public override Vector2 Position => trigger.WorldPosition;

    public override Rectangle Area
    {
        get
        {
            int size = (int)(trigger.ColliderRadius + Margin) + 100;
            return new Rectangle((int)Position.X - size, (int)Position.Y - size, size * 2, size * 2);
        }
    }

    public override float Penalty => 60; // they're gone in a moment, so a big detour isn't worth it
    public override float Margin => 110; // someone who's swimming is longer than they are wide
    public override bool TakesTime => false;
    public override string Name => "some sharp crystals";
    public override bool Has(Body body) => trigger.PhysicsBody.FarseerBody == body;

    // They're brittle. In the game, a single bullet also breaks them, but a plasma cutter would take a few seconds.
    public override void Shatter(Character attacker, float deltaTime) => shards.AddDamage(shards.Health, deltaTime, attacker);

    public override Vector2 NearestPoint(Vector2 from)
    {
        // Just under the surface, so that whoever's cutting it knows how close they are.
        if (Submarine.PickBody(ConvertUnits.ToSimUnits(from), ConvertUnits.ToSimUnits(Position), collisionCategory: Physics.CollisionLevel, customPredicate: f => Has(f.Body)) != null)
        {
            Vector2 surface = ConvertUnits.ToDisplayUnits(Submarine.LastPickedPosition);
            Vector2 inwards = Position - surface;
            return inwards.Length() > AimDepth ? surface + Vector2.Normalize(inwards) * AimDepth : Position;
        }
        // Don't aim at the edge, because some of them are long and thin.
        Vector2 toMe = from - Position;
        float radius = trigger.ColliderRadius * 0.3f;
        return toMe.Length() > radius ? Position + Vector2.Normalize(toMe) * radius : Position;
    }
}
