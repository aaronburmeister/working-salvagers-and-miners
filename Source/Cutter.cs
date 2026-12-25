using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Extensions;
using Barotrauma.Items.Components;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace WorkingSalvagersAndMiners;

public enum CutResult { Cutting, WaitingForCover, Guarding, Done, Failed }

/// <summary>Cuts a door, ice or ore with a plasma cutter. If somebody else is already doing that, keeps out of their way with a weapon at the ready.</summary>
public sealed class Cutter
{
    private const float MaxCuttingTime = 60;
    private const float WaitingDistance = 220;
    private const float MaxTimeToGetReady = 3;
    private const float MaxWaitForCover = 20;
    private const float MaxAimError = 0.35f;
    private const float LineWidth = 25; // where nobody should be when it's on
    private const float KeepClear = 70; // from that line, for the others
    private const float MaxShootingDistance = 400;
    private const float TimeToAim = 0.4f;
    private const float TimeToShatter = 0.2f; // just long enough to see the beam
    private const float MaxTimeBlocked = 2; // before the one in front takes over

    private static readonly Identifier CutterIdentifier = "plasmacutter".ToIdentifier();
    private static readonly Identifier WeaponTag = "rangedweapon".ToIdentifier();
    private static readonly Identifier AmmoTag = "handheldammo".ToIdentifier();
    private static readonly Dictionary<CutTarget, Cutter> AtWork = new();
    private static readonly ConditionalWeakTable<Character, Cutter> Cutters = new();

    private readonly Character character;
    private readonly HumanAIController ai;
    private readonly Func<CutTarget, bool> isCovered;
    private readonly Func<Vector2, bool> isDangerous;
    private float timer, guardTimer, coverTimer, blockedTimer, beamTimer;
    private bool hasStarted, isAllowedToCut;

    public CutTarget Target { get; private set; }
    public Door Door => (Target as DoorTarget)?.Door;

    /// <summary>Whether they're ready to protect whoever's cutting.</summary>
    public bool IsOnGuard { get; private set; }

    /// <param name="isDangerous">Places to stay away from while standing guard.</param>
    public Cutter(Character character, Func<CutTarget, bool> isCovered, Func<Vector2, bool> isDangerous = null)
    {
        this.isDangerous = isDangerous ?? (_ => false);
        this.isCovered = isCovered;
        this.character = character;
        ai = (HumanAIController)character.AIController;
        Cutters.AddOrUpdate(character, this);
    }

    public static bool HasCutter(Character character) => FindCutter(character) != null;

    // Only one that has something left in its tank.
    private static Item FindCutter(Character character) =>
        character.Inventory?.FindItem(i => i.Prefab.Identifier == CutterIdentifier && i.OwnInventory != null && i.OwnInventory.AllItems.Any(tank => tank.Condition > 0), recursive: true);

    public void Stop()
    {
        if (Target != null && AtWork.GetValueOrDefault(Target) == this) { AtWork.Remove(Target); }
        Target = null;
        timer = guardTimer = coverTimer = blockedTimer = beamTimer = 0;
        IsOnGuard = hasStarted = false;
    }

    private bool IsWorking => Target != null && !character.Removed && !character.IsDead && !character.IsIncapacitated;

    /// <param name="mayCut">False if it's somebody else's turn.</param>
    public CutResult Update(CutTarget target, float deltaTime, bool mayCut = true)
    {
        if (target != Target) { Stop(); Target = target; }
        if (target.IsDone) { Stop(); return CutResult.Done; }
        isAllowedToCut = mayCut;
        if (!mayCut && AtWork.GetValueOrDefault(target) == this) { AtWork.Remove(target); }

        if (!mayCut || (AtWork.TryGetValue(target, out Cutter other) && other != this && other.IsWorking))
        {
            StandGuard(deltaTime);
            return CutResult.Guarding;
        }
        IsOnGuard = false;
        Item cutter = FindCutter(character);
        if (cutter == null && target is ObstacleTarget { Obstacle: Shards })
        {
            if (FindLoadedWeapon() is not { } weapon) { StandGuard(deltaTime); return CutResult.Guarding; }
            AtWork[target] = this;
            timer += deltaTime;
            if (timer > MaxCuttingTime) { target.GiveUp(); Stop(); return CutResult.Failed; }
            if (Hold(weapon)) { ShootAt(weapon, deltaTime); }
            return CutResult.Cutting;
        }
        if (cutter == null) { Stop(); return CutResult.Failed; }
        AtWork[target] = this;

        // Don't start before the others are ready.
        coverTimer += deltaTime;
        hasStarted |= coverTimer > MaxWaitForCover || !target.NeedsCover || isCovered(target);
        if (hasStarted) { timer += deltaTime; }
        if (timer > MaxCuttingTime)
        {
            target.GiveUp();
            Stop();
            return CutResult.Failed;
        }
        if (Hold(cutter)) { Cut(cutter, deltaTime); }
        if (blockedTimer > MaxTimeBlocked && TryHandOver()) { return CutResult.Guarding; }
        return hasStarted ? CutResult.Cutting : CutResult.WaitingForCover;
    }

