using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace WorkingSalvagersAndMiners;

/// <summary>
/// What every trip into the water has in common: getting out of the sub, watching out for each other, and storing what they found.
/// Based on the game's "explore outside" objective (what outpost dwellers do when they go fishing), because several
/// parts of the bot AI check for that type to decide that it's fine for a bot to be out in the water.
/// </summary>
public abstract class Dive : AIObjectiveExploreOutside
{
    protected const float MaxTimeOutside = 660;
    protected const float MinOxygen = 25; // percent left in the tank
    private const float MinHealth = 35;
    protected const float RetryReturnDelay = 3;
    private const float MaxTimePerExit = 60; // not counting the time it takes to get a diving suit
    private const float MinTimeOutsideHull = 0.3f;
    private const float MaxPushOffTime = 8;
    private const float MaxPushOffDistance = 400; // from the waypoint outside
    private const float LookInterval = 1;
    private const float MaxHelpDistance = 1200;
    private const float MaxUnloadingTime = 60;
    private const int MaxTriesToLeave = 2;
    protected const float ArrivedDistance = 90;
    private const float RouteInterval = 0.5f;

    protected readonly Submarine home;
    protected readonly HashSet<Item> collected = new();
    protected List<Exit> exits; // of the sub or wreck they're leaving, the ones that are left to try
    protected Exit homeExit;
    protected AIObjectiveGoTo goTo;
    protected AIObjective goHome;
    protected double? leftHomeTime;
    private float exitTimer, outsideHullTimer, pushOffTimer, lookTimer, unloadTimer;
    protected bool isPushingOff, isSwimming;
    private int failedToLeave;
    private List<Item> cabinets;

    /// <summary>True once the diver is back home or has given up. Unlike IsCompleted, it survives <see cref="Reset"/>.</summary>
    public bool Finished { get; protected set; }

    public override Identifier Identifier { get; set; } = "salvage dive".ToIdentifier();
    public override bool KeepDivingGearOn => !Finished;
    // Otherwise they refuse to go anywhere near a flooded room.
    public override bool IgnoreUnsafeHulls => true;

    public Character Diver => character;
    public string Name => character.Name;
    /// <summary>Whether they're here to protect the others, instead of doing any work.</summary>
    public bool IsGuard { get; }
    /// <summary>Their place in line, starting at 0.</summary>
    protected int Rank { get; private set; }
    private List<Dive> team = new();
    private readonly SwimOrder order = new();
    private Airlock airlock; // the one they leave through
    private WayPoint airlockExit;
    private bool isWaitingInAirlock;
    private double? backInAirlockSince, helpingSince;
    private readonly FirstAid firstAid;

    /// <summary>Lines them up, for whenever they swim somewhere together.</summary>
    public static void LineUp(IEnumerable<Dive> dives)
    {
        var team = SwimOrder.Sort(dives, d => d.IsGuard);
        for (int i = 0; i < team.Count; i++) { (team[i].team, team[i].Rank) = (team, i); }
    }

    private bool IsInWater => !Finished && !character.Removed && !character.IsDead && character.Submarine != home;
    protected Vector2 Velocity => ConvertUnits.ToDisplayUnits(character.AnimController.Collider.LinearVelocity);
    private float Speed => Velocity.Length();

    /// <summary>Whether they should let the ones ahead of them get a bit further first.</summary>
    protected bool ShouldWaitInLine(float deltaTime) => order.ShouldWait(character.WorldPosition,
        team.Take(Rank).Where(d => d.IsInWater).Select(d => (d.character.WorldPosition, d.Speed)), deltaTime);

    private const float ElbowRoom = 100;
    protected const float WaitingRadius = 220;

