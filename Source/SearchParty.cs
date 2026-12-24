using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Extensions;
using Barotrauma.Items.Components;

namespace SalvagersFindWrecks;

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
}

/// <summary>
/// The plan that a group of divers shares. They go in together, move from room to room together for a while, and go home together.
/// </summary>
public sealed class SearchParty
{
    public const double StayTime = 300;
    private const float SearchTimePerRoom = 15;
    private const double MaxWaitInRoom = 30;

    private readonly List<IDiver> members = new();
    private readonly List<Entrance> entrances; // the ones that are left to try, best first
    private readonly HashSet<Hull> visited = new(), unreachable = new();
    private readonly Func<double> now;
    private double? enteredTime, firstArrivalTime, searchEndTime;

    public Entrance Entrance => entrances.FirstOrDefault();
    /// <summary>The room that everyone is going to, or searching.</summary>
    public Hull Room { get; private set; }
    /// <summary>Set when it's time for everyone to go home.</summary>
    public string HomeReason { get; private set; }

    public SearchParty(IEnumerable<Entrance> entrances, Func<double> now)
    {
        this.entrances = entrances.ToList();
        this.now = now;
        Room = Entrance?.Rooms[0];
    }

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

    public bool IsCovered(IDiver cutter, Door door) => OthersThan(cutter).All(m => m.GuardedDoor == door);

    public void Arrive()
    {
        enteredTime ??= now();
        firstArrivalTime ??= now();
    }

    /// <summary>Called all the time by everyone who's searching the current room.</summary>
    public void Search()
    {
        if (searchEndTime == null)
        {
            // The search starts when everyone's there. If somebody got held up, don't wait forever.
            bool isComplete = members.Where(m => m.IsTakingPart).All(m => m.CurrentRoom == Room);
            if (isComplete || now() > firstArrivalTime + MaxWaitInRoom) { searchEndTime = now() + SearchTimePerRoom * Rand.Range(0.7f, 1.3f); }
        }
        else if (now() > searchEndTime) { GoToNextRoom(); }
    }

    private void GoToNextRoom()
    {
        visited.Add(Room);
        firstArrivalTime = searchEndTime = null;
        var options = Entrance.Rooms.Where(r => r != Room && !unreachable.Contains(r)).ToList();
        if (options.Count == 0)
        {
            if (unreachable.Contains(Room)) { Room = null; GoHome(enteredTime == null ? "couldn't get into the wreck" : "nowhere left to go"); }
            return;
        }
        if (options.All(visited.Contains))
        {
            // Another round, in a different order.
            visited.Clear();
            visited.Add(Room);
            Room = options.GetRandomUnsynced();
        }
        else { Room = options.First(r => !visited.Contains(r)); }
    }

    public void SkipRoom(Hull room)
    {
        if (room != Room) { return; }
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
        Room = Entrance?.Rooms[0];
        if (Room == null) { GoHome("couldn't get into the wreck"); }
        return true;
    }
}
