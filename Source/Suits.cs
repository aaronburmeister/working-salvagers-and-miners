using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace WorkingSalvagersAndMiners;

/// <summary>
/// Makes sure that the divers have suits that can take the pressure. The game puts some in the lockers, but which ones only depends on
/// the difficulty of the level, and bots refuse to go out in a suit that's not made for that depth.
/// </summary>
public static class Suits
{
    private const float ExtraDepth = 600; // meters. Bots want at least 500.

    private static readonly Identifier LockerTag = "divingsuitcontainer".ToIdentifier();
    private static readonly Identifier Tank = "oxygentank".ToIdentifier();
    private static readonly string[] Kinds = { "divingsuit", "combatdivingsuit", "abyssdivingsuit" }; // cheapest first

    /// <summary>Adds suits to the lockers if there aren't enough good ones. Returns false if it's too deep for any kind of suit.</summary>
    /// <param name="lowestPoint">The world Y coordinate of the deepest place they have to go to.</param>
    public static bool Provide(Submarine sub, int people, float lowestPoint)
    {
        float needed = Level.Loaded.GetRealWorldDepth(lowestPoint) + ExtraDepth;
        ItemPrefab prefab = Kinds.Select(k => ItemPrefab.Prefabs.TryGet(k.ToIdentifier(), out ItemPrefab p) ? p : null)
            .FirstOrDefault(p => p != null && ProtectionOf(p) >= needed);
        if (prefab == null) { return false; }

        var suits = Item.ItemList.Where(i => i.Submarine == sub && !i.Removed && i.HasTag(Tags.HeavyDivingGear) && i.GetRootInventoryOwner() is not Character).ToList();
        int missing = people - suits.Count(s => ProtectionOf(s) >= needed && s.Condition > 0);
        if (missing <= 0) { return true; }

        var lockers = Item.ItemList.Where(i => i.Submarine == sub && !i.Removed && i.HasTag(LockerTag) && i.GetComponent<ItemContainer>() is { } c && c.CanBeContained(prefab)).ToList();
        var useless = suits.Where(s => ProtectionOf(s) < needed && lockers.Contains(s.Container)).ToList();
        var free = new Queue<Item>(lockers.Where(l => !l.OwnInventory.AllItems.Any(i => i.HasTag(Tags.HeavyDivingGear))));
        for (int i = 0; i < missing; i++)
        {
            Item locker = null;
            if (free.Count > 0) { locker = free.Dequeue(); }
            else if (useless.Count > 0)
            {
                locker = useless[0].Container;
                Entity.Spawner.AddItemToRemoveQueue(useless[0]);
                useless.RemoveAt(0);
            }
            if (locker != null) { Entity.Spawner.AddItemToSpawnQueue(prefab, locker.OwnInventory, onSpawned: Fill); }
            else if (FindFloor(sub) is { } floor) { Entity.Spawner.AddItemToSpawnQueue(prefab, floor.Position, sub, onSpawned: Fill); }
        }
        Plugin.Log($"The divers needed {missing} more suits for this depth: {prefab.Name}.");
        return true;
    }

    private static void Fill(Item suit)
    {
        // Like everything else on their sub, it's not free for the taking.
        suit.AllowStealing = false;
        suit.SpawnedInNonPlayerOutpostOrSubmarine = true;
        if (suit.OwnInventory != null && ItemPrefab.Prefabs.TryGet(Tank, out ItemPrefab tank)) { Entity.Spawner.AddItemToSpawnQueue(tank, suit.OwnInventory); }
    }

    private static WayPoint FindFloor(Submarine sub) =>
        WayPoint.WayPointList.FirstOrDefault(w => w.Submarine == sub && w.CurrentHull != null && w.ConnectedGap == null && w.Ladders == null);

    private static float ProtectionOf(Item suit) => suit.GetComponent<Wearable>()?.PressureProtection ?? 0;

    // It's in an effect that the suit has on whoever's wearing it.
    private static float ProtectionOf(ItemPrefab prefab) =>
        prefab.ConfigElement.GetChildElement("Wearable") is { } wearable ? wearable.Elements().Select(e => e.GetAttributeFloat("pressureprotection", 0)).DefaultIfEmpty(0).Max() : 0;
}
