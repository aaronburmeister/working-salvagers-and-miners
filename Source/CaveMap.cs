using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;
using Voronoi2;

namespace SalvagersFindWrecks;

/// <summary>A place on the way, and the ice that has to be cut to get there, if any.</summary>
public readonly record struct PathPoint(Vector2 Position, DestructibleLevelWall Ice, bool IsDangerous = false);

/// <summary>
/// A grid of the water in and around a cave, to find the way through it. The game's own waypoints in caves only roughly follow the tunnels,
/// and don't say whether there's ice or a boulder in between.
/// </summary>
public sealed class CaveMap
{
    public const float Step = 60;
    private const float Radius = 40; // someone in a diving suit
    private const float MaxIceHealth = 150; // more than that takes forever
    private const float IcePenalty = 400; // per step, so a typical chunk is worth a detour of about 30 m
    private const float WallPenalty = 0.5f;
    private const float TroublePenalty = 1500;
    private const float DangerFactor = 10; // gas drains the oxygen tank that much faster
    private const float DangerMargin = 80;
    private const float MaxDangerRadius = 1000; // anything bigger can't be avoided anyway, like the hallucinations in some caves
    private const int MaxSteps = 60000;

    private readonly record struct Cell(bool IsBlocked, DestructibleLevelWall Ice, bool IsDangerous = false);

    private static readonly Point[] Directions = { new(1, 0), new(-1, 0), new(0, 1), new(0, -1), new(1, 1), new(1, -1), new(-1, 1), new(-1, -1) };
    private static readonly Vector2[] Probes =
        new Vector2[] { new(1, 0), new(0, 1), new(0.7071f, 0.7071f), new(0.7071f, -0.7071f) }.Select(d => d * Radius).ToArray();

    private readonly Dictionary<Point, Cell> cells = new();
    private readonly HashSet<Point> trouble = new();
    private readonly List<(DestructibleLevelWall ice, Rectangle area)> chunks;

    /// <summary>Ice that somebody has tried to cut for a long time, without success.</summary>
    public readonly HashSet<DestructibleLevelWall> Uncuttable = new();

    // Gas vents, exploding mushrooms, sharp crystals and so on.
    private readonly List<(Vector2 position, float radius)> dangers;

    public CaveMap(IEnumerable<LevelWall> walls, IEnumerable<(Vector2 position, float radius)> dangers)
    {
        this.dangers = dangers.ToList();
        chunks = walls.OfType<DestructibleLevelWall>().Where(w => IsCuttable(w)).Select(w => (w, AreaOf(w))).ToList();
    }

    /// <summary>Everything in the level that harms people who come near it.</summary>
    public static IEnumerable<(Vector2 position, float radius)> FindDangers(Level level) =>
        level.LevelObjectManager.GetAllObjects().Where(o => o?.Triggers != null).SelectMany(o => o.Triggers)
            .Where(t => t.PhysicsBody != null && t.PhysicsBody.CollidesWith.HasFlag(Physics.CollisionCharacter) && t.ColliderRadius <= MaxDangerRadius && (t.StatusEffects.Any() || AttacksOf(t).Count > 0))
            .Select(t => (t.WorldPosition, t.ColliderRadius));

    private static readonly HarmonyLib.AccessTools.FieldRef<LevelTrigger, List<Attack>> AttacksOf = HarmonyLib.AccessTools.FieldRefAccess<LevelTrigger, List<Attack>>("attacks");

    public bool IsDangerous(Vector2 position) => dangers.Any(d => Vector2.DistanceSquared(d.position, position) < (d.radius + DangerMargin) * (d.radius + DangerMargin));

    private int CountDanger(Vector2 from, Vector2 to)
    {
        int count = (int)(Vector2.Distance(from, to) / Step) + 1;
        return Enumerable.Range(0, count + 1).Count(i => IsDangerous(Vector2.Lerp(from, to, i / (float)count)));
    }

    /// <summary>Whether it's not worse to go to a point on the path in a straight line than to follow the path.</summary>
    public bool IsSafeShortcut(Vector2 from, List<PathPoint> path, int start, int end) =>
        dangers.Count == 0 || CountDanger(from, path[end].Position) <= Enumerable.Range(start, end - start + 1).Count(i => path[i].IsDangerous);

    // Only the ones that are stuck in place. The chunks that float around in open water will drift off or can be pushed.
    private static bool IsCuttable(DestructibleLevelWall w) => !w.Destroyed && w.Body.BodyType == BodyType.Static && w.MaxHealth <= MaxIceHealth && w.Cells.Count > 0;

