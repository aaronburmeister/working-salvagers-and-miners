using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Plugins;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace WorkingSalvagersAndMiners;

public sealed class Plugin : IBarotraumaPlugin
{
    private static readonly IDebugConsole DebugConsole = PluginServiceProvider.GetService<IDebugConsole>();
    private static readonly IHarmonyProvider HarmonyProvider = PluginServiceProvider.GetService<IHarmonyProvider>();

    private const string AlwaysDiveCommand = "salvagersalwaysdive", MineCommand = "salvagersmine", GuardsCommand = "salvagersguards", LogCommand = "salvagerslog";
    private static bool logToConsole;

    public void Init()
    {
        ModLog.Open(SaveUtil.DefaultSaveFolder);
        ModLog.Write($"Working Salvagers and Miners v{typeof(Plugin).Assembly.GetName().Version?.ToString(3)}, Barotrauma v{GameMain.Version}, {System.Environment.OSVersion.Platform}");
        HarmonyProvider.PatchAll();
        Register(AlwaysDiveCommand,
            AlwaysDiveCommand + ": Toggles whether salvagers go to the wreck even if it's behind them. Affects the next level you load.",
            _ =>
            {
                TestSettings.AlwaysDive = !TestSettings.AlwaysDive;
                Reply(TestSettings.AlwaysDive ? "Salvagers will always go to the wreck. Reload the level to see it." : "Salvagers will skip wrecks that are behind them.");
            });
        Register(MineCommand,
            MineCommand + ": Toggles whether salvagers go mining in a cave instead, behind some ice if possible. Affects the next level you load.",
            _ =>
            {
                TestSettings.MineInstead = !TestSettings.MineInstead;
                Reply(TestSettings.MineInstead ? "Salvagers will go mining in a cave. Reload the level to see it." : "Salvagers will go to wrecks again.");
            });
        Register(GuardsCommand,
            GuardsCommand + " [1/2/3/off]: Sends the guards of a deeper biome along: 1 = Europan Ridge, 2 = Aphotic Plateau and The Great Sea, 3 = Hydrothermal Wastes. Affects the next level you load.",
            args =>
            {
                string choice = args.Length > 0 ? args[0].ToLowerInvariant() : TestSettings.GuardDifficulty == null ? "1" : "off";
                (float? difficulty, string message) = choice switch
                {
                    "1" => (15f, "One guard with an SMG will come along. Reload the level to see it."),
                    "2" => (35f, "One guard with an assault rifle or shotgun will come along. Reload the level to see it."),
                    "3" => (65f, "Two guards with assault rifles or shotguns will come along. Reload the level to see it."),
                    "off" => ((float?)null, "Guards depend on the biome again."),
                    _ => (TestSettings.GuardDifficulty, "Use 1, 2, 3 or off.")
                };
                TestSettings.GuardDifficulty = difficulty;
                Reply(message);
            }, () => new[] { new[] { "1", "2", "3", "off" } });
        Register(LogCommand,
            LogCommand + ": Toggles whether the console shows what the crews are doing. It's always in " + ModLog.Location + ", next to your saves.",
            _ =>
            {
                logToConsole = !logToConsole;
                Reply(logToConsole ? "The console shows what the crews are doing." : $"The console stays quiet. You can still find everything in {ModLog.Location}, next to your saves.");
            });
        DebugConsole.NewMessage($"Working Salvagers and Miners: loaded. The log is in {ModLog.Location}, next to your saves.");
    }

    private static void Register(string command, string help, System.Action<string[]> execute, System.Func<string[][]> getValidArgs = null) =>
#if SERVER
        // Clients who are allowed to can use it too.
        DebugConsole.RegisterCommand(command, help, CommandFlags.None, args => execute(args), (_, _, args) => execute(args), getValidArgs);
#else
        DebugConsole.RegisterCommand(command, help, CommandFlags.None, args => execute(args), getValidArgs);
#endif

    private const string Prefix = "[Working Salvagers and Miners] ";

    /// <summary>For what the crews are doing.</summary>
    internal static void Log(string message)
    {
        ModLog.Write(message);
        if (logToConsole) { DebugConsole.NewMessage(Prefix + message); }
    }

    // The answer to a command.
    private static void Reply(string message)
    {
        ModLog.Write(message);
        DebugConsole.NewMessage(Prefix + message);
    }

    internal static void LogError(string message, System.Exception e)
    {
        ModLog.Write($"ERROR: {message}: {e}");
        DebugConsole.NewMessage($"{Prefix}{message}: {e.Message} There's more about it in {ModLog.Location}, next to your saves.", Color.Red);
    }

