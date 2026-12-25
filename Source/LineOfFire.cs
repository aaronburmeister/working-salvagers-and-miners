using System;
using Microsoft.Xna.Framework;

namespace WorkingSalvagersAndMiners;

/// <summary>Works out who's between a cutter and what it's pointed at, and how to get out of there.</summary>
public static class LineOfFire
{
    /// <summary>Whether someone is closer to the line than this.</summary>
    public static bool IsInTheWay(Vector2 from, Vector2 to, Vector2 position, float width)
    {
        Vector2 line = to - from;
        float length = line.Length();
        if (length < 1) { return false; }
        line /= length;
        Vector2 offset = position - from;
        float along = Vector2.Dot(offset, line);
        return along > 0 && along < length && MathF.Abs(offset.X * line.Y - offset.Y * line.X) < width;
    }

    /// <summary>The shortest way off the line. If there's no room on that side, the other way. If it's too narrow for that, back past whoever's cutting.</summary>
    /// <param name="width">How far from the line they should get.</param>
    /// <param name="hasRoom">Whether they can swim that far in that direction.</param>
    public static Vector2 Sidestep(Vector2 from, Vector2 to, Vector2 position, float width, Func<Vector2, float, bool> hasRoom)
    {
        Vector2 line = to - from;
        if (line.LengthSquared() < 1) { return Vector2.UnitY; }
        line.Normalize();
        Vector2 side = new(-line.Y, line.X);
        float offset = Vector2.Dot(position - from, side);
        if (offset < 0) { (side, offset) = (-side, -offset); }
        return hasRoom(side, width - offset) ? side : hasRoom(-side, width + offset) ? -side : -line;
    }
}
