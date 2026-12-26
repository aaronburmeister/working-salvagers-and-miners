using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace WorkingSalvagersAndMiners;

/// <summary>
/// Stops the bleeding, for themselves and for whoever's next to them. The game leaves that to medics, and they usually don't go outside.
/// </summary>
public sealed class FirstAid
{
    private const float Reach = 180;
    private const double Interval = 1.5;

    // What helps, how bad it has to be, and how much of it one of them takes away in how much time if you aren't a medic.
    private sealed record Treatment(string Affliction, string[] Items, float Threshold, float Effect, double Duration);
    private static readonly Treatment[] Treatments =
    {
        new("bleeding", new[] { "antibleeding1", "antibleeding2" }, 10, 22, 20),
        new("bloodloss", new[] { "antibloodloss1" }, 25, 12, 10)
    };

    // They work slowly. Without this, they'd use up everything at once.
    private sealed class Applied { public readonly List<double> Until = new(); }
    private static readonly ConditionalWeakTable<Affliction, Applied> AppliedTo = new();

    private readonly Character character;
    private double nextTime;

    public FirstAid(Character character) => this.character = character;

    /// <summary>Uses one bandage or the like on whoever needs it, if anyone.</summary>
    public void Give(IEnumerable<Character> team, double now)
    {
        if (now < nextTime || character.IsIncapacitated) { return; }
        nextTime = now + Interval;
        foreach (Character patient in team.Where(IsNear).OrderByDescending(p => p.IsIncapacitated).ThenByDescending(p => p == character))
        {
            if (FindTreatment(patient, now) is not { } found) { continue; }
            var (affliction, treatment, item) = found;
            item.ApplyTreatment(character, patient, patient.CharacterHealth.GetAfflictionLimb(affliction));
            AppliedTo.GetValue(affliction, _ => new Applied()).Until.Add(now + treatment.Duration);
            string who = patient == character ? "their own" : $"{patient.Name}'s";
            Plugin.Log(treatment.Affliction == "bleeding" ? $"{character.Name} is bandaging {who} wounds." : $"{character.Name} is treating {who} blood loss.");
            return;
        }
    }

    /// <summary>Whether it's worth staying with someone who's unconscious, because there's something left to use, or something that's still working.</summary>
    public bool CanStillHelp(Character patient, double now) => !patient.IsDead && !patient.Removed && IsNear(patient) &&
        (FindTreatment(patient, now) != null || patient.CharacterHealth.GetAllAfflictions().Any(a => CountActive(a, now) > 0));

    private bool IsNear(Character patient) => !patient.IsDead && !patient.Removed && (patient == character ||
        (Vector2.Distance(patient.WorldPosition, character.WorldPosition) < Reach && patient.Submarine == character.Submarine &&
        (patient.CurrentHull == character.CurrentHull && patient.CurrentHull != null || SwimRoute.IsClear(character.WorldPosition, patient.WorldPosition))));

    private (Affliction, Treatment, Item)? FindTreatment(Character patient, double now)
    {
        foreach (Treatment treatment in Treatments)
        {
            Affliction worst = patient.CharacterHealth.GetAllAfflictions().Where(a => a.Prefab.AfflictionType == treatment.Affliction)
                .Where(a => StillNeeds(a.Strength, CountActive(a, now), treatment.Threshold, treatment.Effect)).MaxBy(a => a.Strength);
            if (worst == null) { continue; }
            if (FindItem(character, treatment) is { } item) { return (worst, treatment, item); }
            // Someone who's out cold can't object to having their own bandages used.
            if (patient.IsIncapacitated && FindItem(patient, treatment) is { } theirs) { return (worst, treatment, theirs); }
        }
        return null;
    }

    public static bool StillNeeds(float strength, int active, float threshold, float effect) => strength - active * effect > threshold;

    private static int CountActive(Affliction affliction, double now)
    {
        if (!AppliedTo.TryGetValue(affliction, out Applied applied)) { return 0; }
        applied.Until.RemoveAll(t => t < now);
        return applied.Until.Count;
    }

    private static Item FindItem(Character owner, Treatment treatment) =>
        owner.Inventory?.AllItems.FirstOrDefault(i => !i.Removed && i.Condition > 0 && treatment.Items.Contains(i.Prefab.Identifier.Value));
}
