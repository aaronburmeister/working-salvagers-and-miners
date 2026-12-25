using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;

namespace WorkingSalvagersAndMiners;

/// <summary>
/// The plan that a group of miners shares. They go in together, and take turns: one cuts a piece of ore loose and picks it up, while the others stand guard.
/// </summary>
public sealed class MiningParty
{
    public const double MaxStayTime = 240;
    private const double TimeToLookAround = 12;

    private readonly List<MiningDive> members = new();
    private readonly Dictionary<Item, MiningDive> cutBy = new();
    private readonly Mine mine;
    private readonly Func<double> now;
    private double? arrivalTime, finishTime;
    private int turn;

    /// <summary>Set when it's time for everyone to go home.</summary>
    public string HomeReason { get; private set; }

    public MiningParty(Mine mine, Func<double> now) => (this.mine, this.now) = (mine, now);

    public void Join(MiningDive miner) => members.Add(miner);

    public IEnumerable<MiningDive> OthersThan(MiningDive miner) => members.Where(m => m != miner && m.IsTakingPart);

    public void GoHome(string reason) => HomeReason ??= reason;

    /// <summary>Called all the time by everyone who's out.</summary>
    public void Update()
    {
        if (arrivalTime is { } arrived && now() > arrived + MaxStayTime) { GoHome("time's up"); }
        if (members.FirstOrDefault(m => m.IsLost) is { } lost) { GoHome($"{lost.Name} didn't make it"); }
        // Notice what's been cut loose, also if the player did it.
        foreach (Item ore in mine.Vein.Loose.Where(o => !cutBy.ContainsKey(o)).ToList())
        {
            cutBy[ore] = NextCutter;
            turn++;
        }
    }

    public bool IsEveryoneAtTheMouth(MiningDive miner) => OthersThan(miner).All(m => m.HasReachedMouth);

    public bool IsCovered(MiningDive cutter, CutTarget target) => OthersThan(cutter).All(m => target.Equals(m.GuardedTarget) || (m.IsGuard && !m.IsNear(cutter)));

    /// <summary>The one that a guard should stay with, or null if there's nobody left.</summary>
    public MiningDive WardOf(MiningDive guard)
    {
        var others = members.Where(m => !m.IsGuard && m.IsTakingPart).ToList();
        return others.Count == 0 ? null : others[members.Where(m => m.IsGuard).ToList().IndexOf(guard) % others.Count];
    }

    /// <summary>Whose turn it is to cut, or null if nobody can.</summary>
    public MiningDive NextCutter
    {
        get
        {
            var able = members.Where(m => m.IsTakingPart && Cutter.HasCutter(m.Diver)).ToList();
            return able.Count > 0 ? able[turn % able.Count] : null;
        }
    }

    public void Arrive() => arrivalTime ??= now();

    /// <summary>Whether this piece is for somebody else to pick up.</summary>
    public bool IsForSomeoneElse(MiningDive miner, Item ore) =>
        mine.Vein.NextAttached != null && cutBy.TryGetValue(ore, out MiningDive other) && other != null && other != miner && other.IsTakingPart;

    /// <summary>Called when there's nothing left to cut or pick up. After a last look around, they go home.</summary>
    public void Finish()
    {
        if (members.Any(m => m.IsTakingPart && m.IsCollecting)) { finishTime = null; return; }
        finishTime ??= now() + TimeToLookAround;
        if (now() > finishTime) { GoHome("done"); }
    }
}