    private static Rectangle AreaOf(DestructibleLevelWall ice)
    {
        var corners = ice.Cells.SelectMany(c => c.Edges.SelectMany(e => new[] { e.Point1 + c.Translation, e.Point2 + c.Translation })).ToList();
        const int margin = 100;
        int left = (int)corners.Min(c => c.X) - margin, bottom = (int)corners.Min(c => c.Y) - margin;
        return new Rectangle(left, bottom, (int)corners.Max(c => c.X) + margin - left, (int)corners.Max(c => c.Y) + margin - bottom);
    }

    public static Point CellAt(Vector2 position) => new((int)MathF.Round(position.X / Step), (int)MathF.Round(position.Y / Step));
    public static Vector2 PositionOf(Point cell) => new(cell.X * Step, cell.Y * Step);

    private Cell Look(Point cell)
    {
        if (!cells.TryGetValue(cell, out Cell known))
        {
            Vector2 position = PositionOf(cell);
            bool isBlocked = Level.Loaded.IsPositionInsideWall(position) || Touches(position, Physics.CollisionLevel, f => f.Body.BodyType == BodyType.Static && !IsChunk(f));
            DestructibleLevelWall ice = null;
            if (!isBlocked)
            {
                foreach (var (chunk, area) in chunks)
                {
                    if (area.Contains(position) && Touches(position, Physics.CollisionLevel, f => f.Body == chunk.Body)) { ice = chunk; break; }
                }
            }
            cells[cell] = known = new Cell(isBlocked, ice, !isBlocked && IsDangerous(position));
        }
        if (known.Ice == null) { return known; }
        if (known.Ice.Destroyed) { return known with { Ice = null }; }
        return Uncuttable.Contains(known.Ice) ? new Cell(true, null) : known;
    }

    private bool IsChunk(Fixture f) => f.Body.UserData is VoronoiCell { IsDestructible: true } && chunks.Any(c => c.ice.Body == f.Body);

    // Whether there's anything in the way of someone who's right here.
    private static bool Touches(Vector2 position, Category category, Predicate<Fixture> predicate) =>
        Probes.Any(p => Submarine.PickBody(ConvertUnits.ToSimUnits(position - p), ConvertUnits.ToSimUnits(position + p),
            collisionCategory: category, customPredicate: predicate, allowInsideFixture: true) != null);

    public bool IsOpen(Vector2 position) => !Look(CellAt(position)).IsBlocked;

    /// <summary>The nearest place where someone fits, or null if there's nothing nearby.</summary>
    public Vector2? FindOpenPlace(Vector2 near, float maxDistance)
    {
        Point center = CellAt(near);
        int size = (int)(maxDistance / Step);
        for (int ring = 0; ring <= size; ring++)
        {
            Vector2? best = null;
            for (int x = -ring; x <= ring; x++)
            {
                for (int y = -ring; y <= ring; y++)
                {
                    if (Math.Max(Math.Abs(x), Math.Abs(y)) != ring) { continue; }
                    Point cell = new(center.X + x, center.Y + y);
                    if (Look(cell).IsBlocked) { continue; }
                    Vector2 position = PositionOf(cell);
                    if (best == null || Vector2.DistanceSquared(position, near) < Vector2.DistanceSquared(best.Value, near)) { best = position; }
                }
            }
            if (best != null) { return best; }
        }
        return null;
    }

    /// <summary>Call this when somebody can't get past here, so that they'll try another way.</summary>
    public void ReportTrouble(Vector2 position)
    {
        if (trouble.Count > 40) { trouble.Clear(); }
        trouble.Add(CellAt(position));
    }

    /// <summary>The way from one place to another, or null if there isn't one.</summary>
    /// <param name="sub">A sub to swim around.</param>
    /// <param name="isGoal">Any place that's good enough, if it doesn't have to be exactly there.</param>
    public List<PathPoint> FindPath(Vector2 from, Vector2 to, Submarine sub = null, Func<Vector2, bool> isGoal = null, float maxLength = float.MaxValue)
    {
        Point goal = CellAt(to);
        isGoal ??= p => CellAt(p) == goal;
        var (cameFrom, _, end) = Search(from, sub, isGoal, to, null, maxLength);
        return end is { } found ? Trace(found, cameFrom) : null;
    }

    /// <summary>Everywhere someone can get to within an area, and how to get there.</summary>
    public Reach Explore(Vector2 from, Rectangle area)
    {
        var (cameFrom, lengths, _) = Search(from, null, null, null, area, float.MaxValue);
        return new Reach(this, cameFrom, lengths);
    }

    public sealed class Reach
    {
        private readonly CaveMap map;
        private readonly Dictionary<Point, Point> cameFrom;
        private readonly Dictionary<Point, float> lengths;

