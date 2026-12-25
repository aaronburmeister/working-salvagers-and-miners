using System;
using System.Collections.Generic;
using System.Linq;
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
    private const float MaxDistance = 150, MinDistance = 90; // from the target
    private const float MaxCuttingTime = 60;
    private const float WaitingDistance = 220;
    private const float MaxTimeToGetReady = 3;
    private const float MaxWaitForCover = 20;
    private const float MaxAimError = 0.35f;

    private static readonly Identifier CutterIdentifier = "plasmacutter".ToIdentifier();
    private static readonly Identifier WeaponTag = "rangedweapon".ToIdentifier();
    private static readonly Dictionary<CutTarget, Cutter> AtWork = new();

    private readonly Character character;
    private readonly HumanAIController ai;
    private readonly Func<CutTarget, bool> isCovered;
    private readonly Func<Vector2, bool> isDangerous;
    private float timer, guardTimer, coverTimer;
    private bool hasStarted;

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
    }

    public static bool HasCutter(Character character) => FindCutter(character) != null;

    // Only one that has something left in its tank.
    private static Item FindCutter(Character character) =>
        character.Inventory?.FindItem(i => i.Prefab.Identifier == CutterIdentifier && i.OwnInventory != null && i.OwnInventory.AllItems.Any(tank => tank.Condition > 0), recursive: true);

    public void Stop()
    {
        if (Target != null && AtWork.GetValueOrDefault(Target) == this) { AtWork.Remove(Target); }
        Target = null;
        timer = guardTimer = coverTimer = 0;
        IsOnGuard = hasStarted = false;
    }

    private bool IsWorking => Target != null && !character.Removed && !character.IsDead && !character.IsIncapacitated;

    /// <param name="mayCut">False if it's somebody else's turn.</param>
    public CutResult Update(CutTarget target, float deltaTime, bool mayCut = true)
    {
        if (target != Target) { Stop(); Target = target; }
        if (target.IsDone) { Stop(); return CutResult.Done; }

        if (!mayCut || (AtWork.TryGetValue(target, out Cutter other) && other != this && other.IsWorking))
        {
            StandGuard(deltaTime);
            return CutResult.Guarding;
        }
        IsOnGuard = false;
        Item cutter = FindCutter(character);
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
        return hasStarted ? CutResult.Cutting : CutResult.WaitingForCover;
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
        if (away.LengthSquared() < WaitingDistance * WaitingDistance && !isDangerous(character.WorldPosition + direction * 100)) { Swim(direction); }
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
        if (toTarget.Length() > MaxDistance) { Swim(toTarget); }
        else if (Target.Distance(toTarget) < MinDistance) { Swim(Target.Away(-toTarget)); }

        character.CursorPosition = target - (character.Submarine?.Position ?? Vector2.Zero);
        character.SetInput(InputType.Aim, hit: false, held: true);
        Face();
        if (character.AnimController.InWater && character.AnimController.GetLimb(LimbType.Torso) is { } torso)
        {
            // Turn towards it, like bots do when they're welding.
            Vector2 toCursor = (ConvertUnits.ToSimUnits(character.CursorPosition) - torso.SimPosition) * character.AnimController.Dir;
            character.AnimController.Collider.SmoothRotate(MathUtils.VectorToAngle(toCursor), 5);
        }

        if (toTarget.Length() > MaxDistance * 1.3f || cutter.body == null) { return; }
        Vector2 aim = VectorExtensions.Forward(cutter.body.TransformedRotation);
        if (MathF.Abs(MathUtils.GetShortestAngle(MathUtils.VectorToAngle(aim), MathUtils.VectorToAngle(toTarget))) > MaxAimError) { return; }
        if (!hasStarted) { return; }
        if (IsFriendInTheWay(cutter.WorldPosition, target)) { return; }
        character.SetInput(InputType.Shoot, hit: false, held: true);
        cutter.GetComponent<RepairTool>()?.Use(deltaTime, character);
    }

    private bool IsFriendInTheWay(Vector2 from, Vector2 to)
    {
        Vector2 direction = to - from;
        float length = direction.Length();
        if (length < 1) { return false; }
        direction /= length;
        return Character.CharacterList.Any(c => c != character && !c.IsDead && ai.IsFriendly(c) && c.AnimController.Limbs.Any(limb =>
        {
            Vector2 toLimb = limb.WorldPosition - from;
            float along = Vector2.Dot(toLimb, direction);
            return along > 0 && along < length && MathF.Abs(toLimb.X * direction.Y - toLimb.Y * direction.X) < 25;
        }));
    }

    private void Face() => character.AnimController.TargetDir = Target.Position.X > character.WorldPosition.X ? Direction.Right : Direction.Left;

    private void Swim(Vector2 direction) => ai.SteeringManager.SteeringManual(1, Vector2.Normalize(direction));
}
