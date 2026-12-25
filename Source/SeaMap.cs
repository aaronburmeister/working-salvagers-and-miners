using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Barotrauma;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Voronoi2;

namespace WorkingSalvagersAndMiners;

/// <summary>A place on the way. IsBlocked: there's an ice spike or somebody else's sub there, so they have to wait or shoot first.</summary>
public readonly record struct SeaPoint(Vector2 Position, bool IsBlocked);

/// <summary>
/// A coarse map of where a sub of a certain size fits. The game's waypoints only say where the middle of a tunnel is,
/// so on those, the autopilot doesn't notice that the sub's tail won't make it around a corner.
/// All positions here are of the center of the sub.
/// </summary>
public sealed class SeaMap
{
    public const float Step = 200;
    private const float MinMargin = 100, ComfortableMargin = 500, SpikeMargin = 300, SubMargin = 400, MovingSubMargin = 150;
    private const float TightFactor = 1.5f; // how much longer a tight passage feels
    private const float BlockedPenalty = 1500; // per step, so they go quite far around a spike before they decide to shoot it
    private const float TroublePenalty = 3000;

    private static readonly Point[] Directions = { new(1, 0), new(-1, 0), new(0, 1), new(0, -1), new(1, 1), new(1, -1), new(-1, 1), new(-1, -1) };
    private static readonly AccessTools.FieldRef<Level, List<VoronoiCell>> LevelCells = AccessTools.FieldRefAccess<Level, List<VoronoiCell>>("cells");

    private readonly int width, height;
    private readonly bool[] fits, isComfortable;
    private readonly HashSet<int> trouble = new();
    private readonly Submarine sub;
    private readonly Vector2 halfSize;
    // Things that can change: spikes that get shot, and other subs that move.
    private bool[] isObstructed;
    private bool[] isTaken;

    private static readonly ConditionalWeakTable<Submarine, SeaMap> Maps = new();

    /// <summary>The map for a sub in the current level.</summary>
    public static SeaMap Of(Submarine sub) => Maps.GetValue(sub, s => new SeaMap(s, Level.Loaded));

    private SeaMap(Submarine sub, Level level)
        : this(sub, new Vector2(sub.GetDockedBorders().Width, sub.GetDockedBorders().Height), DrawRock(level, out int width, out int height), width, height)
    {
        Refresh();
    }

    internal SeaMap(Submarine sub, Vector2 size, bool[] rock, int width, int height)
    {
        (this.sub, this.width, this.height) = (sub, width, height);
        halfSize = size / 2;
        // Beyond the edges of the level counts as rock.
        int[] sums = SumUp(rock);
        fits = Grow(sums, MinMargin, true, invert: true);
        isComfortable = Grow(sums, ComfortableMargin, true, invert: true);
        isObstructed = new bool[rock.Length];
        isTaken = new bool[rock.Length];
    }

    private static bool[] DrawRock(Level level, out int width, out int height)
    {
        width = (int)(level.Size.X / Step) + 1;
        height = (int)(level.Size.Y / Step) + 1;
        var rock = new bool[width * height];
        foreach (VoronoiCell cell in LevelCells(level)) { Draw(rock, width, height, cell); }
        foreach (LevelWall wall in level.ExtraWalls.Where(w => w.Body?.BodyType != BodyType.Dynamic && !IsSpike(w)))
        {
            foreach (VoronoiCell cell in wall.Cells) { Draw(rock, width, height, cell); }
        }
        foreach (var ruin in level.Ruins) { Fill(rock, width, height, ruin.Area.Location.ToVector2(), ruin.Area.Location.ToVector2() + ruin.Area.Size.ToVector2()); }
        return rock;
    }

    public static bool IsSpike(LevelWall wall) => wall is DestructibleLevelWall && wall.Cells.Any(c => c.DoesDamage);

    /// <summary>The spikes that are still there.</summary>
    public static IEnumerable<LevelWall> Spikes => Level.Loaded.ExtraWalls.Where(w => IsSpike(w) && w is DestructibleLevelWall { Destroyed: false });

    /// <summary>Look at where spikes and other subs are now.</summary>
    public void Refresh()
    {
        var spikes = new bool[fits.Length];
        foreach (LevelWall spike in Spikes)
        {
            foreach (VoronoiCell cell in spike.Cells) { Draw(spikes, width, height, cell); }
        }
        isObstructed = Grow(SumUp(spikes), SpikeMargin, false);

        var subs = new bool[fits.Length];
        var moving = new bool[fits.Length];
        foreach (Submarine other in Submarine.Loaded)
        {
            if (other == sub || sub.DockedTo.Contains(other)) { continue; }
            Vector2 center = other.WorldPosition + Parking.CenterOf(other.Borders), half = other.Borders.Size.ToVector2() / 2;
            bool canMove = other.PhysicsBody?.BodyType == BodyType.Dynamic && !other.Info.IsWreck;
            Fill(canMove ? moving : subs, width, height, center - half, center + half);
        }
        isTaken = Grow(SumUp(subs), SubMargin, false);
        if (!moving.Contains(true)) { return; }
        bool[] nearMoving = Grow(SumUp(moving), MovingSubMargin, false);
        for (int i = 0; i < isObstructed.Length; i++) { isObstructed[i] |= nearMoving[i]; }
    }