        internal Reach(CaveMap map, Dictionary<Point, Point> cameFrom, Dictionary<Point, float> lengths) => (this.map, this.cameFrom, this.lengths) = (map, cameFrom, lengths);

        public int Size => lengths.Count;
        public bool Contains(Vector2 position) => lengths.ContainsKey(CellAt(position));
        public List<PathPoint> PathTo(Vector2 position) => map.Trace(CellAt(position), cameFrom);
    }

    /// <summary>How far they could swim with the oxygen that it takes to swim along this path.</summary>
    public static float EffortOf(List<PathPoint> path) => path.Zip(path.Skip(1), (a, b) => Vector2.Distance(a.Position, b.Position) * (b.IsDangerous ? DangerFactor : 1)).Sum();

    public static float LengthOf(List<PathPoint> path) => path.Zip(path.Skip(1), (a, b) => Vector2.Distance(a.Position, b.Position)).Sum();

    private List<PathPoint> Trace(Point end, Dictionary<Point, Point> cameFrom)
    {
        var path = new List<PathPoint>();
        for (Point cell = end; ; cell = cameFrom[cell])
        {
            path.Add(new PathPoint(PositionOf(cell), Look(cell).Ice, Look(cell).IsDangerous));
            if (cameFrom[cell] == cell) { break; }
        }
        path.Reverse();
        return path;
    }

    // A* if there's a target to head for, otherwise it just spreads in every direction.
    private (Dictionary<Point, Point> cameFrom, Dictionary<Point, float> costs, Point? end) Search(
        Vector2 from, Submarine sub, Func<Vector2, bool> isGoal, Vector2? towards, Rectangle? area, float maxLength)
    {
        var cameFrom = new Dictionary<Point, Point>();
        var costs = new Dictionary<Point, float>();
        var done = new HashSet<Point>();
        var queue = new PriorityQueue<Point, float>();
        // Someone who's pressed against a wall is in a blocked cell, so start next to it.
        if (FindOpenPlace(from, 300) is not { } start) { return (cameFrom, costs, null); }
        Point first = CellAt(start);
        cameFrom[first] = first;
        costs[first] = 0;
        queue.Enqueue(first, 0);
        while (queue.TryDequeue(out Point current, out _) && done.Count < MaxSteps)
        {
            if (!done.Add(current)) { continue; }
            if (isGoal != null && isGoal(PositionOf(current))) { return (cameFrom, costs, current); }
            foreach (Point direction in Directions)
            {
                Point next = new(current.X + direction.X, current.Y + direction.Y);
                Vector2 position = PositionOf(next);
                if (done.Contains(next) || (area is { } limits && !limits.Contains(position)) || !CanEnter(next, sub)) { continue; }
                bool isDiagonal = direction.X != 0 && direction.Y != 0;
                // Don't cut corners.
                if (isDiagonal && (!CanEnter(new(next.X, current.Y), sub) || !CanEnter(new(current.X, next.Y), sub))) { continue; }
                float length = isDiagonal ? Step * 1.4142f : Step;
                float cost = costs[current] + length * ((IsNextToWall(next) ? 1 + WallPenalty : 1) + (Look(next).IsDangerous ? DangerFactor - 1 : 0)) + (Look(next).Ice != null ? IcePenalty : 0) + (trouble.Contains(next) ? TroublePenalty : 0);
                if (cost > maxLength || (costs.TryGetValue(next, out float known) && known <= cost)) { continue; }
                costs[next] = cost;
                cameFrom[next] = current;
                queue.Enqueue(next, cost + (towards is { } target ? Vector2.Distance(position, target) : 0));
            }
        }
        return (cameFrom, costs, null);
    }

    private bool IsNextToWall(Point cell)
    {
        for (int i = 0; i < 4; i++)
        {
            if (Look(new(cell.X + Directions[i].X, cell.Y + Directions[i].Y)).IsBlocked) { return true; }
        }
        return false;
    }

    // The sub can move, so that part isn't stored on the map.
    private bool CanEnter(Point cell, Submarine sub)
    {
        if (Look(cell).IsBlocked) { return false; }
        if (sub == null) { return true; }
        Vector2 position = PositionOf(cell);
        Vector2 distance = position - (sub.WorldPosition + Parking.CenterOf(sub.Borders));
        const float margin = 300;
        if (MathF.Abs(distance.X) > sub.Borders.Width / 2f + margin || MathF.Abs(distance.Y) > sub.Borders.Height / 2f + margin) { return true; }
        return !Touches(position, Physics.CollisionWall, _ => true);
    }
}