    // Problems are often about a combination of mods.
    public void OnContentLoaded() => ModLog.Write("Mods: " + string.Join(", ", ContentPackageManager.EnabledPackages.All.Select(p => $"{p.Name} {p.ModVersion}")));

    // The game removes this plugin's Harmony patches by itself when it unloads.
    public void Dispose()
    {
        DebugConsole.DeregisterCommand(AlwaysDiveCommand);
        DebugConsole.DeregisterCommand(MineCommand);
        DebugConsole.DeregisterCommand(GuardsCommand);
        DebugConsole.DeregisterCommand(LogCommand);
    }
}

public static class TestSettings
{
    public static bool AlwaysDive;
    public static bool MineInstead;
    /// <summary>The difficulty of the biome to take the guards from, or null to use the one they're in.</summary>
    public static float? GuardDifficulty;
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
        // The server decides where they start. The clients will see the sub move there.
        if (__instance.MissionSub == null || Multiplayer.IsClient) { return; }
        bool isFlippedOnClients = ___shouldFlipSub;
        PlanVoyage(__instance, ___patrolPositions, ref ___shouldFlipSub, ref preferredSpawnPos);
        // Clients work this out by themselves, and the sub has to be the same way around for everyone.
        if (Multiplayer.IsServer) { ___shouldFlipSub = isFlippedOnClients; }
    }

    private static void PlanVoyage(SubmarineEncounterMission __instance, List<Vector2> ___patrolPositions, ref bool ___shouldFlipSub, ref Vector2 preferredSpawnPos)
    {
        Submarine sub = __instance.MissionSub;
        if (__instance.EncounterType == EncounterType.Cave || (__instance.EncounterType == EncounterType.Wreck && TestSettings.MineInstead))
        {
            try { GoMining(__instance, sub, ___patrolPositions, ref ___shouldFlipSub, ref preferredSpawnPos); }
            catch (System.Exception e) { Plugin.LogError("Couldn't send the miners to a cave", e); }
            return;
        }
        if (__instance.EncounterType != EncounterType.Wreck) { return; }

        Submarine wreck = Parking.FindWreck(preferredSpawnPos);
        Vector2 parkingSpot = preferredSpawnPos;
        if (wreck != null)
        {
            bool canTravel = Voyage.TryFindStart(__instance, sub, out Vector2 start);

            // If the wreck is behind them, they've already been there: carry on to the destination like a transport.
            if (canTravel && !TestSettings.AlwaysDive && Voyage.IsBehind(__instance, start, wreck.WorldPosition))
            {
                Vector2 end = Voyage.GetJourneyEnd(__instance);
                if (Voyage.HasRoute(sub, start, end))
                {
                    preferredSpawnPos = start;
                    ___shouldFlipSub = end.X < start.X; // face the way they're going
                    ___patrolPositions.Clear();
                    ___patrolPositions.Add(end);
                    Voyage.SetTravelingOn(sub, end, () => Loot.Stock(sub));
                    Plugin.Log("Salvagers are done with the wreck and traveling on.");
                    return;
                }
            }

            // Park on the side they arrive from, so they don't have to squeeze past the wreck.
            bool arrivesFromLeft = canTravel && start.X < wreck.WorldPosition.X;
            bool foundSpot = Parking.TryFindSpot(sub, wreck, arrivesFromLeft, out parkingSpot);
            if (!foundSpot) { parkingSpot = preferredSpawnPos; }

            if (canTravel && foundSpot && Voyage.HasRoute(sub, start, parkingSpot))
            {
                preferredSpawnPos = start;
                Plugin.Log($"Salvagers are on their way to a wreck, {Vector2.Distance(start, parkingSpot) / 100:0} m away.");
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

    private static void GoMining(SubmarineEncounterMission mission, Submarine sub, List<Vector2> patrolPositions, ref bool shouldFlipSub, ref Vector2 spawnPos)
    {
        bool isTest = TestSettings.AlwaysDive || TestSettings.MineInstead;
        bool canTravel = Voyage.TryFindStart(mission, sub, out Vector2 start);
        Vector2 end = Voyage.GetJourneyEnd(mission);
        // Whether there's still a cave ahead of them.
        Mine mine = Mine.Find(sub, canTravel ? start : null, preferIce: TestSettings.MineInstead,
            isOnTheWay: spot => isTest || !canTravel || !Voyage.IsBehind(mission, start, spot));
        patrolPositions.Clear();
        if (mine == null && canTravel && Voyage.HasRoute(sub, start, end))
        {
            spawnPos = start;
            shouldFlipSub = end.X < start.X;
            patrolPositions.Add(end);
            Voyage.SetTravelingOn(sub, end, () => Vein.Stock(sub));
            Plugin.Log("Miners are done with the cave and traveling on.");
            return;
        }
        if (mine == null)
        {
            patrolPositions.Add(spawnPos);
            Plugin.Log("Miners couldn't find a cave that they can get to.");
            return;
        }
        spawnPos = canTravel ? start : mine.Spot;
        shouldFlipSub = mine.Spot.X < spawnPos.X || (!canTravel && mine.Mouth.X < spawnPos.X);
        patrolPositions.Add(mine.Spot);
        Voyage.SetParkingSpot(sub, mine, end);
        Plugin.Log($"Miners are on their way to a cave, {Vector2.Distance(spawnPos, mine.Spot) / 100:0} m away.");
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
        DescribeLevel(__instance);
        if (___shipCommandManager != null && Voyage.HasDestination(__instance.MissionSub))
        {
            ___shipCommandManager.AllowPatrolling = true;
            Voyage.SetCommander(__instance.MissionSub, ___shipCommandManager);
        }
    }

    // Makes it possible to look at the same level again.
    private static void DescribeLevel(SubmarineEncounterMission mission)
    {
        LevelData level = Level.Loaded?.LevelData;
        string wrecks = string.Join(", ", Submarine.Loaded.Where(s => s.Info.IsWreck).Select(s => s.Info.Name));
        ModLog.Write($"--- {mission.EncounterType} encounter: {mission.Prefab.Identifier}, {mission.MissionSub?.Info.Name} in {level?.Biome?.Identifier.Value}, difficulty {level?.Difficulty:0}, level seed {level?.Seed}, wrecks: {(wrecks.Length > 0 ? wrecks : "none")}");
    }
}

// Before the sub is gone. Says how far they got, because it's easy to leave before they're done.
[HarmonyPatch(typeof(SubmarineEncounterMission), "EndMissionSpecific")]
public static class DescribeEnd
{
    public static void Prefix(SubmarineEncounterMission __instance)
    {
        try
        {
            if (Voyage.Describe(__instance.MissionSub) is { } state) { Plugin.Log($"The level has ended. {state}"); }
        }
        catch (System.Exception e) { Plugin.LogError("Couldn't describe how far they got", e); }
    }
}

// Steer for them, by moving the spot that the "maintain position" mode heads for. That's also how they park.
[HarmonyPatch(typeof(Steering), nameof(Steering.SetDestinationTactical))]
public static class SteerForThem
{
    public static bool Prefix(Steering __instance, Vector2? targetPosition, ref Vector2? ___aiTacticalTarget, ref bool ___navigateTactically)
    {
        // The target is omitted when the captain keeps following an earlier order.
        Vector2? target = targetPosition ?? ___aiTacticalTarget;
        if (target == null || !Voyage.TrySteer(__instance.ControlledSub, target.Value, out Vector2 spot)) { return true; }

        // Remember the target, like the original does. The captain only mentions it now and then, and without one, the autopilot goes to the start of the level.
        ___aiTacticalTarget = target;
        ___navigateTactically = true;
        __instance.LevelStartSelected = false;
        __instance.LevelEndSelected = false;
        __instance.AutoPilot = true;
        __instance.MaintainPos = true;
        __instance.PosToMaintain = spot;
        return false;
    }
}

// The captain only sends people to the guns when there are enemies around. At the guns, they do shoot at ice spikes, but nobody's there.
[HarmonyPatch]
public static class ShootSpikesInTheWay
{
    private const float MaxDistance = 8000;
    private const float Importance = 60; // less than steering

    public static System.Reflection.MethodBase TargetMethod() =>
        AccessTools.DeclaredMethod(AccessTools.TypeByName("Barotrauma.ShipIssueWorkerOperateWeapons"), "CalculateImportanceSpecific");

    public static void Postfix(ShipIssueWorker __instance)
    {
        if (__instance.TargetItem is not { Submarine: { } sub } gun || Voyage.GetSpikeInTheWay(sub) is not { } spike) { return; }
        Vector2 target = Navigator.PointOn(spike, gun.WorldPosition);
        if (Vector2.Distance(target, gun.WorldPosition) > MaxDistance) { return; }
        if (__instance.TargetItemComponent is Turret turret && !turret.IsWithinAimingRadius(target)) { return; }
        __instance.Importance = System.Math.Max(__instance.Importance, Importance);
    }
}
