using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace WorkingSalvagersAndMiners;

/// <summary>One round trip: leave the sub, swim into a cave with the others, cut some ore loose, and bring it home.</summary>
public sealed class MiningDive : Dive
{
    private enum Stage { Leaving, SwimmingToMouth, SwimmingToOre, Mining, Returning, Unloading }

    private const float MaxWaitAtMouth = 40;
    private const float MaxTimePerSwim = 240;
    private const float CloseToVein = 450; // near enough to work on it
    private const float MaxDistanceFromObstacle = 600;
    private const float ReachDistance = 110;
    private const float MaxTimePerPiece = 30;
    private const float CloseToHome = 700;
    private const float OxygenPerMeter = 0.15f; // percent, for someone who's slowed down by an injury, with something to spare

    private readonly Mine mine;
    private readonly MiningParty party;
    private readonly Cutter cutter;
    private readonly CaveSwimmer swimmer;
    private readonly HashSet<Item> ignored = new();
    private float minOxygen;

    private Stage stage = Stage.Leaving;
    private Item collecting;
    private float swimTimer, mouthTimer, collectTimer, returnTimer, lookAroundTimer;
    private bool isCutting, isGuarding, isNearHome, atHomeExit;
    private Vector2 lookAroundSpot;

    public MiningDive(Character character, AIObjectiveManager objectiveManager, Submarine home, Mine mine, MiningParty party)
        : base(character, objectiveManager, home)
    {
        this.mine = mine;
        this.party = party;
        minOxygen = Math.Max(10 + mine.Effort / 100 * OxygenPerMeter, MinOxygen);
        cutter = new Cutter(character, isCovered: target => party.IsCovered(this, target), isDangerous: p => !mine.Map.IsSafe(p));
        swimmer = new CaveSwimmer(mine.Map, home);
        party.Join(this);
    }

    public override bool IsTakingPart => !Finished && stage is not (Stage.Returning or Stage.Unloading) && !character.Removed && !character.IsDead && !character.IsIncapacitated;
    public override bool IsHome => Finished || stage == Stage.Unloading;
    public bool HasReachedMouth { get; private set; }
    public bool IsCollecting => collecting != null;
    /// <summary>What they're ready to protect somebody else at, while they're cutting it.</summary>
    public CutTarget GuardedTarget => cutter.IsOnGuard ? cutter.Target : null;
    private CutTarget CurrentTarget => cutter.Target;
    /// <summary>Whether they can see this one from close by. Otherwise, there's no point in waiting for them to stand guard.</summary>
    public bool IsNear(MiningDive other) =>
        IsCloseTo(other.character.WorldPosition, EscortDistance * 1.5f) && SwimRoute.IsClear(character.WorldPosition, other.character.WorldPosition);

    protected override Submarine SubToLeave => stage == Stage.Leaving ? home : null;
    protected override IEnumerable<Dive> OtherDives => party.OthersThan(this);
    // In open water, the game makes them look around for enemies by itself.
    protected override bool IsInside => false;

    protected override void ResetProgress() => swimTimer = 0;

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

