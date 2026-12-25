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
    /// <summary>Where they last went in.</summary>
    Entrance EnteredBy { get; }
    /// <summary>Guards don't search. They go wherever somebody else goes.</summary>
    bool IsGuard { get; }
    /// <summary>Whether it's a guard who can't get to the others at the moment.</summary>
    bool IsHeldUp { get; }
}

/// <summary>
/// The plan that a group of divers shares. They go in together and search every room together. If some of the rooms can only be reached
/// from another side, they go out and in again. Otherwise they spread out and keep looking around for a while. Then they go home together.
/// </summary>
public sealed class SearchParty
{
    public const double StayTime = 300, MaxStayTime = 450;
    private const double MinTimeForSection = 60; // to get there, and look around in at least one room
    private const float SearchTimePerRoom = 15;
    private const double MaxWaitInRoom = 30;
    private const double MaxExtraTimeToCollect = 25;

    private readonly List<IDiver> members = new();
    private readonly List<Entrance> entrances; // the ones that are left to try, best first
    private readonly HashSet<Hull> visited = new(), unreachable = new();
    private readonly Func<double> now;
    private double? enteredTime, firstArrivalTime, searchEndTime;
    private double stayTime = StayTime;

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
        // It takes a while to go around.
        if (FindNextSection() != null) { stayTime = MaxStayTime; }
    }

    /// <summary>The room that this diver should go to or search, or null if there's nothing left to do.</summary>
    public Hull RoomFor(IDiver diver) => IsSpreadOut && ownRooms.TryGetValue(WardOf(diver) ?? diver, out var own) ? own.room : sharedRoom;

    /// <summary>Who a guard should stay with, or null if it isn't a guard, or there's nobody left.</summary>
    private IDiver WardOf(IDiver guard)
    {
        if (!guard.IsGuard) { return null; }
        var others = members.Where(m => !m.IsGuard && m.IsTakingPart).ToList();
        return others.Count == 0 ? null : others[members.Where(m => m.IsGuard).ToList().IndexOf(guard) % others.Count];
    }

    public void Join(IDiver diver) => members.Add(diver);

    public IEnumerable<IDiver> OthersThan(IDiver diver) => members.Where(m => m != diver && m.IsTakingPart);

    public void GoHome(string reason) => HomeReason ??= reason;

    /// <summary>Called all the time by everyone who's out.</summary>
    public void Update()
    {
        if (enteredTime is { } entered && now() > entered + stayTime) { GoHome("done"); }
        if (members.FirstOrDefault(m => m.IsLost) is { } lost) { GoHome($"{lost.Name} didn't make it"); }
    }

    public bool IsEveryoneAtTheEntrance(IDiver diver) => OthersThan(diver).All(m => m.IsAtEntrance || IsInThisSection(m));

    private bool IsInThisSection(IDiver diver) => diver.IsInWreck && (diver.EnteredBy == null || diver.EnteredBy == Entrance);

    /// <summary>Whether this diver has to go outside and in again through another entrance.</summary>
    public bool IsInWrongSection(IDiver diver) => Entrance != null && diver.IsInWreck && !IsInThisSection(diver);

    public bool IsCovered(IDiver cutter, Door door) => IsSpreadOut || OthersThan(cutter).All(m => m.GuardedDoor == door || m.IsHeldUp);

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
        if (diver.IsGuard) { return; }
        var (room, endTime) = ownRooms[diver];
        if (endTime == null) { ownRooms[diver] = (room, GetEndTime()); }
        else if (now() > endTime && !diver.IsCollecting) { ChooseOwnRoom(diver, room); }
    }

    private double GetEndTime() => now() + SearchTimePerRoom * Rand.Range(0.7f, 1.3f);

    private void GoToNextRoom()
    {
        visited.Add(sharedRoom);
        firstArrivalTime = searchEndTime = null;
        Hull next = Entrance.Rooms.FirstOrDefault(IsNew);
        if (next != null) { sharedRoom = next; return; }
        if (TryNextSection()) { return; }
        if (Entrance.Rooms.All(unreachable.Contains))
        {
            sharedRoom = null;
            GoHome(enteredTime == null ? "couldn't get into the wreck" : "nowhere left to go");
            return;
        }
        if (hasChangedSections)
        {
            sharedRoom = null;
            GoHome("searched every part of the wreck");
            return;
        }
        foreach (IDiver diver in members.Where(m => !m.IsGuard)) { ChooseOwnRoom(diver, sharedRoom); }
        IsSpreadOut = true;
        Plugin.Log("The divers have searched every room, so they're spreading out.");
    }

    private bool IsNew(Hull room) => !visited.Contains(room) && !unreachable.Contains(room);

    private bool hasChangedSections;

    // The one with the most rooms that can't be reached from here.
    private Entrance FindNextSection() => entrances.Skip(1).Where(e => !e.Rooms.Any(Entrance.Rooms.Contains))
        .OrderByDescending(e => e.Rooms.Count(IsNew)).FirstOrDefault(e => e.Rooms.Any(IsNew));

    // Some parts of a wreck are closed off from the rest, but have their own way in.
    private bool TryNextSection()
    {
        if (enteredTime is not { } entered || now() > entered + stayTime - MinTimeForSection || FindNextSection() is not { } section) { return false; }
        entrances.Remove(section);
        entrances.Insert(0, section);
        hasChangedSections = true;
        firstArrivalTime = searchEndTime = null;
        sharedRoom = section.Rooms.First(IsNew);
        Plugin.Log($"The divers have searched this part of the wreck. There's another part with {section.Rooms.Count(IsNew)} rooms, so they're going around.");
        return true;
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
        // Nobody has to wait for a guard, or give up because of one.
        if (diver.IsGuard || room != RoomFor(diver)) { return; }
        // When they're spread out, everyone's been everywhere already. So it's not the room, they just had some trouble getting there.
        if (IsSpreadOut) { ChooseOwnRoom(diver, room); return; }
        unreachable.Add(room);
        GoToNextRoom();
    }

    /// <summary>Returns false if it's too late for that, because somebody's already inside.</summary>
    public bool SkipEntrance(IDiver diver, Entrance entrance)
    {
        if (members.Any(m => m.IsTakingPart && IsInThisSection(m))) { return false; }
        if (entrance != Entrance) { return true; }
        if (diver.IsGuard) { return false; }
        entrances.RemoveAt(0);
        if (hasChangedSections)
        {
            // There may be another way into the same part, or another part.
            firstArrivalTime = searchEndTime = null;
            sharedRoom = null;
            Entrance other = entrances.OrderByDescending(e => e.Rooms.Count(IsNew)).FirstOrDefault(e => e.Rooms.Any(IsNew));
            if (other == null) { GoHome("couldn't get into the rest of the wreck"); return true; }
            entrances.Remove(other);
            entrances.Insert(0, other);
            sharedRoom = other.Rooms.First(IsNew);
            return true;
        }
        visited.Clear();
        unreachable.Clear();
        firstArrivalTime = searchEndTime = null;
        sharedRoom = Entrance?.Rooms[0];
        if (sharedRoom == null) { GoHome("couldn't get into the wreck"); }
        return true;
    }
}
