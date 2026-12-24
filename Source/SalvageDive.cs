using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Barotrauma;
using Barotrauma.Items.Components;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace SalvagersFindWrecks;

/// <summary>
/// One round trip: leave the sub, swim to the wreck, look around in there with the others, and swim home.
/// Based on the game's "explore outside" objective (what outpost dwellers do when they go fishing), because several
/// parts of the bot AI check for that type to decide that it's fine for a bot to be out in the water.
/// </summary>
public sealed class SalvageDive : AIObjectiveExploreOutside, IDiver
{
    private enum Stage { Leaving, SwimmingToWreck, Searching, Returning, Unloading }

    private const float MaxTimeOutside = 660;
    private const float MaxWaitAtEntrance = 40;
    private const float TimeAroundTheHull = 60; // if there's no way in
    private const int MaxTriesToFollow = 3;
    private const float MinOxygen = 25; // percent left in the tank
    private const float RetryReturnDelay = 3;
    private const float MaxTimePerExit = 60; // not counting the time it takes to get a diving suit
    private const float MaxTimePerTarget = 90;
    private const float StuckCheckInterval = 12;
    private const float StuckDistance = 150;
    private const float DetourTime = 15;
    private const float DetourSpacing = 500;
    private const float ArrivedDistance = 90;
    private const float RouteInterval = 0.5f;
    private const float MinTimeOutsideHull = 0.3f;
    private const float MaxPushOffTime = 8;
    private const float MaxPushOffDistance = 400; // from the waypoint outside
    private const float LookInterval = 1;
    private const float MaxHelpDistance = 1200;

    private readonly Submarine home, wreck;
    private readonly SearchParty party;
    private readonly Loot loot;
    private readonly bool canEnterWreck;
    private Hull room; // the one they're going to or searching
    private List<Exit> exits; // of the sub or wreck they're leaving, the ones that are left to try
    private Exit homeExit;
    private WayPoint usedEntrance;
    private readonly DoorCutter cutter;

    private Stage stage = Stage.Leaving;
    private AIObjectiveGoTo goTo;
    private AIObjective goHome;
    private double? leftHomeTime;
    private float searchTimer, returnTimer, exitTimer, outsideHullTimer, pushOffTimer, swimTimer, stuckTimer, lookTimer;
    private bool isPushingOff, wasInWreck, atEntrance;
    private Vector2 lastPosition;

    // Swimming in open water
    private SwimRoute route;
    private WayPoint nextWaypoint, detour;
    private List<WayPoint> detours;
    private float routeTimer, detourTimer;
    private bool isSwimming;

    /// <summary>True once the diver is back home or has given up. Unlike IsCompleted, it survives <see cref="Reset"/>.</summary>
    public bool Finished { get; private set; }

    public override Identifier Identifier { get; set; } = "salvage dive".ToIdentifier();
    public override bool KeepDivingGearOn => !Finished;
    // Otherwise they refuse to go anywhere near a flooded room.
    public override bool IgnoreUnsafeHulls => true;

    public SalvageDive(Character character, AIObjectiveManager objectiveManager, Submarine home, Submarine wreck, SearchParty party, Loot loot)
        : base(character, objectiveManager, priorityModifier: 1)
    {
        this.home = home;
        this.wreck = wreck;
        this.party = party;
        this.loot = loot;
        canEnterWreck = party.Entrance != null;
        cutter = new DoorCutter(character, isCovered: door => party.IsCovered(this, door));
        party.Join(this);
    }

    string IDiver.Name => character.Name;
    public bool IsTakingPart => !Finished && stage is not (Stage.Returning or Stage.Unloading) && !character.Removed && !character.IsDead && !character.IsIncapacitated;
    public bool IsLost => leftHomeTime != null && !Finished && (character.Removed || character.IsDead);
    public bool IsAtEntrance => atEntrance;
    public bool IsInWreck => character.Submarine == wreck;
    public Hull CurrentRoom => character.CurrentHull;
    public bool IsCollecting => collecting != null;
    /// <summary>Whether the sub can leave without leaving them behind.</summary>
    public bool IsHome => Finished || stage == Stage.Unloading;
    public Door GuardedDoor => cutter.IsOnGuard ? cutter.Door : null;

