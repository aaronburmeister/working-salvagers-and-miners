using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Extensions;
using Barotrauma.Items.Components;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace SalvagersFindWrecks;

public enum CutResult { Cutting, WaitingForCover, Guarding, Done, Failed }

/// <summary>Cuts a door open with a plasma cutter. If somebody else is already doing that, keeps out of their way with a weapon at the ready.</summary>
public sealed class DoorCutter
{
    private const float MaxDistance = 150, MinDistance = 90; // from the door
    private const float MaxCuttingTime = 60;
    private const float WaitingDistance = 220;
    private const float MaxTimeToGetReady = 3;
    private const float MaxWaitForCover = 20;
    private const float MaxAimError = 0.35f;

    private static readonly Identifier CutterIdentifier = "plasmacutter".ToIdentifier();
    private static readonly Identifier WeaponTag = "rangedweapon".ToIdentifier();
    private static readonly Dictionary<Door, DoorCutter> AtWork = new();

    private readonly Character character;
    private readonly HumanAIController ai;
    private readonly Func<Door, bool> isCovered;
    private float timer, guardTimer, coverTimer;
    private bool hasStarted;

    public Door Door { get; private set; }

    /// <summary>Whether they're ready to protect whoever's cutting the door open.</summary>
    public bool IsOnGuard { get; private set; }

    public DoorCutter(Character character, Func<Door, bool> isCovered)
    {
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
        if (Door != null && AtWork.GetValueOrDefault(Door) == this) { AtWork.Remove(Door); }
        Door = null;
        timer = guardTimer = coverTimer = 0;
        IsOnGuard = hasStarted = false;
    }

    private bool IsWorking => Door != null && !character.Removed && !character.IsDead && !character.IsIncapacitated;

    public CutResult Update(Door door, float deltaTime)
    {
        if (door != Door) { Stop(); Door = door; }
        if (door.CanBeTraversed) { Stop(); return CutResult.Done; }

        if (AtWork.TryGetValue(door, out DoorCutter other) && other != this && other.IsWorking)
        {
            StandGuard(deltaTime);
            return CutResult.Guarding;
        }
        IsOnGuard = false;
        Item cutter = FindCutter(character);
        if (cutter == null) { Stop(); return CutResult.Failed; }
        AtWork[door] = this;

        // Don't start before the others are ready.
        coverTimer += deltaTime;
        hasStarted |= coverTimer > MaxWaitForCover || isCovered(door);
        if (hasStarted) { timer += deltaTime; }
        if (timer > MaxCuttingTime)
        {
            Routes.Uncuttable.Add(door);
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
        IsOnGuard = guardTimer > MaxTimeToGetReady || Vector2.Distance(character.WorldPosition, Door.Item.WorldPosition) >= WaitingDistance;
        ai.SteeringManager.Reset();
        Vector2 away = character.WorldPosition - Door.Item.WorldPosition;
        if (away.LengthSquared() < WaitingDistance * WaitingDistance) { Swim(Away(away)); }
        // Keep the gun on the door, also while backing away from it.
        character.CursorPosition = Door.Item.WorldPosition - (character.Submarine?.Position ?? Vector2.Zero);
        character.SetInput(InputType.Aim, hit: false, held: true);
        ai.FaceTarget(Door.Item);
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
        // Aim at the nearest part of the door, instead of at the middle.
        Rectangle rect = Door.Item.WorldRect;
        Vector2 from = character.AnimController.AimSourceWorldPos;
        const float margin = 20;
        Vector2 target = Door.IsHorizontal
            ? new Vector2(Clamp(from.X, rect.X + margin, rect.Right - margin), Door.Item.WorldPosition.Y)
            : new Vector2(Door.Item.WorldPosition.X, Clamp(from.Y, rect.Y - rect.Height + margin, rect.Y - margin));

        character.ReleaseSecondaryItem();
        ai.SteeringManager.Reset();
        Vector2 toDoor = target - from;
        // Only look at how far they are from the plane of the door, because they might be floating in a corner.
        float distance = Door.IsHorizontal ? MathF.Abs(toDoor.Y) : MathF.Abs(toDoor.X);
        if (toDoor.Length() > MaxDistance) { Swim(toDoor); }
        else if (distance < MinDistance) { Swim(Away(-toDoor)); }

        character.CursorPosition = target - (character.Submarine?.Position ?? Vector2.Zero);
        character.SetInput(InputType.Aim, hit: false, held: true);
        ai.FaceTarget(Door.Item);
        if (character.AnimController.InWater && character.AnimController.GetLimb(LimbType.Torso) is { } torso)
        {
            // Turn towards the door, like bots do when they're welding.
            Vector2 toCursor = (ConvertUnits.ToSimUnits(character.CursorPosition) - torso.SimPosition) * character.AnimController.Dir;
            character.AnimController.Collider.SmoothRotate(MathUtils.VectorToAngle(toCursor), 5);
        }

        if (toDoor.Length() > MaxDistance * 1.3f || cutter.body == null) { return; }
        Vector2 aim = VectorExtensions.Forward(cutter.body.TransformedRotation);
        if (MathF.Abs(MathUtils.GetShortestAngle(MathUtils.VectorToAngle(aim), MathUtils.VectorToAngle(toDoor))) > MaxAimError) { return; }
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

    // Straight away from the door.
    private Vector2 Away(Vector2 roughly) => Door.IsHorizontal ? new Vector2(0, roughly.Y >= 0 ? 1 : -1) : new Vector2(roughly.X >= 0 ? 1 : -1, 0);

    private void Swim(Vector2 direction) => ai.SteeringManager.SteeringManual(1, Vector2.Normalize(direction));

    private static float Clamp(float value, float min, float max) => min > max ? (min + max) / 2 : MathHelper.Clamp(value, min, max);
}
