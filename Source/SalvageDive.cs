using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Barotrauma;
using Barotrauma.Items.Components;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace WorkingSalvagersAndMiners;

/// <summary>
/// One round trip: leave the sub, swim to the wreck, look around in there with the others, and swim home.
/// </summary>
public sealed class SalvageDive : Dive, IDiver
{
    private enum Stage { Leaving, SwimmingToWreck, Searching, ChangingSections, Returning, Unloading }

    private const float MaxWaitAtEntrance = 40;
    private const float TimeAroundTheHull = 60; // if there's no way in
    private const int MaxTriesToFollow = 3;
    private const float MaxTimePerTarget = 90;
    private const float StuckCheckInterval = 12;
    private const float StuckDistance = 150;
    private const float DetourTime = 15;
    private const float DetourSpacing = 500;

    private readonly Submarine wreck;
    private readonly SearchParty party;
    private readonly Loot loot;
    private readonly bool canEnterWreck;
    private Hull room; // the one they're going to or searching
    private WayPoint usedEntrance;
    private readonly Cutter cutter;

    private Stage stage = Stage.Leaving;
    private float searchTimer, returnTimer, swimTimer, stuckTimer;
    private bool wasInWreck, atEntrance;
    private Vector2 lastPosition;

    // Swimming in open water
    private WayPoint detour;
    private List<WayPoint> detours;
    private float detourTimer;

    public SalvageDive(Character character, AIObjectiveManager objectiveManager, Submarine home, Submarine wreck, SearchParty party, Loot loot)
        : base(character, objectiveManager, home)
    {
        this.wreck = wreck;
        this.party = party;
        this.loot = loot;
        canEnterWreck = party.Entrance != null;
        cutter = new Cutter(character, isCovered: target => party.IsCovered(this, ((DoorTarget)target).Door));
        party.Join(this);
    }

