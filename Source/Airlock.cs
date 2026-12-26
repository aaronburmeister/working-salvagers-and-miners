using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace WorkingSalvagersAndMiners;

/// <summary>
/// The room that a team goes through on the way out and back in. If they go one by one, everyone who follows opens the inner door again,
/// and the water gets into the rest of the sub. So they gather here first, and only then open the next door.
/// The sub's own pump empties the room when the outer door is shut.
/// </summary>
public sealed class Airlock
{
    private const double MaxTimeToGather = 60, MaxTimeForOthers = 40, MaxTimeToPump = 25, MaxTimeToClose = 4;
    private const float DoorwaySize = 50, ClearOfDoors = 80;
    private const float DryEnough = 10; // percent

    public Hull Room { get; }
    private readonly List<Gap> outerGaps, innerGaps;
    private double? gatheringSince, closingSince, enteringSince;
    private bool hasOpened;

    private Airlock(Hull room, List<Gap> outerGaps, List<Gap> innerGaps) => (Room, this.outerGaps, this.innerGaps) = (room, outerGaps, innerGaps);

    /// <summary>The one that this exit belongs to, or null if there's no door between it and the rest of the sub.</summary>
    public static Airlock Find(Submarine sub, WayPoint outside)
    {
        Gap outer = Gap.GapList.Where(g => g.Submarine == sub && !g.IsRoomToRoom && g.ConnectedDoor != null)
            .MinBy(g => Vector2.DistanceSquared(g.WorldPosition, outside.WorldPosition));
        if (outer?.linkedTo.OfType<Hull>().FirstOrDefault() is not { } room) { return null; }
        var inner = Gap.GapList.Where(g => g.IsRoomToRoom && g.linkedTo.Contains(room)).ToList();
        // There can be a hatch as well as a door, and they don't have to come back in the same way.
        var outerDoors = Gap.GapList.Where(g => !g.IsRoomToRoom && g.ConnectedDoor != null && g.linkedTo.Contains(room)).ToList();
        // If it's always open to the next room, there's no point in waiting.
        return inner.Count > 0 && inner.All(g => g.ConnectedDoor != null) ? new Airlock(room, outerDoors, inner) : null;
    }

    /// <summary>Whether someone on the way out should stay in here for now. Shuts the inner door once everyone's here.</summary>
    public bool ShouldWaitToLeave(bool isEveryoneHere, double now)
    {
        if (hasOpened) { return false; }
        gatheringSince ??= now;
        if (!isEveryoneHere && now < gatheringSince + MaxTimeToGather) { return true; }
        closingSince ??= now;
        bool isShut = true;
        foreach (Gap gap in innerGaps) { isShut &= Shut(gap, force: now > closingSince + MaxTimeToClose / 2); }
        if (!isShut && now < closingSince + MaxTimeToClose) { return true; }
        hasOpened = true;
        Plugin.Log(isEveryoneHere ? "Everyone's in the airlock, so they're opening the outer door." : "They're not waiting any longer, and opening the outer door.");
        return false;
    }

    /// <summary>Whether someone who's just come in should stay in here for now. Shuts the outer door once everyone's here.</summary>
    /// <param name="waitingTime">How long they've been in here.</param>
    public bool ShouldWaitToEnter(bool isEveryoneHere, double waitingTime, double now)
    {
        if (!isEveryoneHere && waitingTime < MaxTimeForOthers) { enteringSince = null; return true; }
        enteringSince ??= now;
        // Someone may be floating in the doorway. The door pushes them aside.
        bool isShut = ShutOuterDoors(force: now > enteringSince + MaxTimeToClose / 2);
        return (!isShut || Room.WaterPercentage > DryEnough) && now < enteringSince + MaxTimeToPump;
    }

    /// <summary>For the last one out or in. Returns whether they're shut.</summary>
    public bool ShutOuterDoors(bool force = false)
    {
        bool isShut = true;
        foreach (Gap gap in outerGaps) { isShut &= Shut(gap, force); }
        return isShut;
    }

    // Returns whether it's shut.
    private static bool Shut(Gap gap, bool force)
    {
        Door door = gap.ConnectedDoor;
        if (door == null || door.IsBroken || door.IsFullyClosed) { return true; }
        if (!door.IsOpen) { return false; } // on its way
        if (!force && Character.CharacterList.Any(c => !c.Removed && Vector2.Distance(c.WorldPosition, gap.WorldPosition) < DoorwaySize)) { return false; }
        door.TrySetState(open: false, isNetworkMessage: false, sendNetworkMessage: true);
        return false;
    }

    /// <summary>Where to stand, so that everyone fits, and nobody's in the way of the doors at the sides.</summary>
    public Vector2 SpotFor(int rank, int count)
    {
        Rectangle rect = Room.WorldRect;
        float margin = System.Math.Min(ClearOfDoors, rect.Width / 3f);
        return new Vector2(MathHelper.Lerp(rect.X + margin, rect.Right - margin, (rank + 0.5f) / count), rect.Y - rect.Height / 2f);
    }
}