    // Fills in a shape that's described by its edges, in any order.
    private static void Draw(bool[] grid, int width, int height, VoronoiCell cell)
    {
        if (cell.Edges.Count < 3) { return; }
        var edges = cell.Edges.Select(e => (a: (e.Point1 + cell.Translation) / Step, b: (e.Point2 + cell.Translation) / Step)).ToList();
        float bottom = edges.Min(e => Math.Min(e.a.Y, e.b.Y)), top = edges.Max(e => Math.Max(e.a.Y, e.b.Y));
        var crossings = new List<float>();
        for (int y = Math.Max((int)MathF.Ceiling(bottom), 0); y <= Math.Min((int)top, height - 1); y++)
        {
            crossings.Clear();
            foreach (var (a, b) in edges)
            {
                if (a.Y > y != b.Y > y) { crossings.Add(a.X + (y - a.Y) / (b.Y - a.Y) * (b.X - a.X)); }
            }
            crossings.Sort();
            for (int i = 0; i + 1 < crossings.Count; i += 2)
            {
                for (int x = Math.Max((int)MathF.Ceiling(crossings[i]), 0); x <= Math.Min((int)crossings[i + 1], width - 1); x++) { grid[y * width + x] = true; }
            }
        }
        // The outline too, for parts that are thinner than a step.
        foreach (var (a, b) in edges)
        {
            int count = (int)(Vector2.Distance(a, b) * 2) + 1;
            for (int i = 0; i <= count; i++)
            {
                Vector2 point = Vector2.Lerp(a, b, i / (float)count);
                int x = (int)MathF.Round(point.X), y = (int)MathF.Round(point.Y);
                if (x >= 0 && y >= 0 && x < width && y < height) { grid[y * width + x] = true; }
            }
        }
    }

    private static void Fill(bool[] grid, int width, int height, Vector2 from, Vector2 to)
    {
        for (int y = Math.Max((int)(from.Y / Step), 0); y <= Math.Min((int)MathF.Ceiling(to.Y / Step), height - 1); y++)
        {
            for (int x = Math.Max((int)(from.X / Step), 0); x <= Math.Min((int)MathF.Ceiling(to.X / Step), width - 1); x++) { grid[y * width + x] = true; }
        }
    }

    // For every place, how many filled ones there are below and to the left of it. That makes it quick to check a whole rectangle.
    private int[] SumUp(bool[] grid)
    {
        var sums = new int[(width + 1) * (height + 1)];
        for (int y = 0; y < height; y++)
        {
            int row = 0;
            for (int x = 0; x < width; x++)
            {
                if (grid[y * width + x]) { row++; }
                sums[(y + 1) * (width + 1) + x + 1] = sums[y * (width + 1) + x + 1] + row;
            }
        }
        return sums;
    }

    // Where the sub would touch any of it.
    private bool[] Grow(int[] sums, float margin, bool includeEdges, bool invert = false)
    {
        int reachX = (int)MathF.Ceiling((halfSize.X + margin) / Step), reachY = (int)MathF.Ceiling((halfSize.Y + margin) / Step);
        var result = new bool[width * height];
        for (int y = 0; y < height; y++)
        {
            int bottom = Math.Max(y - reachY, 0), top = Math.Min(y + reachY, height - 1) + 1;
            for (int x = 0; x < width; x++)
            {
                int left = Math.Max(x - reachX, 0), right = Math.Min(x + reachX, width - 1) + 1;
                bool touches = sums[top * (width + 1) + right] - sums[bottom * (width + 1) + right] - sums[top * (width + 1) + left] + sums[bottom * (width + 1) + left] > 0 ||
                    (includeEdges && (x < reachX || y < reachY || x + reachX >= width || y + reachY >= height));
                result[y * width + x] = touches != invert;
            }
        }
        return result;
    }

    private int IndexOf(Vector2 position) => Clamp(position.Y, height) * width + Clamp(position.X, width);
    private static int Clamp(float coordinate, int count) => Math.Clamp((int)MathF.Round(coordinate / Step), 0, count - 1);
    private Vector2 PositionOf(int index) => new(index % width * Step, index / width * Step);
    private bool IsFree(int index) => fits[index] && !isTaken[index];

    public bool Fits(Vector2 position) => IsFree(IndexOf(position));
    public bool IsRoomy(Vector2 position) => IsFree(IndexOf(position)) && isComfortable[IndexOf(position)];
    public bool IsObstructed(Vector2 position) => isObstructed[IndexOf(position)];