    /// <summary>Floats around a place, without getting in each other's way.</summary>
    protected void WaitAt(Vector2 spot)
    {
        Vector2 position = character.WorldPosition;
        if (Vector2.Distance(position, spot) > WaitingRadius) { Steer(spot - position); return; }
        Vector2 direction = Vector2.Zero;
        foreach (Dive other in team.Where(d => d != this && d.IsInWater))
        {
            Vector2 away = position - other.character.WorldPosition;
            if (away.Length() > ElbowRoom) { continue; }
            // If they're in exactly the same place, they still have to go in different directions.
            direction += away.Length() > 10 ? Vector2.Normalize(away) : new Vector2(MathF.Cos(Rank * 1.6f), MathF.Sin(Rank * 1.6f));
        }
        if (direction.LengthSquared() > 0.01f)
        {
            direction.Normalize();
            Vector2 goal = position + direction * ElbowRoom;
            if (Vector2.Distance(goal, spot) < WaitingRadius && SwimRoute.IsClear(position, goal)) { Steer(direction * 100); return; }
        }
        Steer(Vector2.Zero);
    }

    protected bool IsBadlyHurt => character.HealthPercentage < MinHealth;
    public bool IsLost => leftHomeTime != null && !Finished && (character.Removed || character.IsDead);
    /// <summary>False once they're on their way home, or if they can't go on.</summary>
    public abstract bool IsTakingPart { get; }
    /// <summary>Whether the sub can leave without leaving them behind.</summary>
    public abstract bool IsHome { get; }
    /// <summary>The sub or wreck that they're trying to get out of at the moment, if any.</summary>
    protected abstract Submarine SubToLeave { get; }
    protected abstract IEnumerable<Dive> OtherDives { get; }
    protected abstract bool IsInside { get; }

    protected Dive(Character character, AIObjectiveManager objectiveManager, Submarine home)
        : base(character, objectiveManager, priorityModifier: 1)
    {
        this.home = home;
        firstAid = new FirstAid(character);
        IsGuard = DiveTeam.IsGuard(character);
    }

    private const float SwapOxygen = 12; // percent left in the tank

    /// <summary>What's left in the tank in their suit and in spare ones, in percent of a full tank. 0 if they aren't wearing a suit.</summary>
    protected float OxygenLeft =>
        HumanAIController.HasDivingSuit(character, 0.1f) ? TankOf(WornSuit).ConditionPercentage + SpareTanks.Sum(t => t.ConditionPercentage) : 0;

    private Item WornSuit => HumanAIController.HasDivingSuit(character, out Item suit, requireOxygenTank: false) ? suit : null;
    private static Item TankOf(Item suit) => suit?.OwnInventory?.AllItems.FirstOrDefault(i => i.HasTag(Tags.OxygenSource));
    private IEnumerable<Item> SpareTanks => character.Inventory.AllItems.Where(i => i.HasTag(Tags.OxygenSource) && i.ParentInventory == character.Inventory && i.Condition > 0);

    // Gas in caves only drains the tank in the suit, so spares are still full.
    protected void CheckOxygen()
    {
        if (WornSuit is not { OwnInventory: { } container } suit) { return; }
        Item old = TankOf(suit);
        if (old != null && old.ConditionPercentage > SwapOxygen) { return; }
        Item spare = SpareTanks.OrderByDescending(t => t.ConditionPercentage).FirstOrDefault();
        if (spare == null || spare.ConditionPercentage <= SwapOxygen) { return; }
        old?.Drop(character);
        if (!container.TryPutItem(spare, character)) { return; }
        // Keep the empty one, if there's room. They can be refilled.
        if (old != null) { character.Inventory.TryPutItem(old, character, AnySlot); }
        Log("switched to a fresh oxygen tank.");
    }

    public override void Update(float deltaTime)
    {
        base.Update(deltaTime);
        // Not in the middle of a fight.
        if (Finished || objectiveManager.CurrentObjective != this) { return; }
        try { firstAid.Give(team.Select(d => d.character), Timing.TotalTimeUnpaused); }
        catch (Exception e)
        {
            if (!hasFailedToHelp) { Plugin.LogError($"{character.Name} couldn't give first aid", e); }
            hasFailedToHelp = true;
        }
    }

    private static bool hasFailedToHelp; // only report it once

    /// <summary>Does the next step of the dive.</summary>
    protected abstract void Continue(float deltaTime);

    protected abstract void ResetProgress();