    public override bool IsTakingPart => !Finished && stage is not (Stage.Returning or Stage.Unloading) && !character.Removed && !character.IsDead && !character.IsIncapacitated;
    public bool IsAtEntrance => atEntrance;
    public bool IsInWreck => character.Submarine == wreck || (character.Submarine == null && IsInTornDeck(wreck));
    public Hull CurrentRoom => character.CurrentHull;
    public bool IsCollecting => collecting != null;
    public Entrance EnteredBy { get; private set; }
    public bool IsHeldUp => retryTimer > 0;
    public override bool IsHome => Finished || stage == Stage.Unloading;
    protected override Submarine SubToLeave => stage switch { Stage.Leaving => home, Stage.Returning or Stage.ChangingSections => wreck, _ => null };
    protected override IEnumerable<Dive> OtherDives => party.OthersThan(this).OfType<Dive>();
    protected override bool IsInside => character.Submarine == wreck;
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
            else if (stage == Stage.Returning && goHome != null && IsBackInAirlock) { RemoveSubObjective(ref goHome); }
            else if (stage != Stage.Returning && party.HomeReason != null)
            {
                Log("doesn't have to go anymore.");
                StopLeaving();
                Finished = true;
            }
            return;
        }

        leftHomeTime ??= Timing.TotalTimeUnpaused;
        CheckOxygen();
        LookForEnemies(deltaTime);
        party.Update();
        if (stage != Stage.Returning)
        {
            if (party.HomeReason != null) { StartReturning(party.HomeReason); }
            else if (Timing.TotalTimeUnpaused > leftHomeTime + MaxTimeOutside) { StartReturning("time's up"); }
            else if (OxygenLeft < MinOxygen) { StartReturning("low on oxygen"); }
            else if (IsBadlyHurt) { StartReturning("badly hurt"); }
        }
        if (!isActive) { return; }
        // From here on, they find their own way. See DeckCrossing.
        if (goTo != null && stage is Stage.SwimmingToWreck or Stage.ChangingSections or Stage.Returning && IsInTornDeck(wreck)) { RemoveSubObjective(ref goTo); }
        if (stage == Stage.SwimmingToWreck && canEnterWreck)
        {
            if (room != party.RoomFor(this)) { StopGoingToRoom(); }
            else if (room != null && character.CurrentHull == room) { ArriveInRoom(); return; }
        }
        if (isSwimming || (goTo != null && !isPushingOff) || goHome != null) { CheckProgress(deltaTime); }
        if (goTo != null && character.Submarine == null && (atEntrance || IsInWreck)) { UsePathfindingOutside(); }
    }

    protected override void ResetProgress()
    {
        swimTimer = stuckTimer = 0;
        lastPosition = character.WorldPosition;
    }

    // Don't keep trying the same thing when it isn't working, like squeezing in between the wreck and a rock.
    private void CheckProgress(float deltaTime)
    {
        // Getting out of a sub or wreck has its own time limit.
        if (stage is Stage.Leaving or Stage.ChangingSections || (stage == Stage.Returning && IsInWreck)) { return; }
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

    // Out in the water, bots swim straight at their target unless they think something's in the way. To get in through a door, they have to follow a path.
    private void UsePathfindingOutside()
    {
        IsBlocked(HumanAIController) = true;
        ObstacleCheckTimer(HumanAIController) = 1;
    }

    private static readonly AccessTools.FieldRef<HumanAIController, bool> IsBlocked = AccessTools.FieldRefAccess<HumanAIController, bool>("isBlocked");
    private static readonly AccessTools.FieldRef<HumanAIController, float> ObstacleCheckTimer = AccessTools.FieldRefAccess<HumanAIController, float>("obstacleRaycastTimer");

    protected override void Continue(float deltaTime)
    {
        isSwimming = false;
        switch (stage)
        {
            case Stage.Leaving: LeaveHome(deltaTime); break;
            case Stage.SwimmingToWreck: SwimToWreck(deltaTime); break;
            case Stage.Searching: Search(deltaTime); break;
            case Stage.ChangingSections: ChangeSections(deltaTime); break;
            case Stage.Returning: Return(deltaTime); break;
            case Stage.Unloading: Unload(); break;
        }
    }

    private void LeaveHome(float deltaTime)
    {
        if (TryLeaveHome(deltaTime)) { stage = Stage.SwimmingToWreck; }
    }

    // Returns true when they've arrived.
    private bool SwimTo(WayPoint goal, float deltaTime)
    {
        if (detour != null)
        {
            detourTimer -= deltaTime;
            if (detourTimer <= 0 || Vector2.Distance(character.WorldPosition, detour.WorldPosition) < ArrivedDistance) { detour = null; }
            else { goal = detour; }
        }
        return SwimToWaypoint(goal, goal.Submarine == wreck ? home : wreck, deltaTime);
    }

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
        // Close to a hatch, the game already counts them as being in the wreck. At the new entrance, that doesn't mean that they're still in the old part.
        if (hasLeftSection && party.IsInWrongSection(this) &&
            Vector2.Distance(character.WorldPosition, party.Entrance.Outside.WorldPosition) < Vector2.Distance(character.WorldPosition, EnteredBy.Outside.WorldPosition))
        {
            EnteredBy = party.Entrance;
            usedEntrance = party.Entrance.Outside;
            atEntrance = true;
            entranceTimer = 0;
        }
        if (party.IsInWrongSection(this))
        {
            hasLeftSection = false;
            Log("is going out to get to another part of the wreck.");
            StopLeaving();
            RemoveSubObjective(ref goTo);
            cutter.Stop();
            crossing = null;
            atEntrance = false;
            stage = Stage.ChangingSections;
            return;
        }
        if (!IsInWreck)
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
                WaitAt(entrance.WorldPosition);
                ResetProgress();
                return;
            }
            entranceTimer = MaxWaitAtEntrance;
            EnteredBy = party.Entrance;
        }
        if (retryTimer > 0)
        {
            // The others may open a door in the meantime, or move on.
            retryTimer -= deltaTime;
            SteeringManager.Reset();
            ResetProgress();
            if (FindDoorToGuard() == null) { return; }
            retryTimer = 0;
        }
        room = party.RoomFor(this);
        // One after the other, so they don't all squeeze through the same door at once.
        if (room != lastRoom)
        {
            lastRoom = room;
            startTimer = Rank * StartInterval;
        }
        if (startTimer > 0 && cutter.Door == null)
        {
            startTimer -= deltaTime;
            SteeringManager.Reset();
            ResetProgress();
            return;
        }
        if (IsInTornDeck(wreck)) { CrossDeckTo(room, deltaTime); return; }
        if (TryGetIntoARoom(deltaTime)) { return; }
        crossing = null;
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

    // The rooms that are left can only be reached from another side, so get out first.
    private void ChangeSections(float deltaTime)
    {
        if (CrossDeckToGetOut(deltaTime)) { return; }
        if (!IsInWreck)
        {
            StopLeaving();
            Log("is out of the wreck.");
            hasLeftSection = true;
            stage = Stage.SwimmingToWreck;
            return;
        }
        // Somebody else gave up on it in the meantime.
        if (!party.IsInWrongSection(this)) { StopLeaving(); stage = Stage.SwimmingToWreck; return; }
        Leave(wreck, usedEntrance, deltaTime, onFailed: () => StartReturning("couldn't get out to the rest of the wreck"));
    }

    private DeckCrossing crossing;
    private Way wayAcross;

    private void CrossDeckTo(Hull room, float deltaTime)
    {
        if (cutter.Door != null)
        {
            OpenTheWay(room, deltaTime);
            crossing = null; // there may be a new way now
            return;
        }
        if (crossing == null || crossing.Goal != room || crossing.IsLost(character.WorldPosition))
        {
            wayAcross = Routes.FindWay(wreck, room, character, null, canCut: true);
            if (wayAcross == null) { GiveUpOnTarget("no way there"); return; }
            crossing = new DeckCrossing(room, wayAcross.Path.Select(w => w.WorldPosition), character.WorldPosition);
        }
        if (wayAcross.ShutDoor != null && TornDeck.Contains(wayAcross.InFront) &&
            Vector2.Distance(character.WorldPosition, wayAcross.InFront.WorldPosition) < MaxDistanceFromDoor)
        {
            if (OpenTheWay(room, deltaTime)) { crossing = null; } // somebody else has opened it already
            return;
        }
        Follow(deltaTime);
    }

    private const float MaxTimeBetweenRooms = 1.5f;
    private float betweenRoomsTimer;

    // The game's pathfinding doesn't always work in the corners of a wreck that aren't part of any room. If they're still there after a moment, take over.
    private bool TryGetIntoARoom(float deltaTime)
    {
        // Two parts of the wreck can have their entrances right next to each other, so it's easy to end up in the wrong one.
        bool isInWrongPart = character.CurrentHull != null && !party.Entrance.Rooms.Contains(character.CurrentHull);
        if (character.Submarine != wreck || (character.CurrentHull != null && !isInWrongPart) || cutter.Door != null) { betweenRoomsTimer = 0; return false; }
        betweenRoomsTimer += deltaTime;
        if (betweenRoomsTimer < MaxTimeBetweenRooms && !isInWrongPart) { return false; }
        if (crossing == null || crossing.Goal != room || crossing.IsLost(character.WorldPosition))
        {
            if (Routes.FindWayFromNearby(wreck, room, character, canCut: true, onlyInSight: isInWrongPart) is not { } way) { crossing = null; return false; }
            // If there's a door in the way, it has to be opened first.
            if (way.ShutDoor != null && !way.Path.Any(w => w.CurrentHull != null)) { return false; }
            RemoveSubObjective(ref goTo);
            crossing = new DeckCrossing(room, way.Path.Select(w => w.WorldPosition), character.WorldPosition);
        }
        Follow(deltaTime);
        return true;
    }

    // Returns false once they're out of the wreck, or in a room.
    private bool CrossDeckToGetOut(float deltaTime)
    {
        bool isInDeck = IsInTornDeck(wreck);
        if (crossing != null && crossing.Goal != null) { crossing = null; }
        if (crossing == null && !isInDeck) { return false; }
        if (Hull.FindHull(character.WorldPosition) != null) { crossing = null; return false; }
        if (character.Submarine == null && !isInDeck)
        {
            crossing = null;
            Log("is out of the wreck.");
            return false;
        }
        if (crossing == null || crossing.IsLost(character.WorldPosition))
        {
            if (Routes.FindPathOut(wreck, character, usedEntrance) is not { } path) { crossing = null; return false; }
            StopLeaving();
            crossing = new DeckCrossing(null, path.Select(w => w.WorldPosition), character.WorldPosition);
        }
        Follow(deltaTime);
        return true;
    }

    private void Follow(float deltaTime)
    {
        isSwimming = true;
        Vector2 direction = crossing.GetDirection(character.WorldPosition, deltaTime, () => Rand.Vector(1));
        Steer(direction);
        if (direction == Vector2.Zero) { crossing = null; } // still not there, so look again
    }

    // Returns true if there's nothing in the way anymore.
    private bool OpenTheWay(Hull room, float deltaTime)
    {
        // They may have been chased away in the meantime.
        if (cutter.Door != null && Vector2.Distance(character.WorldPosition, cutter.Door.Item.WorldPosition) > MaxDistanceFromEntrance) { cutter.Stop(); }
        if (cutter.Door == null && FindDoorToGuard() is { } guarded) { RemoveSubObjective(ref goTo); shutDoor = guarded; }
        else if (cutter.Door == null)
        {
            bool isOutside = !IsInWreck;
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
                    requiredCondition = () => TornDeck.Contains(way.InFront) ? IsInTornDeck(wreck)
                        : way.InFront.CurrentHull == null || character.CurrentHull == way.InFront.CurrentHull
                },
                onCompleted: () => RemoveSubObjective(ref goTo),
                onAbandon: () => GiveUpOnTarget("no path to the door"));
                return false;
            }
            shutDoor = way.ShutDoor;
        }
        CutResult result = cutter.Update(new DoorTarget(shutDoor), deltaTime, mayCut: !IsGuard);
        if (result == CutResult.Cutting && !isCutting) { Log("is cutting a door open."); }
        if (result == CutResult.Guarding && !isGuarding) { Log("is standing guard."); }
        isGuarding = result == CutResult.Guarding;
        if (result == CutResult.Done && isCutting) { Log("cut through the door."); }
        if (result == CutResult.Done) { startTimer = Rank * StartInterval; }
        if (result == CutResult.Failed) { Log("couldn't cut the door open."); GiveUpOnTarget("the door is shut"); }
        isCutting = result is CutResult.Cutting or CutResult.WaitingForCover && (isCutting || result == CutResult.Cutting);
        ResetProgress();
        return false;
    }

    // Nobody else has to get right up to the door, just close enough to see whoever's cutting it. There may not be room for everyone, like on a ladder.
    private Door FindDoorToGuard() => party.IsSpreadOut && !IsGuard ? null : party.OthersThan(this).OfType<SalvageDive>()
        .Where(o => !o.IsGuard && o.cutter.Door is { CanBeTraversed: false } && Vector2.Distance(o.character.WorldPosition, character.WorldPosition) < MaxDistanceToGuard &&
            Vector2.Distance(o.cutter.Door.Item.WorldPosition, character.WorldPosition) < MaxDistanceFromEntrance &&
            character.Submarine == wreck && o.character.Submarine == wreck &&
            Submarine.CheckVisibility(character.SimPosition, o.character.SimPosition, ignoreLevel: true) == null)
        .Select(o => o.cutter.Door).FirstOrDefault();

    private const float MaxDistanceToGuard = 400;
    private const float MaxDistanceFromEntrance = 500;
    private const float MaxDistanceFromDoor = 150;
    private Door shutDoor;
    private bool isCutting, isGuarding;
    private float entranceTimer;

    private const float StartInterval = 0.8f;
    private float startTimer;
    private Hull lastRoom;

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

    private const float RetryDelay = 3;
    private float retryTimer;
    private Hull lastFailedRoom;

    private int triesToFollow;
    private bool isLeftBehind, hasLeftSection;
    private readonly HashSet<Hull> retried = new();

    private void GiveUpOnTarget(string reason)
    {
        Hull failedRoom = room;
        bool wasAtEntrance = atEntrance;
        StopGoingToRoom();
        RemoveSubObjective(ref goTo);
        ResetProgress();
        if (!canEnterWreck || party.Entrance == null) { StartReturning("couldn't get to the wreck"); return; }
        bool isInside = IsInWreck;
        bool isRoom = (isInside || wasAtEntrance) && failedRoom != null;
        Vector2 position = isRoom ? failedRoom.WorldPosition : party.Entrance.Outside.WorldPosition;
        // It can be crowded, or they were on a ladder and the game wasn't sure where they are. That's no reason for everyone to skip the room.
        if (!IsGuard && isInside && failedRoom != null && retried.Add(failedRoom)) { retryTimer = RetryDelay; return; }
        if (IsGuard && isInside)
        {
            retryTimer = RetryDelay;
            if (failedRoom == lastFailedRoom) { return; }
            lastFailedRoom = failedRoom;
        }
        Log($"couldn't get to {(isRoom ? $"room {failedRoom.DisplayName?.Value}" : "the entrance")} ({reason}). They're {(isInside ? "inside" : "outside")} the wreck, "
            + $"{(int)(Vector2.Distance(character.WorldPosition, position) / 100)} m away from it.");
        if (isInside) { party.SkipRoom(this, failedRoom); }
        else
        {
            atEntrance = false;
            if (!party.SkipEntrance(this, party.Entrance) && ++triesToFollow >= MaxTriesToFollow) { isLeftBehind = true; StartReturning("couldn't follow the others"); }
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
        if (IsGuard || !Collect(deltaTime)) { LookAround(deltaTime); }
    }

    private const float MaxTimePerItem = 12;
    private const float ReachDistance = 110;
    private readonly HashSet<Item> ignored = new();
    private Item collecting;
    private float collectTimer;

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

    private void StopCollecting()
    {
        if (collecting != null) { loot.Unclaim(collecting); }
        collecting = null;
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
        if (IsTakingPart && !(IsGuard && isLeftBehind)) { party.GoHome($"{character.Name} is going back"); }
        stage = Stage.Returning;
    }

    private void Return(float deltaTime)
    {
        if (character.Submarine == home && character.CurrentHull != null)
        {
            RemoveSubObjective(ref goHome);
            if (WaitToEnter()) { return; }
            Log("is back on the sub.");
            RemoveSubObjective(ref goTo);
            stage = Stage.Unloading;
            return;
        }
        if (CrossDeckToGetOut(deltaTime)) { return; }
        if (IsInWreck)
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

    private bool atHomeExit, wasTrapped;
}