    /// <summary>Whether the sub can go there in a straight line.</summary>
    public bool IsClear(Vector2 from, Vector2 to)
    {
        int count = (int)(Vector2.Distance(from, to) / (Step / 2)) + 1;
        for (int i = 0; i <= count; i++)
        {
            int index = IndexOf(Vector2.Lerp(from, to, i / (float)count));
            if (!IsFree(index) || isObstructed[index]) { return false; }
        }
        return true;
    }

    /// <summary>How much space there is between the hull and a point.</summary>
    public float GapTo(Vector2 center, Vector2 point)
    {
        Vector2 distance = point - center;
        return Vector2.Distance(Vector2.Zero, new Vector2(Math.Max(MathF.Abs(distance.X) - halfSize.X, 0), Math.Max(MathF.Abs(distance.Y) - halfSize.Y, 0)));
    }

    /// <summary>Call this when the sub is stuck, so that it'll keep away from there.</summary>
    public void ReportTrouble(Vector2 position)
    {
        if (trouble.Count > 400) { trouble.Clear(); }
        for (float x = -600; x <= 600; x += Step)
        {
            for (float y = -600; y <= 600; y += Step) { trouble.Add(IndexOf(position + new Vector2(x, y))); }
        }
    }

    private int? FindFreePlace(Vector2 near, float maxDistance)
    {
        int center = IndexOf(near), size = (int)(maxDistance / Step);
        if (IsFree(center)) { return center; }
        int? best = null;
        float bestDistance = maxDistance * maxDistance;
        for (int y = Math.Max(center / width - size, 0); y <= Math.Min(center / width + size, height - 1); y++)
        {
            for (int x = Math.Max(center % width - size, 0); x <= Math.Min(center % width + size, width - 1); x++)
            {
                int index = y * width + x;
                float distance = Vector2.DistanceSquared(PositionOf(index), near);
                if (distance < bestDistance && IsFree(index)) { (best, bestDistance) = (index, distance); }
            }
        }
        return best;
    }

    /// <summary>The best way for the sub, or null if it doesn't fit anywhere.</summary>
    public List<SeaPoint> FindPath(Vector2 from, Vector2 to)
    {
        if (FindFreePlace(from, 3000) is not { } start || FindFreePlace(to, 3000) is not { } end) { return null; }
        var (cameFrom, _) = Search(start, end);
        if (cameFrom[end] < 0) { return null; }
        var path = new List<SeaPoint>();
        for (int i = end; ; i = cameFrom[i])
        {
            path.Add(new SeaPoint(PositionOf(i), isObstructed[i]));
            if (i == start) { break; }
        }
        path.Reverse();
        return path;
    }

    /// <summary>All places with plenty of room that the sub can get to without having to move something out of the way.</summary>
    public IEnumerable<Vector2> FindRoomyPlaces(Vector2? from)
    {
        float[] costs = null;
        if (from != null)
        {
            if (FindFreePlace(from.Value, 3000) is not { } start) { yield break; }
            costs = Search(start, null).costs;
        }
        for (int i = 0; i < fits.Length; i++)
        {
            if (IsFree(i) && isComfortable[i] && !isObstructed[i] && (costs == null || costs[i] < float.MaxValue)) { yield return PositionOf(i); }
        }
    }

    private (int[] cameFrom, float[] costs) Search(int start, int? end)
    {
        var cameFrom = new int[fits.Length];
        var costs = new float[fits.Length];
        var done = new bool[fits.Length];
        Array.Fill(cameFrom, -1);
        Array.Fill(costs, float.MaxValue);
        var queue = new PriorityQueue<int, float>();
        cameFrom[start] = start;
        costs[start] = 0;
        queue.Enqueue(start, 0);
        Vector2 target = end is { } e ? PositionOf(e) : default;
        while (queue.TryDequeue(out int current, out _))
        {
            if (done[current]) { continue; }
            done[current] = true;
            if (current == end) { break; }
            int x = current % width, y = current / width;
            foreach (Point direction in Directions)
            {
                int nextX = x + direction.X, nextY = y + direction.Y;
                if (nextX < 0 || nextY < 0 || nextX >= width || nextY >= height) { continue; }
                int next = nextY * width + nextX;
                if (done[next] || !IsFree(next)) { continue; }
                bool isDiagonal = direction.X != 0 && direction.Y != 0;
                if (isDiagonal && (!IsFree(y * width + nextX) || !IsFree(nextY * width + x))) { continue; }
                float cost = costs[current] + Step * (isDiagonal ? 1.4142f : 1) * (isComfortable[next] ? 1 : TightFactor) +
                    (isObstructed[next] ? BlockedPenalty : 0) + (trouble.Contains(next) ? TroublePenalty : 0);
                if (cost >= costs[next]) { continue; }
                costs[next] = cost;
                cameFrom[next] = current;
                queue.Enqueue(next, cost + (end != null ? Vector2.Distance(PositionOf(next), target) : 0));
            }
        }
        return (cameFrom, costs);
    }
}