    // Only called while there's no subobjective to work on, so any that are left over here are stale.
    protected override void Act(float deltaTime)
    {
        goTo = null;
        goHome = null;
        try { Continue(deltaTime); }
        catch (Exception e)
        {
            // Better to have a confused diver than a crashed game.
            Plugin.LogError($"{character.Name} had to give up on the dive", e);
            Finished = true;
        }
    }

    // Returns true once they're out.
    protected bool TryLeaveHome(float deltaTime)
    {
        if (character.Submarine != home)
        {
            Log("is out of the sub.");
            failedToLeave = 0;
            homeExit = exits?.FirstOrDefault() ?? homeExit;
            StopLeaving();
            if (airlock != null && !team.Any(d => d.IsUp && d.character.CurrentHull == airlock.Room)) { airlock.ShutOuterDoors(); }
            return true;
        }
        if (isWaitingInAirlock) { StandInAirlock(); return false; }
        Leave(home, null, deltaTime, onFailed: () =>
        {
            Log("can't find a way out of the sub.");
            Finished = true;
        });
        return false;
    }

    private bool IsUp => !Finished && !character.Removed && !character.IsDead && !character.IsIncapacitated;

    // Everyone uses the same one, so that they can wait for each other.
    private Airlock AirlockAt(WayPoint exit)
    {
        if (airlockExit == exit) { return airlock; }
        airlockExit = exit;
        Dive other = team.FirstOrDefault(d => d != this && d.airlockExit == exit);
        return airlock = other != null ? other.airlock : Airlock.Find(home, exit);
    }

    private bool ShouldWaitToLeave()
    {
        if (SubToLeave != home || character.Submarine != home || exits is not { Count: > 0 }) { return false; }
        if (AirlockAt(exits[0].Outside) is not { } here || character.CurrentHull != here.Room) { return false; }
        bool isEveryoneHere = team.Where(d => d.IsUp && d.SubToLeave == home && d.character.Submarine == home).All(d => d.character.CurrentHull == here.Room);
        return here.ShouldWaitToLeave(isEveryoneHere, Timing.TotalTimeUnpaused);
    }

    /// <summary>On the way back in, this lets the others catch up and the water get pumped out. Returns true for as long as that takes.</summary>
    protected bool WaitToEnter()
    {
        if (homeExit == null || AirlockAt(homeExit.Outside) is not { } here || character.CurrentHull != here.Room) { return false; }
        backInAirlockSince ??= Timing.TotalTimeUnpaused;
        bool isEveryoneHere = team.All(d => !d.IsUp || d.leftHomeTime == null || d.character.Submarine == home);
        if (!here.ShouldWaitToEnter(isEveryoneHere, Timing.TotalTimeUnpaused - backInAirlockSince.Value, Timing.TotalTimeUnpaused) && !IsLookingAfterSomeone()) { return false; }
        StandInAirlock();
        return true;
    }

    // Don't leave someone lying there if there's still a chance to get them back on their feet.
    private bool IsLookingAfterSomeone()
    {
        double now = Timing.TotalTimeUnpaused;
        if (hasFailedToHelp || !team.Any(d => d != this && d.character.IsIncapacitated && firstAid.CanStillHelp(d.character, now))) { return false; }
        helpingSince ??= now;
        return now < helpingSince + MaxTimeToHelp;
    }

    private const double MaxTimeToHelp = 40;

    /// <summary>Whether they've got as far as the airlock, on the way back in.</summary>
    protected bool IsBackInAirlock => homeExit != null && character.Submarine == home && character.CurrentHull != null && character.CurrentHull == AirlockAt(homeExit.Outside)?.Room;

    private void StandInAirlock()
    {
        Vector2 toSpot = airlock.SpotFor(Rank, team.Count) - character.WorldPosition;
        if (!character.AnimController.InWater) { toSpot.Y = 0; }
        SteeringManager.Reset();
        if (toSpot.Length() > 30) { SteeringManager.SteeringManual(1, Vector2.Normalize(toSpot)); }
    }

    // NPCs who aren't in the player's crew only look around for enemies when they're out in the water, not inside a wreck.
    protected void LookForEnemies(float deltaTime)
    {
        lookTimer -= deltaTime;
        if (lookTimer > 0) { return; }
        lookTimer = LookInterval * Rand.Range(0.75f, 1.25f);
        if (IsInside) { SpotEnemies.Invoke(HumanAIController, null); }
        HelpOthersFight();
    }