    private Item FindLoadedWeapon() => character.Inventory.FindItem(i => i.HasTag(WeaponTag) && i.OwnInventory != null &&
        i.OwnInventory.AllItems.Any(ammo => ammo.Condition > 0 && ammo.HasTag(AmmoTag)), recursive: false);

    // Guards don't have a cutter, but crystals also break when they're shot.
    private void ShootAt(Item weapon, float deltaTime)
    {
        Vector2 from = character.AnimController.AimSourceWorldPos;
        Vector2 target = Target.AimPoint(from);
        ai.SteeringManager.Reset();
        character.ReleaseSecondaryItem();
        Vector2 toTarget = target - from;
        if (toTarget.Length() > MaxShootingDistance) { Swim(toTarget); }
        else if (toTarget.Length() < WaitingDistance) { Swim(-toTarget); }
        character.CursorPosition = target - (character.Submarine?.Position ?? Vector2.Zero);
        character.SetInput(InputType.Aim, hit: false, held: true);
        Face();
        if (toTarget.Length() > MaxShootingDistance || weapon.body == null || FindFriendInTheWay(weapon.WorldPosition, target) != null) { beamTimer = 0; return; }
        Vector2 aim = VectorExtensions.Forward(weapon.body.TransformedRotation);
        if (MathF.Abs(MathUtils.GetShortestAngle(MathUtils.VectorToAngle(aim), MathUtils.VectorToAngle(toTarget))) > MaxAimError) { return; }
        beamTimer += deltaTime;
        if (beamTimer < TimeToAim) { return; }
        character.SetInput(InputType.Shoot, hit: false, held: true);
        weapon.Use(deltaTime, user: character);
        if (beamTimer > TimeToAim + TimeToShatter) { ((ObstacleTarget)Target).Obstacle.Shatter(character, deltaTime); }
    }

    public void HoldWeapon()
    {
        if (character.Inventory.FindItem(i => i.HasTag(WeaponTag), recursive: false) is { } weapon) { Hold(weapon); }
    }

    private void StandGuard(float deltaTime)
    {
        HoldWeapon();
        guardTimer += deltaTime;
        IsOnGuard = guardTimer > MaxTimeToGetReady || Vector2.Distance(character.WorldPosition, Target.Position) >= WaitingDistance;
        ai.SteeringManager.Reset();
        Vector2 away = character.WorldPosition - Target.Position;
        Vector2 direction = Target.Away(away);
        if (AtWork.TryGetValue(Target, out Cutter worker) && worker != this && worker.IsWorking && IsInTheWayOf(worker, out Vector2 sidestep)) { Swim(sidestep); }
        else if (away.LengthSquared() < WaitingDistance * WaitingDistance && !isDangerous(character.WorldPosition + direction * 100)) { Swim(direction); }
        // Keep the gun on the target, also while backing away from it.
        character.CursorPosition = Target.Position - (character.Submarine?.Position ?? Vector2.Zero);
        character.SetInput(InputType.Aim, hit: false, held: true);
        Face();
    }

    private bool Hold(Item item)
    {
        if (character.HasEquippedItem(item, predicate: CharacterInventory.IsHandSlotType)) { return true; }
        var slots = item.AllowedSlots.Where(CharacterInventory.IsHandSlotType).ToList();
        if (character.TryPutItem(item, slots)) { return true; }
        // Put away what they're holding first.
        foreach (Item held in character.HeldItems.ToList()) { character.Unequip(held); }
        return character.TryPutItem(item, slots);
    }

