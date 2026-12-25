using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Extensions;
using Barotrauma.Items.Components;

namespace WorkingSalvagersAndMiners;

/// <summary>What the others in the party need to know about a diver.</summary>
public interface IDiver
{
    string Name { get; }
    /// <summary>False once they're on their way home, or if they can't go on.</summary>
    bool IsTakingPart { get; }
    bool IsLost { get; }
    bool IsAtEntrance { get; }
    bool IsInWreck { get; }
    Hull CurrentRoom { get; }
    /// <summary>The door where they're ready to protect whoever's cutting it open.</summary>
    Door GuardedDoor { get; }
    bool IsCollecting { get; }
}

/// <summary>
/// The plan that a group of divers shares. They go in together, search every room together, then spread out
/// and keep looking around for a while, and go home together.
/// </summary>
public sealed class SearchParty
{
    public const double StayTime = 300;
    private const float SearchTimePerRoom = 15;
    private const double MaxWaitInRoom = 30;
    private const double MaxExtraTimeToCollect = 25;

    private readonly List<IDiver> members = new();
    private readonly List<Entrance> entrances; // the ones that are left to try, best first
    private readonly HashSet<Hull> visited = new(), unreachable = new();
    private readonly Func<double> now;
    private double? enteredTime, firstArrivalTime, searchEndTime;

    public Entrance Entrance => entrances.FirstOrDefault();
    /// <summary>Whether every room has been searched, so there's no need to stick together anymore.</summary>
    public bool IsSpreadOut { get; private set; }
    // The room that everyone is going to, or searching, until they spread out.
    private Hull sharedRoom;
    private readonly Dictionary<IDiver, (Hull room, double? endTime)> ownRooms = new();
    /// <summary>Set when it's time for everyone to go home.</summary>
    public string HomeReason { get; private set; }

    public SearchParty(IEnumerable<Entrance> entrances, Func<double> now)
    {
        this.entrances = entrances.ToList();
        this.now = now;
        sharedRoom = Entrance?.Rooms[0];
    }

    /// <summary>The room that this diver should go to or search, or null if there's nothing left to do.</summary>
    public Hull RoomFor(IDiver diver) => IsSpreadOut && ownRooms.TryGetValue(diver, out var own) ? own.room : sharedRoom;

    public void Join(IDiver diver) => members.Add(diver);

    public IEnumerable<IDiver> OthersThan(IDiver diver) => members.Where(m => m != diver && m.IsTakingPart);

    public void GoHome(string reason) => HomeReason ??= reason;

    /// <summary>Called all the time by everyone who's out.</summary>
    public void Update()
    {
        if (enteredTime is { } entered && now() > entered + StayTime) { GoHome("done"); }
        if (members.FirstOrDefault(m => m.IsLost) is { } lost) { GoHome($"{lost.Name} didn't make it"); }
    }

    public bool IsEveryoneAtTheEntrance(IDiver diver) => OthersThan(diver).All(m => m.IsAtEntrance || m.IsInWreck);

    public bool IsCovered(IDiver cutter, Door door) => IsSpreadOut || OthersThan(cutter).All(m => m.GuardedDoor == door);

    public void Arrive()
    {
        enteredTime ??= now();
        firstArrivalTime ??= now();
    }

    /// <summary>Called all the time by everyone who's searching their room.</summary>
    public void Search(IDiver diver)
    {
        if (IsSpreadOut) { SearchAlone(diver); return; }
        if (searchEndTime == null)
        {
            // The search starts when everyone's there. If somebody got held up, don't wait forever.
            bool isComplete = members.Where(m => m.IsTakingPart).All(m => m.CurrentRoom == sharedRoom);
            if (isComplete || now() > firstArrivalTime + MaxWaitInRoom) { searchEndTime = GetEndTime(); }
        }
        else if (now() > searchEndTime && (now() > searchEndTime + MaxExtraTimeToCollect || !members.Any(m => m.IsTakingPart && m.IsCollecting))) { GoToNextRoom(); }
    }

    private void SearchAlone(IDiver diver)
    {
        var (room, endTime) = ownRooms[diver];
        if (endTime == null) { ownRooms[diver] = (room, GetEndTime()); }
        else if (now() > endTime && !diver.IsCollecting) { ChooseOwnRoom(diver, room); }
    }

    private double GetEndTime() => now() + SearchTimePerRoom * Rand.Range(0.7f, 1.3f);

    private void GoToNextRoom()
    {
        visited.Add(sharedRoom);
        firstArrivalTime = searchEndTime = null;
        if (Entrance.Rooms.All(unreachable.Contains))
        {
            sharedRoom = null;
            GoHome(enteredTime == null ? "couldn't get into the wreck" : "nowhere left to go");
            return;
        }
        Hull next = Entrance.Rooms.FirstOrDefault(r => !visited.Contains(r) && !unreachable.Contains(r));
        if (next != null) { sharedRoom = next; return; }
        foreach (IDiver diver in members) { ChooseOwnRoom(diver, sharedRoom); }
        IsSpreadOut = true;
        Plugin.Log("The divers have searched every room, so they're spreading out.");
    }

    // Any room will do, as long as nobody else is there.
    private void ChooseOwnRoom(IDiver diver, Hull previous)
    {
        var taken = ownRooms.Where(o => o.Key != diver && o.Key.IsTakingPart).Select(o => o.Value.room).ToHashSet();
        var options = Entrance.Rooms.Where(r => r != previous && !unreachable.Contains(r)).ToList();
        var free = options.Where(r => !taken.Contains(r)).ToList();
        Hull room = free.Count > 0 ? free.GetRandomUnsynced() : unreachable.Contains(previous) ? options.GetRandomUnsynced() : previous;
        ownRooms[diver] = (room, null);
        if (room == null) { GoHome("nowhere left to go"); }
    }

    public void SkipRoom(IDiver diver, Hull room)
    {
        if (room != RoomFor(diver)) { return; }
        // When they're spread out, everyone's been everywhere already. So it's not the room, they just had some trouble getting there.
        if (IsSpreadOut) { ChooseOwnRoom(diver, room); return; }
        unreachable.Add(room);
        GoToNextRoom();
    }

    /// <summary>Returns false if it's too late for that, because somebody's already inside.</summary>
    public bool SkipEntrance(Entrance entrance)
    {
        if (members.Any(m => m.IsTakingPart && m.IsInWreck)) { return false; }
        if (entrance != Entrance) { return true; }
        entrances.RemoveAt(0);
        visited.Clear();
        unreachable.Clear();
        firstArrivalTime = searchEndTime = null;
        sharedRoom = Entrance?.Rooms[0];
        if (sharedRoom == null) { GoHome("couldn't get into the wreck"); }
        return true;
    }
}