        if (leftHomeTime == null)
        {
            leftHomeTime = Timing.TotalTimeUnpaused;
            // Enough to get back, but if they don't have much to begin with, at least give it a try.
            minOxygen = Math.Min(minOxygen, Math.Max(OxygenLeft / 2, MinOxygen));
        }
        CheckOxygen();
        LookForEnemies(deltaTime);
        party.Update();
        if (stage == Stage.Returning) { return; }
        if (party.HomeReason != null) { StartReturning(party.HomeReason); }
        else if (Timing.TotalTimeUnpaused > leftHomeTime + MaxTimeOutside) { StartReturning("time's up"); }
        else if (OxygenLeft < minOxygen) { StartReturning("low on oxygen"); }
        else if (IsBadlyHurt) { StartReturning("badly hurt"); }
    }

    protected override void Continue(float deltaTime)
    {
        if (stage is Stage.SwimmingToMouth or Stage.SwimmingToOre or Stage.Mining && character.Submarine == home)
        {
            // Back inside, for example because they fled from something.
            StopWorking();
            StopLeaving();
            swimmer.Reset();
            stage = Stage.Leaving;
        }
        hasSwum = false;
        switch (stage)
        {
            case Stage.Leaving:
                if (TryLeaveHome(deltaTime)) { cutter.HoldWeapon(); stage = HasReachedMouth ? Stage.SwimmingToOre : Stage.SwimmingToMouth; }
                break;
            case Stage.SwimmingToMouth: SwimToMouth(deltaTime); break;
            case Stage.SwimmingToOre when IsGuard: Escort(deltaTime); break;
            case Stage.SwimmingToOre: SwimToOre(deltaTime); break;
            case Stage.Mining: DoMining(deltaTime); break;
            case Stage.Returning: Return(deltaTime); break;
            case Stage.Unloading: Unload(); break;
        }
        AvoidCrystals();
    }

    private const float ReactionTime = 0.5f;
    private const float RoomForWorking = 15, RoomForWaiting = 60, RoomForSwimming = 60; // between them and any crystals

    private bool hasSwum;

    // While they're busy at the ore or waiting for someone, a current can push them around.
    private void AvoidCrystals()
    {
        bool isAtWork = stage == Stage.Mining || (stage == Stage.SwimmingToOre && IsGuard);
        if (!isAtWork || hasSwum || IsCollecting || (cutter.Target is ObstacleTarget && !isGuarding)) { return; }
        float room = isCutting ? RoomForWorking : RoomForWaiting;
        if (mine.Map.AwayFromCrystals(character.WorldPosition + Velocity * ReactionTime, room) is { } away) { Steer(away * 100); }
    }

    private bool IsCloseTo(Vector2 position, float distance) => Vector2.Distance(character.WorldPosition, position) < distance;

    // Goes one step further on the way through the cave, and cuts anything that's in the way. Returns false if there's no way.
    private bool Swim(Vector2 target, float deltaTime, Func<Vector2, bool> isGoal = null)
    {
        // Finish what they started, even if they've drifted a bit.
        if (cutter.Target is ObstacleTarget { IsDone: false } started && IsCloseTo(started.AimPoint(character.WorldPosition), MaxDistanceFromObstacle))
        {
            Clear(started, deltaTime);
            return true;
        }
        if (cutter.Target is ObstacleTarget { IsDone: true } cleared)
        {
            if (isCutting) { Log(IsGuard ? $"shot {cleared.Obstacle.Name}." : $"cut through {cleared.Obstacle.Name}."); }
            cutter.Stop();
            isCutting = isGuarding = false;
            swimmer.Reset();
            cutter.HoldWeapon(); // there's a flashlight on it
        }
        swimTimer += deltaTime;
        if (swimTimer > MaxTimePerSwim) { return false; }
        Vector2 direction = swimmer.GetDirection(character.WorldPosition, target, deltaTime, isGoal);
        if (swimmer.IsStranded) { return false; }
        if (swimmer.Obstacle != null)
        {
            Clear(new ObstacleTarget(swimmer.Obstacle, mine.Map), deltaTime);
            return true;
        }
        // Everyone picks up their own piece, so that's not something to stand in line for.
        if (stage != Stage.Mining && ShouldWaitInLine(deltaTime)) { direction = Vector2.Zero; }
        // They don't turn on the spot, and they sink a bit when they wait, so don't get swept into any crystals.
        hasSwum = true;
        if (mine.Map.AwayFromCrystals(character.WorldPosition + Velocity * ReactionTime, RoomForSwimming) is { } away) { direction += away * 1.5f; }
        Steer(direction * 100);
        return true;
    }

    private void Clear(ObstacleTarget target, float deltaTime)
    {
        CutResult result = Cut(target, deltaTime, mayCut: !IsGuard || target.Obstacle is Shards,
            IsGuard ? $"is shooting at {target.Obstacle.Name} to clear the way." : $"is cutting through {target.Obstacle.Name}.");
        if (result is CutResult.Done or CutResult.Failed) { swimmer.Reset(); }
        if (result == CutResult.Failed)
        {
            Log($"couldn't cut through {target.Obstacle.Name}.");
            mine.Map.Uncuttable.Add(target.Obstacle);
        }
    }

    private CutResult Cut(CutTarget target, float deltaTime, bool mayCut, string message)
    {
        CutResult result = cutter.Update(target, deltaTime, mayCut);
        if (result == CutResult.Cutting && !isCutting) { Log(message); }
        if (result == CutResult.Guarding && !isGuarding) { Log("is standing guard."); }
        isGuarding = result == CutResult.Guarding;
        isCutting = result == CutResult.Cutting || (result == CutResult.WaitingForCover && isCutting);
        ResetProgress();
        return result;
    }

    private void StopWorking()
    {
        cutter.Stop();
        isCutting = isGuarding = false;
        StopCollecting();
    }

    private void SwimToMouth(float deltaTime)
    {
        if (!HasReachedMouth)
        {
            if (!IsCloseTo(mine.Mouth, ArrivedDistance * 1.5f))
            {
                if (!Swim(mine.Mouth, deltaTime)) { StartReturning("couldn't get to the cave"); }
                return;
            }
            Log("is at the cave.");
            HasReachedMouth = true;
        }
        // Go in together.
        mouthTimer += deltaTime;
        if (mouthTimer < MaxWaitAtMouth && !party.IsEveryoneAtTheMouth(this))
        {
            WaitAt(mine.Mouth);
            return;
        }
        ResetProgress();
        swimmer.Reset();
        stage = Stage.SwimmingToOre;
    }

    private bool IsAtVein => IsCloseTo(mine.Vein.Front, 200) && SwimRoute.IsClear(character.WorldPosition, mine.Vein.Front);

    private void SwimToOre(float deltaTime)
    {
        if (!IsAtVein)
        {
            if (!Swim(mine.Vein.Front, deltaTime)) { StartReturning("couldn't get to the ore"); }
            return;
        }
        if (!wasAtVein) { Log(mine.Vein.IsGone ? "is there, but somebody has taken the ore already." : "is at the ore."); }
        wasAtVein = true;
        StopWorking();
        swimmer.Reset();
        ResetProgress();
        party.Arrive();
        cutter.HoldWeapon();
        stage = Stage.Mining;
    }

    private const float EscortDistance = 250; // from the miner that they're protecting

    // Guards stay close to a miner, wherever that one goes.
    private void Escort(float deltaTime)
    {
        if (party.WardOf(this) is not { } ward) { StartReturning("nobody's left to protect"); return; }
        Vector2 position = ward.character.WorldPosition;
        if (ward.CurrentTarget is { IsDone: false } target && IsCloseTo(target.Position, MaxDistanceFromObstacle) && SwimRoute.IsClear(character.WorldPosition, position))
        {
            swimmer.Reset();
            Cut(target, deltaTime, mayCut: false, "");
            return;
        }
        if (TakeTheLead(ward, deltaTime)) { return; }
        if (cutter.Target != null)
        {
            StopWorking();
            cutter.HoldWeapon();
        }
        ResetProgress();
        if (IsCloseTo(position, EscortDistance) && Parking.HasClearPath(character.WorldPosition, position))
        {
            swimmer.Reset();
            Steer(Vector2.Zero);
            return;
        }
        // If there's no way there, the miner may have squeezed through somewhere. Wait for them to come back.
        if (!Swim(position, deltaTime, p => Vector2.Distance(p, position) < EscortDistance * 0.8f && Parking.HasClearPath(p, position))) { swimmer.Reset(); Steer(Vector2.Zero); }
    }

    private const float MaxLead = 350, TooFarAhead = 500;

    // On the way in, the first guard goes ahead of everyone. Returns false if it's better to stay close to the miner.
    private bool TakeTheLead(MiningDive ward, float deltaTime)
    {
        Vector2 position = ward.character.WorldPosition;
        if (Rank != 0 || ward.stage != Stage.SwimmingToOre || !IsCloseTo(position, TooFarAhead)) { return false; }
        bool isWaiting = IsAtVein || (cutter.Target == null && (!IsCloseTo(position, MaxLead) || !SwimRoute.IsClear(character.WorldPosition, position)));
        if (!isWaiting) { return Swim(mine.Vein.Front, deltaTime); }
        ResetProgress();
        Steer(Vector2.Zero);
        return true;
    }

    private bool wasAtVein;

    private void DoMining(float deltaTime)
    {
        if (Collect(deltaTime)) { return; }
        if (!IsCloseTo(mine.Vein.Front, CloseToVein))
        {
            // Chased away, or back from getting a piece that had drifted off.
            StopWorking();
            swimmer.Reset();
            stage = Stage.SwimmingToOre;
            return;
        }
        if (mine.Vein.NextAttached is not { } ore)
        {
            cutter.Stop();
            LookAround(deltaTime);
            party.Finish();
            return;
        }
        MiningDive next = party.NextCutter;
        if (next == null) { party.GoHome("no way to cut the ore"); return; }
        if (ClearCrystals(next, deltaTime)) { return; }
        CutResult result = Cut(new OreTarget(ore, mine.Vein), deltaTime, mayCut: next == this, "is cutting some ore loose.");
        if (result == CutResult.Failed) { Log("couldn't cut the ore loose."); }
    }

    private const float TooCloseToOre = 200;

    // Before they start on the ore, get rid of any crystals that somebody could bump into there. Returns false if there aren't any (left).
    private bool ClearCrystals(MiningDive next, float deltaTime)
    {
        // Everyone else watches whoever's doing it.
        ObstacleTarget target = (next == this ? cutter.Target : next.CurrentTarget) as ObstacleTarget;
        if (target != null && (target.IsDone || mine.Map.Uncuttable.Contains(target.Obstacle))) { target = null; crystalTimer = 0; }
        if (target == null && next == this)
        {
            crystalTimer -= deltaTime;
            if (crystalTimer <= 0)
            {
                crystalTimer = 1;
                var places = mine.Vein.AttachedPositions.Append(mine.Vein.Front);
                if (mine.Map.FindCrystalNear(places, TooCloseToOre, mine.Vein.Front, character.WorldPosition) is { } crystal) { target = new ObstacleTarget(crystal, mine.Map); }
            }
        }
        if (target == null) { return false; }
        Cut(target, deltaTime, mayCut: next == this, "is clearing away some sharp crystals.");
        return true;
    }

    private float crystalTimer;

    // Returns false if there's nothing to pick up.
    private bool Collect(float deltaTime)
    {
        if (collecting != null && !mine.Vein.IsAvailable(collecting)) { StopCollecting(); } // somebody else was faster
        if (collecting == null)
        {
            Item found = mine.Vein.Claim(character, ignored.Concat(mine.Vein.Loose.Where(o => party.IsForSomeoneElse(this, o))).ToHashSet());
            if (found == null) { return false; }
            cutter.Stop();
            isCutting = isGuarding = false;
            collecting = found;
            collectTimer = 0;
            swimmer.Reset();
        }
        collectTimer += deltaTime;
        if (collectTimer > MaxTimePerPiece)
        {
            Log("couldn't get to a piece of ore.");
            ignored.Add(collecting);
            StopCollecting();
            return false;
        }
        ResetProgress();
        Vector2 toOre = collecting.WorldPosition - character.WorldPosition;
        HumanAIController.FaceTarget(collecting);
        if (toOre.Length() > ReachDistance)
        {
            // It sinks, so it can end up behind a corner, or in a corner where nobody fits.
            if (Parking.HasClearPath(character.WorldPosition, collecting.WorldPosition) && mine.Map.IsSafeWay(character.WorldPosition, collecting.WorldPosition)) { Steer(toOre); }
            else if (!Swim(collecting.WorldPosition, deltaTime, p => Vector2.Distance(p, collecting.WorldPosition) < ReachDistance)) { collectTimer = MaxTimePerPiece; }
            return true;
        }
        Steer(Vector2.Zero);
        if (character.Inventory.TryPutItem(collecting, character, AnySlot))
        {
            collected.Add(collecting);
            Log($"got some ore: {collecting.Name}.");
        }
        else { ignored.Add(collecting); } // no room for it
        StopCollecting();
        return true;
    }

    private void StopCollecting()
    {
        if (collecting != null) { mine.Vein.Unclaim(collecting); swimmer.Reset(); }
        collecting = null;
    }

    private void LookAround(float deltaTime)
    {
        lookAroundTimer -= deltaTime;
        if (lookAroundTimer <= 0)
        {
            lookAroundTimer = Rand.Range(3f, 6f);
            Vector2 spot = mine.Vein.Front + Rand.Vector(Rand.Range(50f, 250f));
            lookAroundSpot = SwimRoute.IsClear(character.WorldPosition, spot) && mine.Map.IsSafe(spot) && mine.Map.IsSafeWay(character.WorldPosition, spot) ? spot : mine.Vein.Front;
        }
        Vector2 toSpot = lookAroundSpot - character.WorldPosition;
        SteeringManager.Reset();
        if (toSpot.Length() > 50) { SteeringManager.SteeringManual(deltaTime, Vector2.Normalize(toSpot)); }
    }

    private void StartReturning(string reason)
    {
        Log($"is heading home ({reason}).");
        if (stage != Stage.Leaving) { StopLeaving(); }
        StopWorking();
        swimmer.Reset();
        ResetProgress();
        // Nobody stays behind on their own.
        if (IsTakingPart) { party.GoHome($"{character.Name} is going back"); }
        stage = Stage.Returning;
        if (character.Submarine != home) { cutter.HoldWeapon(); }
    }

    private void Return(float deltaTime)
    {
        if (character.Submarine == home)
        {
            if (character.CurrentHull == null) { TryGoInside(deltaTime); return; }
            if (WaitToEnter()) { return; }
            Log("is back on the sub.");
            stage = Stage.Unloading;
            return;
        }
        if (homeExit != null && !isNearHome)
        {
            // Any place around the sub will do. From there, they can go around the hull.
            aroundHome ??= Routes.OutsideOf(home).Where(Routes.IsInOpenWater).ToList();
            bool IsNear(Vector2 position) => aroundHome.Any(w => Vector2.Distance(position, w.WorldPosition) < CloseToHome && SwimRoute.IsClear(position, w.WorldPosition));
            if (!IsNear(character.WorldPosition))
            {
                if (Swim(homeExit.Outside.WorldPosition, deltaTime, IsNear)) { return; }
                // Start over. The way may have been blocked by something that moves.
                Log("is having trouble finding the way back.");
                swimmer.Reset();
                ResetProgress();
                if (!IsCloseTo(home.WorldPosition, 3000)) { Steer(Rand.Vector(100)); return; }
            }
            isNearHome = true;
            cutter.Stop();
        }
        if (homeExit != null && !atHomeExit)
        {
            if (SwimToWaypoint(homeExit.Outside, null, deltaTime)) { atHomeExit = true; }
            return;
        }
        TryGoInside(deltaTime);
    }

    private List<WayPoint> aroundHome;

    private void TryGoInside(float deltaTime)
    {
        returnTimer -= deltaTime;
        if (returnTimer > 0) { return; }
        TryAddSubObjective(ref goHome, CreateReturnObjective,
            onCompleted: () => RemoveSubObjective(ref goHome),
            onAbandon: () => { RemoveSubObjective(ref goHome); returnTimer = RetryReturnDelay; atHomeExit = isNearHome = false; });
    }
}
