using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace WorkingSalvagersAndMiners;

/// <summary>Sends the divers out when the sub has parked, and lets them get on with other things when they're back.</summary>
public abstract class DiveTeam
{
    // Set in NPCs.xml.
    private const string DiverIdentifierPrefix = "salvagediver", GuardIdentifierPrefix = "salvageguard";
    private const float DelayAfterParking = 5;
    private const float MaxParkingError = 300;
    private const float MaxDriftSpeed = 0.25f;
    private const float MaxTimeToSettle = 45;
    private const float CloseEnough = 1500;

    protected readonly Submarine sub;
    private readonly Dictionary<Character, Dive> dives = new();
    private double? departureTime, arrivalTime;
    private bool sent, hasPrepared;
    private readonly List<(Character diver, Dive dive)> all = new();
    private double sentTime, doneTime;

    private const float DelayBeforeLeaving = 10;
    private const float MaxTimeAway = 1200; // don't wait forever for someone who's lost

    /// <summary>True once everyone who's still alive is back on board, so there's nothing left to do here.</summary>
    public bool IsDone { get; private set; }

    protected DiveTeam(Submarine sub) => this.sub = sub;

    /// <summary>What to call them, such as "Salvagers".</summary>
    public abstract string Name { get; }
    /// <summary>Where they're going, such as "the wreck".</summary>
    public abstract string Place { get; }
    protected abstract string LossMessage { get; }
    /// <summary>How deep they have to go.</summary>
    protected abstract float LowestPoint { get; }

    protected abstract IEnumerable<Dive> CreateDives(List<Character> divers);

    /// <summary>Called once at the start of the round, if there are any divers.</summary>
    protected virtual void PlaceLoot() { }

    /// <summary>Called regularly from the start of the round, so that the player has a chance to get there first.</summary>
    public void Prepare()
    {
        if (hasPrepared) { return; }
        hasPrepared = true;
        int count = FindDivers().Count();
        if (count == 0) { return; }
        try { canTakePressure = Suits.Provide(sub, count, System.Math.Min(LowestPoint, sub.WorldPosition.Y)); }
        catch (System.Exception e) { Plugin.LogError("Couldn't check the diving suits", e); }
        try { PlaceLoot(); }
        catch (System.Exception e) { Plugin.LogError("Couldn't place the extra salvage", e); }
    }

    private bool canTakePressure = true;

    // The ones who do the work first.
    private IEnumerable<Character> FindDivers() => Character.CharacterList.Where(c =>
        c.Submarine == sub && !c.IsDead && c.AIController is HumanAIController &&
        c.HumanPrefab != null && (c.HumanPrefab.Identifier.StartsWith(DiverIdentifierPrefix) || IsGuard(c))).OrderBy(IsGuard);

    public static bool IsGuard(Character character) => character.HumanPrefab?.Identifier.StartsWith(GuardIdentifierPrefix) ?? false;

    private void CheckIfDone()
    {
        // If nobody could be sent out, there's nobody to wait for either, so they just leave.
        if (!sent || IsDone) { return; }
        double now = Timing.TotalTimeUnpaused;
        bool isWaiting = all.Any(d => !d.diver.Removed && !d.diver.IsDead && !d.dive.IsHome && !IsUnconsciousOnBoard(d.diver));
        if (isWaiting && now < sentTime + MaxTimeAway) { doneTime = 0; return; }
        if (doneTime == 0) { doneTime = now + DelayBeforeLeaving; }
        if (now < doneTime) { return; }
        IsDone = true;
        // The dive is over for them too. If they wake up, they can go back to their usual work.
        foreach (Character diver in dives.Keys.Where(IsUnconsciousOnBoard).ToList())
        {
            Plugin.Log($"{diver.Name} is unconscious, but back on the sub.");
            Release(diver);
        }
        // Someone who dies after getting back wasn't lost out there.
        if (all.Count > 0 && all.All(d => d.dive.IsLost && !d.dive.IsHome)) { ReportLoss(); }
    }

    /// <summary>For the log.</summary>
    public string Describe() => !sent ? "The divers hadn't left yet" :
        $"Divers and guards: {all.Count(d => d.dive.IsHome)} of {all.Count} back, {all.Count(d => d.diver.IsDead)} dead";

    // There's no point in waiting for them outside a cave or a wreck.
    private bool IsUnconsciousOnBoard(Character diver) => !diver.Removed && !diver.IsDead && diver.IsIncapacitated && diver.Submarine == sub;

    private void Release(Character diver)
    {
        dives.Remove(diver, out Dive dive);
        diver.ForceOffensiveCombatBehavior = false;
        if (diver.AIController is HumanAIController ai && ai.ObjectiveManager.ForcedOrder == dive) { ai.ObjectiveManager.ClearForcedOrder(); }
    }

    // Let the player know, because it's a hint about what's waiting in that wreck.
    private void ReportLoss()
    {
        Character speaker = Character.CharacterList.Where(c => c.Submarine == sub && !c.IsDead && !c.IsIncapacitated && c.IsHuman)
            .OrderByDescending(c => c.HasJob("captain")).FirstOrDefault();
        if (speaker == null) { return; }
        Multiplayer.Broadcast(speaker, LossMessage);
        Plugin.Log("All divers are lost.");
    }

