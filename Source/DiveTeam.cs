using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace SalvagersFindWrecks;

/// <summary>Sends the divers out when the sub has parked, and lets them get on with other things when they're back.</summary>
public sealed class DiveTeam
{
    // Set in NPCs.xml in the "Working Salvagers and Miners" mod.
    private const string DiverIdentifierPrefix = "salvagediver";
    private const float DelayAfterParking = 8;
    private const float MaxParkingError = 600;

    private readonly Submarine sub, wreck;
    private readonly Dictionary<Character, SalvageDive> dives = new();
    private double? departureTime;
    private bool sent;

    public DiveTeam(Submarine sub, Submarine wreck)
    {
        this.sub = sub;
        this.wreck = wreck;
    }

    /// <summary>Called regularly while the sub is parked.</summary>
    public void Update(float distanceToSpot)
    {
        if (!sent)
        {
            // Wait until the sub has settled down.
            if (distanceToSpot > MaxParkingError) { departureTime = null; return; }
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
            dives.Remove(diver);
            diver.ForceOffensiveCombatBehavior = false;
            if (diver.AIController is HumanAIController ai && ai.ObjectiveManager.ForcedOrder == dive) { ai.ObjectiveManager.ClearForcedOrder(); }
        }
    }

    private void Send()
    {
        var divers = Character.CharacterList.Where(c =>
            c.Submarine == sub && !c.IsDead && !c.IsIncapacitated && c.AIController is HumanAIController &&
            c.HumanPrefab != null && c.HumanPrefab.Identifier.StartsWith(DiverIdentifierPrefix)).ToList();
        if (divers.Count == 0) { Plugin.Log("There are no divers on board."); return; }

        // The one with the cutter decides where they can get in.
        Character cutter = divers.FirstOrDefault(DoorCutter.HasCutter);
        List<Entrance> entrances = Routes.FindEntrances(wreck, sub, cutter ?? divers[0], canCut: cutter != null);
        Plugin.Log($"{divers.Count} divers are going out. The wreck has {entrances.Count} ways in" +
            (entrances.Count > 0 ? $", and {entrances[0].Rooms.Count} rooms can be reached from the best one." : "."));
        var party = new SearchParty(entrances, () => Timing.TotalTimeUnpaused);
        for (int i = 0; i < divers.Count; i++)
        {
            var manager = ((HumanAIController)divers[i].AIController).ObjectiveManager;
            var dive = new SalvageDive(divers[i], manager, sub, wreck, party);
            dives.Add(divers[i], dive);
            manager.SetForcedOrder(dive);
            // Otherwise they swim straight away from any enemy, even into a dead end, and never hold their ground.
            divers[i].ForceOffensiveCombatBehavior = true;
        }
    }

    public static SalvageDive GetDive(Character character) =>
        (character?.AIController as HumanAIController)?.ObjectiveManager?.ForcedOrder is SalvageDive { Finished: false } dive ? dive : null;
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