    private void HelpOthersFight()
    {
        if (objectiveManager.CurrentObjective is AIObjectiveCombat) { return; }
        foreach (Dive other in OtherDives)
        {
            if (other.objectiveManager.CurrentObjective is not AIObjectiveCombat { Enemy: { Removed: false, IsDead: false } enemy }) { continue; }
            if (enemy.Submarine != character.Submarine || HumanAIController.IsFriendly(enemy)) { continue; }
            if (Vector2.Distance(enemy.WorldPosition, character.WorldPosition) > MaxHelpDistance) { continue; }
            HumanAIController.AddCombatObjective(AIObjectiveCombat.CombatMode.Offensive, enemy);
            return;
        }
    }

    private static readonly MethodInfo SpotEnemies = AccessTools.DeclaredMethod(typeof(HumanAIController), "SpotEnemies");

    // Bots can't plan a path from one sub into another, so first go to a waypoint right outside the door.
    protected void Leave(Submarine sub, WayPoint preferredExit, float deltaTime, Action onFailed)
    {
        if (isPushingOff)
        {
            Vector2 target = exits[0].Outside.WorldPosition + exits[0].Direction * MaxPushOffDistance;
            // In the doorway, go straight through. After that, aim for open water.
            Steer(outsideHullTimer < 1.5f ? exits[0].Direction : target - character.WorldPosition);
            return;
        }
        if (exits == null)
        {
            if (character.CurrentHull == null && !IsInTornDeck(sub))
            {
                // In a doorway, so it's not clear where they are. If they're stuck there, move a bit.
                doorwayTimer += deltaTime;
                if (doorwayTimer < MaxTimeInDoorway) { SteeringManager.Reset(); return; }
                if (doorwayTimer > MaxTimeInDoorway + 1) { doorwayTimer = 0; doorwayDirection = Rand.Vector(1); }
                Steer(doorwayDirection * 100);
                return;
            }
            doorwayTimer = 0;
            exits = Routes.FindExits(sub, character, preferredExit);
        }
        if (exits.Count == 0)
        {
            exits = null;
            if (++failedToLeave % MaxTriesToLeave == 0) { onFailed(); }
            return;
        }
        // This also makes them fetch a diving suit, because the path leads outside.
        TryAddSubObjective(ref goTo, () => new AIObjectiveGoTo(exits[0].Outside, character, objectiveManager)
        {
            AllowGoingOutside = true,
            DialogueIdentifier = AIObjectiveGoTo.DialogCannotReachOutside,
            // The game only looks at the distance, so being on the wrong side of the hull could count as having arrived.
            requiredCondition = () => character.Submarine != sub
        },
        onCompleted: () => RemoveSubObjective(ref goTo),
        onAbandon: () => TryNextExit("couldn't get there"));
    }

    // To the game, someone's still in the sub until they're well away from every door and hatch, which is further out than the waypoints are.
    // So as soon as they're through the door, stop following the path and swim straight on.
    protected void CheckPushOff(float deltaTime)
    {
        bool isInTornDeck = SubToLeave != null && IsInTornDeck(SubToLeave);
        bool isLeaving = SubToLeave != null && (character.Submarine == SubToLeave || isInTornDeck);
        if (!isLeaving)
        {
            // They got away faster than expected. Without this, they'd keep trying to touch the waypoint.
            if (goTo != null && SubToLeave != null) { RemoveSubObjective(ref goTo); }
            return;
        }
        if (exits == null || exits.Count == 0) { return; }
        isWaitingInAirlock = ShouldWaitToLeave();
        if (isWaitingInAirlock)
        {
            // Otherwise, they'd open the outer door.
            if (goTo != null) { RemoveSubObjective(ref goTo); }
            isPushingOff = false;
            exitTimer = outsideHullTimer = pushOffTimer = 0;
            return;
        }
        if (HumanAIController.HasDivingSuit(character, 1)) { exitTimer += deltaTime; }

        bool isOutside = Hull.FindHull(character.WorldPosition) == null && !isInTornDeck &&
            Vector2.Distance(character.WorldPosition, exits[0].Outside.WorldPosition) < MaxPushOffDistance;
        outsideHullTimer = isOutside ? outsideHullTimer + deltaTime : 0;
        if (!isOutside) { isPushingOff = false; }
        if (isPushingOff)
        {
            pushOffTimer += deltaTime;
            if (pushOffTimer > MaxPushOffTime) { TryNextExit("couldn't get clear of the hull"); }
        }
        else if (outsideHullTimer > MinTimeOutsideHull)
        {
            RemoveSubObjective(ref goTo);
            isPushingOff = true;
            pushOffTimer = 0;
        }
        else if (exitTimer > MaxTimePerExit) { TryNextExit("it took too long"); }
    }

