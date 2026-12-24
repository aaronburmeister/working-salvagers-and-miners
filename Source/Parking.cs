using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace SalvagersFindWrecks;

/// <summary>Finds a spot in open water next to a wreck. All positions are world positions (Y is up).</summary>
public static class Parking
{
    // Gaps between the two hulls to try, nearest first.
    private static readonly float[] Gaps = { 800, 1400, 2200, 3200, 4500 };

    // Which side of the wreck to try, in order of preference: beside it, diagonally, then above or below.
    private static readonly Vector2[] Sides =
    {
        new(1, 0), new(-1, 0), new(1, 0.5f), new(-1, 0.5f), new(1, -0.5f), new(-1, -0.5f),
        new(1, 1), new(-1, 1), new(1, -1), new(-1, -1), new(0, 1), new(0, -1)
    };

    private const float WallMargin = 300;
    private const float OtherSubMargin = 600;
    internal const float MinDistFromLevelEnds = 8000;

    public static Submarine FindWreck(Vector2 near) =>
        Level.Loaded?.Wrecks?.Where(w => w != null).OrderBy(w => Vector2.DistanceSquared(w.WorldPosition, near)).FirstOrDefault();

    public static bool TryFindSpot(Submarine sub, Submarine wreck, bool preferLeft, out Vector2 spot)
    {
        spot = Vector2.Zero;
        Level level = Level.Loaded;
        Rectangle subBorders = sub.GetDockedBorders();
        Vector2 subOffset = CenterOf(subBorders);
        Vector2 subSize = new(subBorders.Width, subBorders.Height);
        Vector2 wreckCenter = wreck.WorldPosition + CenterOf(wreck.Borders);
        Vector2 wreckSize = new(wreck.Borders.Width, wreck.Borders.Height);

        foreach (Vector2 center in Candidates(wreckCenter, wreckSize, subSize, preferLeft))
        {
            if (!IsOpenWater(level, center, subSize) ||
                !HasClearPath(wreckCenter, center) ||
                level.IsCloseToStart(center, MinDistFromLevelEnds) ||
                level.IsCloseToEnd(center, MinDistFromLevelEnds) ||
                OverlapsAnotherSub(sub, center, subSize, OtherSubMargin))
            {
                continue;
            }
            spot = center - subOffset;
            return true;
        }
        return false;
    }

    public static IEnumerable<Vector2> Candidates(Vector2 wreckCenter, Vector2 wreckSize, Vector2 subSize, bool preferLeft)
    {
        Vector2 touching = (wreckSize + subSize) / 2;
        foreach (float gap in Gaps)
        {
            foreach (Vector2 side in Sides)
            {
                yield return wreckCenter + new Vector2((preferLeft ? -side.X : side.X) * (touching.X + gap), side.Y * (touching.Y + gap));
            }
        }
    }

    // Borders are relative to the sub's position, with Y at the top edge.
    internal static Vector2 CenterOf(Rectangle borders) => new(borders.X + borders.Width / 2f, borders.Y - borders.Height / 2f);

    internal static bool IsOpenWater(Level level, Vector2 center, Vector2 size)
    {
        Vector2 half = size / 2 + new Vector2(WallMargin);
        const int rows = 6, columns = 14;
        for (int row = 0; row <= rows; row++)
        {
            float y = center.Y - half.Y + 2 * half.Y * row / rows;
            if (!HasClearPath(new Vector2(center.X - half.X, y), new Vector2(center.X + half.X, y))) { return false; }
            for (int column = 0; column <= columns; column++)
            {
                Vector2 point = new(center.X - half.X + 2 * half.X * column / columns, y);
                if (point.X < 0 || point.X > level.Size.X || point.Y > level.Size.Y || point.Y < level.BottomPos) { return false; }
                if (level.IsPositionInsideWall(point)) { return false; }
            }
        }
        return true;
    }

    // True if no level wall is in between.
    internal static bool HasClearPath(Vector2 from, Vector2 to) =>
        Submarine.PickBody(ConvertUnits.ToSimUnits(from), ConvertUnits.ToSimUnits(to), collisionCategory: Physics.CollisionLevel) == null;

    internal static bool OverlapsAnotherSub(Submarine sub, Vector2 center, Vector2 size, float margin)
    {
        foreach (Submarine other in Submarine.Loaded)
        {
            if (other == sub || sub.DockedTo.Contains(other)) { continue; }
            Vector2 distance = other.WorldPosition + CenterOf(other.Borders) - center;
            if (Math.Abs(distance.X) < (size.X + other.Borders.Width) / 2 + margin &&
                Math.Abs(distance.Y) < (size.Y + other.Borders.Height) / 2 + margin)
            {
                return true;
            }
        }
        return false;
    }
}