    public override void Update(float deltaTime)
    {
        base.Update(deltaTime);
        if (Finished) { return; }
        bool isActive = objectiveManager.CurrentObjective == this; // and not fighting, for example
        if (isActive) { CheckPushOff(deltaTime); }
        if (character.Submarine == home)
        {
            if (stage == Stage.Unloading) { CheckUnloading(deltaTime); }
            else if (stage != Stage.Returning && party.HomeReason != null)
            {
                Log("doesn't have to go anymore.");
                StopLeaving();
                Finished = true;
            }
            return;
        }

        leftHomeTime ??= Timing.TotalTimeUnpaused;
        LookForEnemies(deltaTime);
        party.Update();
        if (stage != Stage.Returning)
        {
            if (party.HomeReason != null) { StartReturning(party.HomeReason); }
            else if (Timing.TotalTimeUnpaused > leftHomeTime + MaxTimeOutside) { StartReturning("time's up"); }
            else if (!HumanAIController.HasDivingSuit(character, MinOxygen)) { StartReturning("low on oxygen"); }
        }
        if (!isActive) { return; }
        if (stage == Stage.SwimmingToWreck && canEnterWreck)
        {
            if (room != party.RoomFor(this)) { StopGoingToRoom(); }
            else if (room != null && character.CurrentHull == room) { ArriveInRoom(); return; }
        }
        if (isSwimming || (goTo != null && !isPushingOff) || goHome != null) { CheckProgress(deltaTime); }
        if (goTo != null && atEntrance && character.Submarine == null) { UsePathfindingOutside(); }
    }

    private void ResetProgress()
    {
        swimTimer = stuckTimer = 0;
        lastPosition = character.WorldPosition;
    }

    // Don't keep trying the same thing when it isn't working, like squeezing in between the wreck and a rock.
    private void CheckProgress(float deltaTime)
    {
        // Getting out of a sub or wreck has its own time limit.
        if (stage is Stage.Leaving || (stage == Stage.Returning && character.Submarine == wreck)) { return; }
        swimTimer += deltaTime;
        stuckTimer += deltaTime;
        bool isStuck = false;
        if (stuckTimer > StuckCheckInterval)
        {
            isStuck = Vector2.Distance(lastPosition, character.WorldPosition) < StuckDistance;
            stuckTimer = 0;
            lastPosition = character.WorldPosition;
        }
        if (stage == Stage.Returning)
        {
            if (isStuck && detour == null && character.Submarine == null) { TakeDetour(); }
        }
        else if (isStuck) { GiveUpOnTarget("stuck"); }
        else if (swimTimer > MaxTimePerTarget) { GiveUpOnTarget("it took too long"); }
    }

    // Go somewhere else first. Pick a different place every time, because the nearest open water may be on the wrong side of the hull.
    private void TakeDetour()
    {
        if (detours == null || detours.Count == 0) { detours = Routes.FindOpenWater(wreck, character.WorldPosition).ToList(); }
        if (detours.Count == 0) { return; }
        detour = detours[0];
        detours.RemoveAll(w => Vector2.Distance(w.WorldPosition, detour.WorldPosition) < DetourSpacing);
        detourTimer = DetourTime;
        returnTimer = 0;
        atHomeExit = false;
        RemoveSubObjective(ref goHome);
        Log("is stuck on the way home. Trying to get back to open water first.");
    }

    // NPCs who aren't in the player's crew only look around for enemies when they're out in the water, not inside a wreck.
    private void LookForEnemies(float deltaTime)
    {
        lookTimer -= deltaTime;
        if (lookTimer > 0) { return; }
        lookTimer = LookInterval * Rand.Range(0.75f, 1.25f);
        if (character.Submarine == wreck) { SpotEnemies.Invoke(HumanAIController, null); }
        HelpOthersFight();
    }