    /// <summary>Whether they're in a part of the wreck that the game doesn't count as a room.</summary>
    protected bool IsInTornDeck(Submarine wreck) => Hull.FindHull(character.WorldPosition) == null && TornDeck.IsIn(wreck, character.WorldPosition);

    private void TryNextExit(string reason)
    {
        Log($"couldn't use an exit ({reason}). They're {(character.CurrentHull is { } hull ? $"in: {hull.DisplayName?.Value}" : "in a doorway")}.");
        exits.RemoveAt(0);
        var left = exits;
        StopLeaving();
        exits = left;
    }

    private const float MaxTimeInDoorway = 2;
    private float doorwayTimer;
    private Vector2 doorwayDirection = Rand.Vector(1);

    protected void StopLeaving()
    {
        RemoveSubObjective(ref goTo);
        exits = null;
        isPushingOff = isWaitingInAirlock = false;
        exitTimer = outsideHullTimer = pushOffTimer = 0;
        ResetProgress();
    }

    protected void Steer(Vector2 direction)
    {
        character.ReleaseSecondaryItem(); // let go of the ladder
        SteeringManager.Reset();
        if (direction.LengthSquared() > 1) { SteeringManager.SteeringManual(1, Vector2.Normalize(direction) * SwimForce); }
    }

    private const float SwimForce = 10; // more than anyone's top speed, which is what it's limited to

    // Returns true when they've arrived. The game's own bots swim straight at their target and give up if there's a sub in between.
    protected bool SwimToWaypoint(WayPoint goal, Submarine otherSub, float deltaTime)
    {
        if (Vector2.Distance(character.WorldPosition, goal.WorldPosition) < ArrivedDistance) { return true; }
        if (ShouldWaitInLine(deltaTime)) { Steer(Vector2.Zero); return false; }

        isSwimming = true;
        if (route?.Goal != goal)
        {
            route = new SwimRoute(goal, otherSub);
            routeTimer = 0;
            ResetSnagCheck();
        }
        snagTimer += deltaTime;
        if (snagTimer > SnagCheckInterval)
        {
            if (Vector2.Distance(snagPosition, character.WorldPosition) >= SnagDistance) { snags = 0; }
            else
            {
                if (++snags >= MaxSnags) { snags = 0; shortcutTimer = ShortcutTime; }
                route.TryAnotherWay();
                routeTimer = 0;
                backOffTimer = BackOffTime;
                backOffDirection = Rand.Vector(1);
            }
            ResetSnagCheck();
        }
        if (backOffTimer > 0)
        {
            backOffTimer -= deltaTime;
            Steer(backOffDirection * 100);
            return false;
        }
        routeTimer -= deltaTime;
        if (routeTimer <= 0 || nextWaypoint == null)
        {
            routeTimer = RouteInterval;
            nextWaypoint = route.GetNext(character.WorldPosition, out isNextInSight);
        }
        // If they keep getting snagged on something, it's better to take the short way than to stay there.
        shortcutTimer -= deltaTime;
        if (shortcutTimer <= 0 && GetWayAroundPropellers() is { } around) { Steer(around - character.WorldPosition); return false; }
        Steer(nextWaypoint.WorldPosition - character.WorldPosition);
        if (!isNextInSight) { SteeringManager.SteeringAvoid(deltaTime, lookAheadDistance: 5, weight: 1); }
        return false;
    }