    private void Cut(Item cutter, float deltaTime)
    {
        Vector2 from = character.AnimController.AimSourceWorldPos;
        Vector2 target = Target.AimPoint(from);

        character.ReleaseSecondaryItem();
        ai.SteeringManager.Reset();
        Vector2 toTarget = target - from;
        if (toTarget.Length() > Target.MaxDistance) { Swim(toTarget); }
        else if (Target.Distance(toTarget) < Target.MinDistance) { Swim(Target.Away(-toTarget)); }

        character.CursorPosition = target - (character.Submarine?.Position ?? Vector2.Zero);
        character.SetInput(InputType.Aim, hit: false, held: true);
        Face();
        if (character.AnimController.InWater && character.AnimController.GetLimb(LimbType.Torso) is { } torso)
        {
            // Turn towards it, like bots do when they're welding.
            Vector2 toCursor = (ConvertUnits.ToSimUnits(character.CursorPosition) - torso.SimPosition) * character.AnimController.Dir;
            character.AnimController.Collider.SmoothRotate(MathUtils.VectorToAngle(toCursor), 5);
        }

        if (toTarget.Length() > Target.MaxDistance + 45 || cutter.body == null) { return; }
        Vector2 aim = VectorExtensions.Forward(cutter.body.TransformedRotation);
        if (MathF.Abs(MathUtils.GetShortestAngle(MathUtils.VectorToAngle(aim), MathUtils.VectorToAngle(toTarget))) > MaxAimError) { return; }
        blocker = FindFriendInTheWay(cutter.WorldPosition, target);
        blockedTimer = blocker == null ? 0 : blockedTimer + deltaTime;
        if (!hasStarted || blocker != null) { return; }
        character.SetInput(InputType.Shoot, hit: false, held: true);
        cutter.GetComponent<RepairTool>()?.Use(deltaTime, character);
        beamTimer += deltaTime;
        if (beamTimer > TimeToShatter && Target is ObstacleTarget { Obstacle: var obstacle }) { obstacle.Shatter(character, deltaTime); }
    }

    private Character blocker;

    private Character FindFriendInTheWay(Vector2 from, Vector2 to) => Character.CharacterList.FirstOrDefault(c =>
        c != character && !c.IsDead && ai.IsFriendly(c) && c.AnimController.Limbs.Any(limb => LineOfFire.IsInTheWay(from, to, limb.WorldPosition, LineWidth)));

    // Whoever's between them and the target may as well do it, instead of both waiting for each other in a narrow tunnel.
    private bool TryHandOver()
    {
        if (blocker == null || !Cutters.TryGetValue(blocker, out Cutter other) || !Equals(other.Target, Target) || !other.isAllowedToCut || !other.IsWorking || !HasCutter(blocker)) { return false; }
        CutTarget target = Target;
        // They've all been waiting already.
        (other.hasStarted, other.coverTimer, other.timer, other.IsOnGuard) = (hasStarted, coverTimer, timer, false);
        Stop();
        Target = target;
        AtWork[target] = other;
        return true;
    }

    // Get out of the way sideways, because backing off would only push them into whoever's cutting.
    private bool IsInTheWayOf(Cutter worker, out Vector2 sidestep)
    {
        sidestep = Vector2.Zero;
        Vector2 from = worker.character.AnimController.AimSourceWorldPos;
        Vector2 to = Target.AimPoint(from), position = character.WorldPosition;
        if (!LineOfFire.IsInTheWay(from, to, position, KeepClear) &&
            !character.AnimController.Limbs.Any(l => LineOfFire.IsInTheWay(from, to, l.WorldPosition, LineWidth * 1.5f))) { return false; }
        sidestep = LineOfFire.Sidestep(from, to, position, KeepClear + 10,
            (side, distance) => SwimRoute.IsClear(position, position + side * distance) && !isDangerous(position + side * distance));
        return true;
    }

    private void Face() => character.AnimController.TargetDir = Target.Position.X > character.WorldPosition.X ? Direction.Right : Direction.Left;

    private void Swim(Vector2 direction) => ai.SteeringManager.SteeringManual(1, Vector2.Normalize(direction));
}