    private void HelpOthersFight()
    {
        if (objectiveManager.CurrentObjective is AIObjectiveCombat) { return; }
        foreach (SalvageDive other in party.OthersThan(this).OfType<SalvageDive>())
        {
            if (other.objectiveManager.CurrentObjective is not AIObjectiveCombat { Enemy: { Removed: false, IsDead: false } enemy }) { continue; }
            if (enemy.Submarine != character.Submarine || HumanAIController.IsFriendly(enemy)) { continue; }
            if (Vector2.Distance(enemy.WorldPosition, character.WorldPosition) > MaxHelpDistance) { continue; }
            HumanAIController.AddCombatObjective(AIObjectiveCombat.CombatMode.Offensive, enemy);
            return;
        }
    }

    // Out in the water, bots swim straight at their target unless they think something's in the way. To get in through a door, they have to follow a path.
    private void UsePathfindingOutside()
    {
        IsBlocked(HumanAIController) = true;
        ObstacleCheckTimer(HumanAIController) = 1;
    }

    private static readonly AccessTools.FieldRef<HumanAIController, bool> IsBlocked = AccessTools.FieldRefAccess<HumanAIController, bool>("isBlocked");
    private static readonly AccessTools.FieldRef<HumanAIController, float> ObstacleCheckTimer = AccessTools.FieldRefAccess<HumanAIController, float>("obstacleRaycastTimer");
    private static readonly MethodInfo SpotEnemies = AccessTools.DeclaredMethod(typeof(HumanAIController), "SpotEnemies");

    // Only called while there's no subobjective to work on, so any that are left over here are stale.
    protected override void Act(float deltaTime)
    {
        goTo = null;
        goHome = null;
        isSwimming = false;
        try
        {
            switch (stage)
            {
                case Stage.Leaving: LeaveHome(deltaTime); break;
                case Stage.SwimmingToWreck: SwimToWreck(deltaTime); break;
                case Stage.Searching: Search(deltaTime); break;
                case Stage.Returning: Return(deltaTime); break;
                case Stage.Unloading: Unload(); break;
            }
        }
        catch (Exception e)
        {
            // Better to have a confused diver than a crashed game.
            Plugin.LogError($"{character.Name} had to give up on the dive", e);
            Finished = true;
        }
    }

    private void LeaveHome(float deltaTime)
    {
        if (character.Submarine != home)
        {
            Log("is out of the sub.");
            failedToLeave = 0;
            homeExit = exits?.FirstOrDefault() ?? homeExit;
            stage = Stage.SwimmingToWreck;
            StopLeaving();
            return;
        }
        Leave(home, null, deltaTime, onFailed: () =>
        {
            Log("can't find a way out of the sub.");
            Finished = true;
        });
    }