    private List<Engine> engines;

    // Null if there's nothing in the way.
    private Vector2? GetWayAroundPropellers()
    {
        engines ??= Propellers.FindEngines();
        Vector2 position = character.WorldPosition;
        foreach (Propellers.Hazard hazard in Propellers.Near(position, engines))
        {
            // If they have to be right there, it can't be helped.
            if (Vector2.Distance(route.Goal.WorldPosition, hazard.Center) < hazard.Radius) { continue; }
            // The waypoints follow the hull, so some are too close. Aim for the first one that isn't.
            Vector2 target = route.GetNextOutside(nextWaypoint, hazard.Center, hazard.Radius).WorldPosition;
            if (target == nextWaypoint.WorldPosition && !Propellers.IsInTheWay(position, target, hazard)) { continue; }
            if (Propellers.GoAround(position, target, hazard, place => SwimRoute.IsClear(position, place)) is { } around) { return around; }
        }
        return null;
    }

    private void ResetSnagCheck()
    {
        snagTimer = 0;
        snagPosition = character.WorldPosition;
    }

    private const float SnagCheckInterval = 3;
    private const float SnagDistance = 60;
    private const float BackOffTime = 1;
    private const int MaxSnags = 5;
    private const float ShortcutTime = 8;
    private int snags;
    private float snagTimer, backOffTimer, shortcutTimer;
    private Vector2 backOffDirection;
    private Vector2 snagPosition;
    private bool isNextInSight;

    private SwimRoute route;
    private WayPoint nextWaypoint;
    private float routeTimer;

    protected static readonly List<InvSlotType> AnySlot = new() { InvSlotType.Any };

    private IEnumerable<Item> Haul => collected.Where(i => !i.Removed && i.GetRootInventoryOwner() == character);

    // Put what they found in the nearest cabinets on their sub.
    protected void Unload()
    {
        if (!Haul.Any()) { Finished = true; return; }
        cabinets ??= Item.ItemList.Where(i => i.Submarine == home && !i.Removed && !i.IsHidden && Loot.IsCabinet(i))
            .OrderBy(i => Vector2.DistanceSquared(i.WorldPosition, character.WorldPosition)).ToList();
        cabinets.RemoveAll(c => !Haul.Any(c.GetComponent<ItemContainer>().Inventory.CanBePut));
        if (cabinets.Count == 0)
        {
            Log("kept what they found, because the cabinets are full.");
            Finished = true;
            return;
        }
        Item cabinet = cabinets[0];
        TryAddSubObjective(ref goTo, () => new AIObjectiveGoTo(cabinet, character, objectiveManager),
            onCompleted: () =>
            {
                RemoveSubObjective(ref goTo);
                cabinets.Remove(cabinet);
                int stored = Haul.ToList().Count(i => cabinet.GetComponent<ItemContainer>().Inventory.TryPutItem(i, character));
                if (stored > 0) { Log($"stored {stored} items on the sub."); }
            },
            onAbandon: () => { RemoveSubObjective(ref goTo); cabinets.Remove(cabinet); });
    }

    protected void CheckUnloading(float deltaTime)
    {
        unloadTimer += deltaTime;
        if (unloadTimer < MaxUnloadingTime) { return; }
        RemoveSubObjective(ref goTo);
        Finished = true;
    }

    // AIObjectiveReturn is internal, so it can't be created directly.
    private static readonly ConstructorInfo ReturnObjectiveConstructor =
        AccessTools.GetDeclaredConstructors(AccessTools.TypeByName("Barotrauma.AIObjectiveReturn"), searchForStatic: false).Single();

    protected AIObjective CreateReturnObjective() =>
        (AIObjective)ReturnObjectiveConstructor.Invoke(new object[] { character, null, objectiveManager, 1f, home, null });

    protected override bool CheckObjectiveState() => Finished;

    // The game resets an objective whenever the bot gets back to it after doing something else, such as fighting.
    // Forget the current route, but not how far along they are.
    public override void Reset()
    {
        base.Reset();
        goTo = null;
        goHome = null;
    }

    protected void Log(string message) => Plugin.Log($"{character.Name} {message}");
}
