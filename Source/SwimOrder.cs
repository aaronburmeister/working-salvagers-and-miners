using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;

namespace WorkingSalvagersAndMiners;

/// <summary>
/// Keeps a group of swimmers in line, instead of all in the same place. Whoever's further back waits for a moment while someone ahead of them is
/// swimming right next to them.
/// </summary>
public sealed class SwimOrder
{
    public const float Spacing = 170;
    private const float MinSpeed = 30; // per second. There's no need to wait for someone who isn't going anywhere.
    private const float MaxWait = 2.5f, Pause = 2; // so nobody gets left behind

    private float waitTimer, pauseTimer;

    /// <summary>A guard goes first, then everyone who does the work. Another guard comes last.</summary>
    public static List<T> Sort<T>(IEnumerable<T> team, System.Func<T, bool> isGuard)
    {
        var all = team.ToList();
        var guards = all.Where(isGuard).ToList();
        return guards.Take(1).Concat(all.Where(m => !isGuard(m))).Concat(guards.Skip(1)).ToList();
    }

    /// <summary>Whether to wait instead of swimming on.</summary>
    /// <param name="ahead">Everyone who should be further ahead.</param>
    public bool ShouldWait(Vector2 position, IEnumerable<(Vector2 position, float speed)> ahead, float deltaTime)
    {
        if (pauseTimer > 0) { pauseTimer -= deltaTime; return false; }
        if (!ahead.Any(a => a.speed > MinSpeed && Vector2.Distance(a.position, position) < Spacing)) { waitTimer = 0; return false; }
        waitTimer += deltaTime;
        if (waitTimer < MaxWait) { return true; }
        waitTimer = 0;
        pauseTimer = Pause;
        return false;
    }
}
