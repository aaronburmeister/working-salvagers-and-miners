using System.Collections.Generic;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Plugins;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace SalvagersFindWrecks;

public sealed class Plugin : IBarotraumaPlugin
{
    private static readonly IDebugConsole DebugConsole = PluginServiceProvider.GetService<IDebugConsole>();
    private static readonly IHarmonyProvider HarmonyProvider = PluginServiceProvider.GetService<IHarmonyProvider>();

    private const string AlwaysDiveCommand = "salvagersalwaysdive";

    public void Init()
    {
        HarmonyProvider.PatchAll();
        DebugConsole.RegisterCommand(AlwaysDiveCommand,
            AlwaysDiveCommand + ": Toggles whether salvagers go to the wreck even if it's behind them. Affects the next level you load.",
            CommandFlags.DoNotRelayToServer, _ =>
            {
                TestSettings.AlwaysDive = !TestSettings.AlwaysDive;
                Log(TestSettings.AlwaysDive ? "Salvagers will always go to the wreck. Reload the level to see it." : "Salvagers will skip wrecks that are behind them.");
            });
        DebugConsole.NewMessage("Salvagers Find Wrecks: loaded.");
    }

    internal static void Log(string message) => DebugConsole.NewMessage("[Salvagers Find Wrecks] " + message);

    internal static void LogError(string message, System.Exception e) => DebugConsole.NewMessage($"[Salvagers Find Wrecks] {message}: {e}", Color.Red);

    public void OnContentLoaded() { }

    // The game removes this plugin's Harmony patches by itself when it unloads.
    public void Dispose() => DebugConsole.DeregisterCommand(AlwaysDiveCommand);
}

public static class TestSettings
{
    public static bool AlwaysDive;
}

// Remembers when the game is choosing where an NPC encounter sub should spawn.
[HarmonyPatch(typeof(SubmarineEncounterMission), "CreateMissionPositions")]
public static class EncounterPositionScope
{
    internal static bool Active;

    public static void Prefix() => Active = true;

    // The game parks the sub touching the wreck and tells the captain to hold position at the wreck's center.
    // Instead: start them partway through the level, matching the map, and send them to a spot next to the wreck
    // (or onward, if they have already passed it).
    public static void Postfix(SubmarineEncounterMission __instance, List<Vector2> ___patrolPositions, ref bool ___shouldFlipSub, ref Vector2 preferredSpawnPos)
    {
        Submarine sub = __instance.MissionSub;
        if (__instance.EncounterType != EncounterType.Wreck || sub == null) { return; }

        Submarine wreck = Parking.FindWreck(preferredSpawnPos);
        Vector2 parkingSpot = preferredSpawnPos;
        if (wreck != null)
        {
            bool canTravel = Voyage.TryFindStart(__instance, sub, out Vector2 start);

            // If the wreck is behind them, they've already been there: carry on to the destination like a transport.
            if (canTravel && !TestSettings.AlwaysDive && Voyage.IsBehind(__instance, start, wreck.WorldPosition))
            {
                Vector2 end = Voyage.GetJourneyEnd(__instance);
                if (Voyage.HasRoute(start, end))
                {
                    preferredSpawnPos = start;
                    ___shouldFlipSub = end.X < start.X; // face the way they're going
                    ___patrolPositions.Clear();
                    ___patrolPositions.Add(end);
                    Voyage.SetTravelingOn(sub);
                    Plugin.Log("Salvagers are done with the wreck and traveling on.");
                    return;
                }
            }

            // Park on the side they arrive from, so they don't have to squeeze past the wreck.
            bool arrivesFromLeft = canTravel && start.X < wreck.WorldPosition.X;
            bool foundSpot = Parking.TryFindSpot(sub, wreck, arrivesFromLeft, out parkingSpot);
            if (!foundSpot) { parkingSpot = preferredSpawnPos; }

            if (canTravel && foundSpot && Voyage.HasRoute(start, parkingSpot))
            {
                preferredSpawnPos = start;
                Plugin.Log($"Salvagers are on their way to a wreck, {Vector2.Distance(start, parkingSpot):0} units away.");
            }
            else
            {
                preferredSpawnPos = parkingSpot;
                Plugin.Log("Salvagers couldn't find a route to the wreck, so they start next to it.");
            }
            ___shouldFlipSub = wreck.WorldPosition.X < preferredSpawnPos.X; // face the wreck
            Voyage.SetParkingSpot(sub, wreck, parkingSpot, Voyage.GetJourneyEnd(__instance));
        }
        ___patrolPositions.Clear();
        ___patrolPositions.Add(parkingSpot);
    }

    // A finalizer runs even if the original method throws, so the flag can't get stuck on.
    public static void Finalizer() => Active = false;
}

// The game ignores wrecks closer to the player than 30% of the level's width, and if none are left,
// it spawns the sub at the level exit instead. While placing an encounter sub that wants a wreck,
// drop that rule. (Wrecks themselves are never generated within 10,000 units of the level start.)
[HarmonyPatch]
public static class AllowNearbyWrecks
{
    public static IEnumerable<System.Reflection.MethodBase> TargetMethods()
    {
        foreach (var method in AccessTools.GetDeclaredMethods(typeof(Level)))
        {
            if (method.Name == nameof(Level.TryGetInterestingPosition)) { yield return method; }
        }
    }

    public static void Prefix(Level.PositionType positionType, ref float minDistFromSubs)
    {
        if (EncounterPositionScope.Active && positionType == Level.PositionType.Wreck)
        {
            minDistFromSubs = 0.0f;
        }
    }
}

// The game only lets the captains of patrols and transports steer. Wreck crews are told to stay stationary,
// so nobody would even take the helm.
[HarmonyPatch(typeof(SubmarineEncounterMission), "InitShipCommandManager")]
public static class AllowSteering
{
    public static void Postfix(SubmarineEncounterMission __instance, ShipCommandManager ___shipCommandManager)
    {
        if (___shipCommandManager != null && Voyage.HasDestination(__instance.MissionSub))
        {
            ___shipCommandManager.AllowPatrolling = true;
            Voyage.SetCommander(__instance.MissionSub, ___shipCommandManager);
        }
    }
}

// The autopilot only follows waypoints, so on its own it would stop at whichever one is nearest to the parking spot.
// Once the salvagers are close and nothing is in the way, switch to the "maintain position" mode at the exact spot.
[HarmonyPatch(typeof(Steering), nameof(Steering.SetDestinationTactical))]
public static class ParkOnArrival
{
    public static bool Prefix(Steering __instance, Vector2? targetPosition, Vector2? ___aiTacticalTarget)
    {
        // The target is omitted when the captain keeps following an earlier order.
        Vector2? target = targetPosition ?? ___aiTacticalTarget;
        if (target == null || !Voyage.ShouldPark(__instance.ControlledSub, target.Value, out Vector2 spot)) { return true; }

        __instance.AutoPilot = true;
        __instance.MaintainPos = true;
        __instance.PosToMaintain = spot;
        return false;
    }
}