    /// <summary>Called regularly once the sub has arrived.</summary>
    public void Update(float distanceToSpot)
    {
        if (!sent)
        {
            // Wait until the sub has settled down.
            arrivalTime ??= Timing.TotalTimeUnpaused;
            bool isSettled = distanceToSpot < MaxParkingError && sub.Velocity.Length() < MaxDriftSpeed;
            // There may be a current that keeps them moving.
            if (!isSettled && (Timing.TotalTimeUnpaused < arrivalTime + MaxTimeToSettle || distanceToSpot > CloseEnough)) { departureTime = null; return; }
            departureTime ??= Timing.TotalTimeUnpaused + DelayAfterParking;
            if (Timing.TotalTimeUnpaused < departureTime) { return; }
            sent = true;
            try { Send(); }
            catch (System.Exception e) { Plugin.LogError("Couldn't send the divers out", e); }
        }
        foreach (var (diver, dive) in dives.ToList())
        {
            if (!diver.Removed && !diver.IsDead && !dive.Finished) { continue; }
            if (diver.IsDead) { Plugin.Log($"{diver.Name} died."); }
            Release(diver);
        }
        CheckIfDone();
    }

    private void Send()
    {
        sentTime = Timing.TotalTimeUnpaused;
        var divers = FindDivers().Where(c => !c.IsIncapacitated).ToList();
        if (divers.All(IsGuard)) { Plugin.Log("There are no divers on board."); return; }
        if (!canTakePressure) { Plugin.Log("It's too deep there for any diving suit, so nobody's going out."); return; }
        int guards = divers.Count(IsGuard);
        if (guards > 0) { Plugin.Log($"{guards} armed {(guards == 1 ? "guard is" : "guards are")} coming along."); }

        List<Dive> team = CreateDives(divers).ToList();
        Dive.LineUp(team);
        foreach (Dive dive in team)
        {
            Character diver = dive.Diver;
            dives.Add(diver, dive);
            all.Add((diver, dive));
            ManagerOf(diver).SetForcedOrder(dive);
            // Otherwise they swim straight away from any enemy, even into a dead end, and never hold their ground.
            diver.ForceOffensiveCombatBehavior = true;
        }
    }

    protected static AIObjectiveManager ManagerOf(Character diver) => ((HumanAIController)diver.AIController).ObjectiveManager;

    public static Dive GetDive(Character character) =>
        (character?.AIController as HumanAIController)?.ObjectiveManager?.ForcedOrder is Dive { Finished: false } dive ? dive : null;
}

/// <summary>Divers who search a wreck.</summary>
public sealed class SalvageTeam : DiveTeam
{
    private readonly Submarine wreck;
    private readonly Loot loot;

    public override string Name => "Salvagers";
    public override string Place => "the wreck";
    protected override string LossMessage => "To anyone listening: we've lost our divers in that wreck. Whatever's in there, it can keep it. We're leaving.";

    public SalvageTeam(Submarine sub, Submarine wreck) : base(sub)
    {
        this.wreck = wreck;
        loot = new Loot(wreck);
    }

    protected override void PlaceLoot() => loot.Place();
    protected override float LowestPoint => wreck.WorldPosition.Y + wreck.Borders.Y - wreck.Borders.Height;

    protected override IEnumerable<Dive> CreateDives(List<Character> divers)
    {
        // The one with the cutter decides where they can get in.
        Character cutter = divers.FirstOrDefault(Cutter.HasCutter);
        List<Entrance> entrances = Routes.FindEntrances(wreck, sub, cutter ?? divers[0], canCut: cutter != null);
        Plugin.Log($"{divers.Count} divers are going out. The wreck has {entrances.Count} ways in" +
            (entrances.Count > 0 ? $", and {entrances[0].Rooms.Count} rooms can be reached from the best one." : "."));
        var party = new SearchParty(entrances, () => Timing.TotalTimeUnpaused);
        return divers.Select(d => new SalvageDive(d, ManagerOf(d), sub, wreck, party, loot)).ToList();
    }
}

/// <summary>Divers who get ore from a cave.</summary>
public sealed class MiningTeam : DiveTeam
{
    private readonly Mine mine;

    public override string Name => "Miners";
    public override string Place => "the cave";
    protected override string LossMessage => "To anyone listening: we've lost our divers in that cave. The ore isn't worth it. We're leaving.";

    public MiningTeam(Submarine sub, Mine mine) : base(sub) => this.mine = mine;

    protected override void PlaceLoot() => mine.Vein.Spawn();
    protected override float LowestPoint => mine.Bottom;

    protected override IEnumerable<Dive> CreateDives(List<Character> divers)
    {
        Plugin.Log($"{divers.Count} divers are going out to the cave.");
        var party = new MiningParty(mine, () => Timing.TotalTimeUnpaused);
        return divers.Select(d => new MiningDive(d, ManagerOf(d), sub, mine, party)).ToList();
    }
}

// Divers have a job to do. Don't let the captain send them to fix something in the middle of it.
[HarmonyPatch(typeof(ShipCommandManager))]
public static class LeaveDiversAlone
{
    [HarmonyPostfix, HarmonyPatch(nameof(ShipCommandManager.AbleToTakeOrder))]
    public static void AbleToTake(Character character, ref bool __result) => __result = __result && DiveTeam.GetDive(character) == null;

    [HarmonyPostfix, HarmonyPatch(nameof(ShipCommandManager.AbleToContinueOrder))]
    public static void AbleToContinue(Character character, ref bool __result) => __result = __result && DiveTeam.GetDive(character) == null;
}

// Bots consider flooded rooms unsafe and drop everything to get out. For a diver with a working suit, that's just the workplace.
[HarmonyPatch(typeof(AIObjectiveFindSafety), "GetPriority")]
public static class StayCalmInTheWreck
{
    private const float MinCharacterOxygen = 50; // 100 = breathing normally

    public static void Postfix(AIObjectiveFindSafety __instance, Character ___character, ref float __result)
    {
        if (__result <= 0 || DiveTeam.GetDive(___character) == null || ___character.Oxygen < MinCharacterOxygen || !HumanAIController.HasDivingSuit(___character, 1)) { return; }
        __instance.Priority = 0;
        __result = 0;
    }
}