    // Bots can't plan a path from one sub into another, so first go to a waypoint right outside the door.
    private void Leave(Submarine sub, WayPoint preferredExit, float deltaTime, Action onFailed)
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
            if (character.CurrentHull == null) { SteeringManager.Reset(); return; } // in a doorway, so it's not clear where they are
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
    private void CheckPushOff(float deltaTime)
    {
        bool isLeaving = stage == Stage.Leaving ? character.Submarine == home : stage == Stage.Returning && character.Submarine == wreck;
        if (!isLeaving)
        {
            // They got away faster than expected. Without this, they'd keep trying to touch the waypoint.
            if (goTo != null && stage is Stage.Leaving or Stage.Returning) { RemoveSubObjective(ref goTo); }
            return;
        }
        if (exits == null || exits.Count == 0) { return; }
        if (HumanAIController.HasDivingSuit(character, 1)) { exitTimer += deltaTime; }

        bool isOutside = Hull.FindHull(character.WorldPosition) == null &&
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

    private void TryNextExit(string reason)
    {
        Log($"couldn't use an exit ({reason}). They're {(character.CurrentHull is { } hull ? $"in: {hull.DisplayName?.Value}" : "in a doorway")}.");
        exits.RemoveAt(0);
        var left = exits;
        StopLeaving();
        exits = left;
    }

    private void StopLeaving()
    {
        RemoveSubObjective(ref goTo);
        exits = null;
        isPushingOff = false;
        exitTimer = outsideHullTimer = pushOffTimer = 0;
        ResetProgress();
    }

    // Returns true when they've arrived. The game's own bots swim straight at their target and give up if there's a sub in between.
    private bool SwimTo(WayPoint goal, float deltaTime)
    {
        if (detour != null)
        {
            detourTimer -= deltaTime;
            if (detourTimer <= 0 || Vector2.Distance(character.WorldPosition, detour.WorldPosition) < ArrivedDistance) { detour = null; }
            else { goal = detour; }
        }
        if (Vector2.Distance(character.WorldPosition, goal.WorldPosition) < ArrivedDistance) { return true; }

        isSwimming = true;
        if (route?.Goal != goal)
        {
            route = new SwimRoute(goal, goal.Submarine == wreck ? home : wreck);
            routeTimer = 0;
            ResetSnagCheck();
        }
        snagTimer += deltaTime;
        if (snagTimer > SnagCheckInterval)
        {
            if (Vector2.Distance(snagPosition, character.WorldPosition) < SnagDistance)
            {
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
        Steer(nextWaypoint.WorldPosition - character.WorldPosition);
        if (!isNextInSight) { SteeringManager.SteeringAvoid(deltaTime, lookAheadDistance: 5, weight: 1); }
        return false;
    }

    private void ResetSnagCheck()
    {
        snagTimer = 0;
        snagPosition = character.WorldPosition;
    }

    private const float SnagCheckInterval = 3;
    private const float SnagDistance = 60;
    private const float BackOffTime = 1;
    private float snagTimer, backOffTimer;
    private Vector2 backOffDirection;
    private Vector2 snagPosition;
    private bool isNextInSight;

    private void Steer(Vector2 direction)
    {
        character.ReleaseSecondaryItem(); // let go of the ladder
        SteeringManager.Reset();
        if (direction.LengthSquared() > 1) { SteeringManager.SteeringManual(1, Vector2.Normalize(direction) * SwimForce); }
    }

    private const float SwimForce = 10; // more than anyone's top speed, which is what it's limited to

    private void SwimToWreck(float deltaTime)
    {
        if (character.Submarine == home)
        {
            // Back inside, for example because they fled from something.
            StopLeaving();
            stage = Stage.Leaving;
            return;
        }
        if (!canEnterWreck)
        {
            // No way in: look around outside the hull instead.
            lookout ??= Routes.FindOpenWater(wreck, home.WorldPosition).FirstOrDefault();
            if (lookout == null) { StartReturning("couldn't get to the wreck"); }
            else if (SwimTo(lookout, deltaTime)) { StartSearching(); }
            return;
        }
        if (party.RoomFor(this) == null) { return; } // everyone's about to go home
        if (character.Submarine != wreck)
        {
            WayPoint entrance = party.Entrance.Outside;
            if (usedEntrance != entrance) { atEntrance = false; }
            if (!atEntrance)
            {
                if (!SwimTo(entrance, deltaTime)) { return; }
                Log("is at an entrance.");
                atEntrance = true;
                usedEntrance = entrance;
                entranceTimer = 0;
                ResetProgress();
            }
            // Go in together.
            if (entranceTimer < MaxWaitAtEntrance && !party.IsEveryoneAtTheEntrance(this))
            {
                entranceTimer += deltaTime;
                Vector2 toEntrance = entrance.WorldPosition - character.WorldPosition;
                Steer(toEntrance.Length() > ArrivedDistance * 1.5f ? toEntrance : Vector2.Zero);
                ResetProgress();
                return;
            }
            entranceTimer = MaxWaitAtEntrance;
        }
        room = party.RoomFor(this);
        if (!OpenTheWay(room, deltaTime)) { return; }
        Hull target = room;
        TryAddSubObjective(ref goTo, () => new AIObjectiveGoTo(target, character, objectiveManager)
        {
            AllowGoingOutside = true,
            DialogueIdentifier = AIObjectiveGoTo.DialogCannotReachOutside,
            ExtraNodeFilter = node => node.Waypoint.Submarine == wreck,
            endNodeFilter = node => node.Waypoint.CurrentHull == target,
            requiredCondition = () => character.CurrentHull == target
        },
        onCompleted: ArriveInRoom,
        onAbandon: () => GiveUpOnTarget("no path to the room"));
    }

    // Returns true if there's nothing in the way anymore.
    private bool OpenTheWay(Hull room, float deltaTime)
    {
        // They may have been chased away in the meantime.
        if (cutter.Door != null && Vector2.Distance(character.WorldPosition, cutter.Door.Item.WorldPosition) > MaxDistanceFromEntrance) { cutter.Stop(); }
        if (cutter.Door == null)
        {
            bool isOutside = character.Submarine != wreck;
            if (isOutside && Vector2.Distance(character.WorldPosition, usedEntrance.WorldPosition) > MaxDistanceFromEntrance)
            {
                atEntrance = false;
                return false;
            }
            Way way = Routes.FindWay(wreck, room, character, isOutside ? usedEntrance : null, canCut: true);
            if (way == null) { GiveUpOnTarget("no way there"); return false; }
            if (way.ShutDoor == null) { return true; }
            // Get close to the door first, unless they can already see it.
            if (Vector2.Distance(character.WorldPosition, way.InFront.WorldPosition) > MaxDistanceFromDoor ||
                (way.InFront.CurrentHull != null && character.CurrentHull != way.InFront.CurrentHull))
            {
                TryAddSubObjective(ref goTo, () => new AIObjectiveGoTo(way.InFront, character, objectiveManager)
                {
                    AllowGoingOutside = true,
                    DialogueIdentifier = AIObjectiveGoTo.DialogCannotReachOutside,
                    ExtraNodeFilter = node => node.Waypoint.Submarine == wreck,
                    requiredCondition = () => way.InFront.CurrentHull == null || character.CurrentHull == way.InFront.CurrentHull
                },
                onCompleted: () => RemoveSubObjective(ref goTo),
                onAbandon: () => GiveUpOnTarget("no path to the door"));
                return false;
            }
            shutDoor = way.ShutDoor;
        }
        CutResult result = cutter.Update(shutDoor, deltaTime);
        if (result == CutResult.Cutting && !isCutting) { Log("is cutting a door open."); }
        if (result == CutResult.Guarding && !isGuarding) { Log("is standing guard."); }
        isGuarding = result == CutResult.Guarding;
        if (result == CutResult.Done && isCutting) { Log("cut through the door."); }
        if (result == CutResult.Failed) { Log("couldn't cut the door open."); GiveUpOnTarget("the door is shut"); }
        isCutting = result is CutResult.Cutting or CutResult.WaitingForCover && (isCutting || result == CutResult.Cutting);
        ResetProgress();
        return false;
    }

    private const float MaxDistanceFromEntrance = 500;
    private const float MaxDistanceFromDoor = 150;
    private Door shutDoor;
    private bool isCutting, isGuarding;
    private float entranceTimer;

    private WayPoint lookout;

    // The next one will be chosen in SwimToWreck.
    private void StopGoingToRoom()
    {
        if (room == null) { return; }
        RemoveSubObjective(ref goTo);
        cutter.Stop();
        isCutting = isGuarding = false;
        room = null;
        ResetProgress();
    }

    private void ArriveInRoom()
    {
        Hull arrivedIn = room;
        StopGoingToRoom();
        room = arrivedIn;
        triesToFollow = 0;
        if (!wasInWreck) { Log("is inside the wreck."); }
        wasInWreck = true;
        party.Arrive();
        cutter.HoldWeapon();
        stage = Stage.Searching;
    }

    private int triesToFollow;

    private void GiveUpOnTarget(string reason)
    {
        Hull failedRoom = room;
        bool wasAtEntrance = atEntrance;
        StopGoingToRoom();
        RemoveSubObjective(ref goTo);
        ResetProgress();
        if (!canEnterWreck || party.Entrance == null) { StartReturning("couldn't get to the wreck"); return; }
        bool isInside = character.Submarine == wreck;
        bool isRoom = (isInside || wasAtEntrance) && failedRoom != null;
        Vector2 position = isRoom ? failedRoom.WorldPosition : party.Entrance.Outside.WorldPosition;
        Log($"couldn't get to {(isRoom ? $"room {failedRoom.DisplayName?.Value}" : "the entrance")} ({reason}). They're {(isInside ? "inside" : "outside")} the wreck, "
            + $"{(int)(Vector2.Distance(character.WorldPosition, position) / 100)} m away from it.");
        if (isInside) { party.SkipRoom(this, failedRoom); }
        else
        {
            atEntrance = false;
            if (!party.SkipEntrance(party.Entrance) && ++triesToFollow >= MaxTriesToFollow) { StartReturning("couldn't follow the others"); }
        }
    }

    // Only if there's no way into the wreck.
    private void StartSearching()
    {
        Log("can't get in, so they're searching around the hull.");
        searchTimer = TimeAroundTheHull;
        stage = Stage.Searching;
    }

    private void Search(float deltaTime)
    {
        if (!canEnterWreck || wasTrapped)
        {
            SteeringManager.Reset();
            searchTimer -= deltaTime;
            if (searchTimer <= 0) { StartReturning("done"); }
            return;
        }
        party.Search(this);
        if (party.RoomFor(this) != room || character.CurrentHull != room)
        {
            StopCollecting();
            ResetProgress();
            stage = Stage.SwimmingToWreck;
            return;
        }
        if (!Collect(deltaTime)) { LookAround(deltaTime); }
    }

    private const float MaxTimePerItem = 12;
    private const float ReachDistance = 110;
    private const float MaxUnloadingTime = 60;
    private readonly HashSet<Item> collected = new(), ignored = new();
    private Item collecting;
    private float collectTimer, unloadTimer;
    private List<Item> cabinets;

    // Returns false if there's nothing (else) to pick up in this room.
    private bool Collect(float deltaTime)
    {
        if (collecting != null && !loot.IsAvailable(collecting)) { StopCollecting(); } // somebody else was faster
        if (collecting == null)
        {
            collecting = loot.Claim(room, character, ignored);
            collectTimer = 0;
            if (collecting == null) { return false; }
        }
        collectTimer += deltaTime;
        if (collectTimer > MaxTimePerItem)
        {
            ignored.Add(collecting);
            StopCollecting();
            return false;
        }
        Item place = Loot.PlaceOf(collecting);
        Vector2 toPlace = place.WorldPosition - character.WorldPosition;
        SteeringManager.Reset();
        HumanAIController.FaceTarget(place);
        if (toPlace.Length() > ReachDistance)
        {
            if (!character.AnimController.InWater) { toPlace.Y = 0; }
            if (toPlace.LengthSquared() > 1) { SteeringManager.SteeringManual(deltaTime, Vector2.Normalize(toPlace)); }
            return true;
        }
        if (character.Inventory.TryPutItem(collecting, character, AnySlot))
        {
            collected.Add(collecting);
            Log($"found something: {collecting.Name}.");
        }
        else { ignored.Add(collecting); } // no room for it
        StopCollecting();
        return true;
    }

    private static readonly List<InvSlotType> AnySlot = new() { InvSlotType.Any };

    private void StopCollecting()
    {
        if (collecting != null) { loot.Unclaim(collecting); }
        collecting = null;
    }

    private IEnumerable<Item> Haul => collected.Where(i => !i.Removed && i.GetRootInventoryOwner() == character);

    // Put what they found in the nearest cabinets on their sub.
    private void Unload()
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

    private void CheckUnloading(float deltaTime)
    {
        unloadTimer += deltaTime;
        if (unloadTimer < MaxUnloadingTime) { return; }
        RemoveSubObjective(ref goTo);
        Finished = true;
    }

    // Slowly move about in the room, so that it looks like they're actually searching it.
    private void LookAround(float deltaTime)
    {
        lookAroundTimer -= deltaTime;
        Vector2 toSpot = lookAroundSpot - character.WorldPosition;
        if (lookAroundTimer <= 0 || !room.WorldRect.Contains(new Vector2(lookAroundSpot.X, lookAroundSpot.Y + room.WorldRect.Height)))
        {
            lookAroundTimer = Rand.Range(3f, 6f);
            Rectangle rect = room.WorldRect;
            float marginX = Math.Min(80, rect.Width * 0.4f), marginY = Math.Min(70, rect.Height * 0.4f);
            lookAroundSpot = new Vector2(Rand.Range(rect.X + marginX, rect.Right - marginX), Rand.Range(rect.Y - rect.Height + marginY, rect.Y - marginY));
            toSpot = lookAroundSpot - character.WorldPosition;
        }
        if (!character.AnimController.InWater) { toSpot.Y = 0; }
        SteeringManager.Reset();
        if (toSpot.Length() > 50) { SteeringManager.SteeringManual(deltaTime, Vector2.Normalize(toSpot)); }
    }

    private Vector2 lookAroundSpot;
    private float lookAroundTimer;

    private void StartReturning(string reason)
    {
        if (!wasTrapped) { Log($"is heading home ({reason})."); }
        if (stage != Stage.Leaving) { StopLeaving(); }
        cutter.Stop();
        StopCollecting();
        ResetProgress();
        // Nobody stays behind on their own.
        if (IsTakingPart) { party.GoHome($"{character.Name} is going back"); }
        stage = Stage.Returning;
    }

    private void Return(float deltaTime)
    {
        if (character.Submarine == home && character.CurrentHull != null)
        {
            RemoveSubObjective(ref goHome);
            Log("is back on the sub.");
            RemoveSubObjective(ref goTo);
            stage = Stage.Unloading;
            return;
        }
        if (character.Submarine == wreck)
        {
            Leave(wreck, usedEntrance, deltaTime, onFailed: () =>
            {
                // Maybe a door was in the way that has been opened since.
                if (!wasTrapped) { Log("can't find a way out of the wreck."); }
                wasTrapped = true;
                exits = null;
                returnTimer = RetryReturnDelay;
                stage = Stage.Searching;
                searchTimer = RetryReturnDelay;
            });
            return;
        }
        if (character.Submarine == null)
        {
            if (exits != null) { StopLeaving(); Log("is out of the wreck."); }
            if (homeExit != null && !atHomeExit)
            {
                if (SwimTo(homeExit.Outside, deltaTime) && detour == null) { atHomeExit = true; ResetProgress(); }
                return;
            }
        }
        returnTimer -= deltaTime;
        if (returnTimer > 0) { return; }
        TryAddSubObjective(ref goHome, CreateReturnObjective,
            onCompleted: () => RemoveSubObjective(ref goHome),
            onAbandon: () => { RemoveSubObjective(ref goHome); returnTimer = RetryReturnDelay; atHomeExit = false; });
    }

    private const int MaxTriesToLeave = 2;
    private int failedToLeave;
    private bool atHomeExit, wasTrapped;

    // AIObjectiveReturn is internal, so it can't be created directly.
    private static readonly ConstructorInfo ReturnObjectiveConstructor =
        AccessTools.GetDeclaredConstructors(AccessTools.TypeByName("Barotrauma.AIObjectiveReturn"), searchForStatic: false).Single();

    private AIObjective CreateReturnObjective() =>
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

    private void Log(string message) => Plugin.Log($"{character.Name} {message}");
}
