using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Extensions;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace WorkingSalvagersAndMiners;

/// <summary>
/// Extra items in the wreck, on top of what the game puts there. The divers only ever take these, so there's no less for the player to find.
/// But the player can take them too, if they get there first.
/// </summary>
public sealed class Loot
{
    private const int MinAmount = 6, MaxAmount = 9;
    private const float InCabinetChance = 0.5f;

    // What, and how likely it is compared to the others.
    private static readonly (string identifier, int weight)[] Table =
    {
        ("scrap", 12), ("steel", 10), ("copper", 10), ("lead", 6), ("zinc", 6), ("aluminium", 6), ("plastic", 8), ("rubber", 6), ("organicfiber", 4),
        ("oxygentank", 5), ("weldingfueltank", 5), ("flashlight", 3), ("handheldsonar", 2), ("fpgacircuit", 5),
        ("titaniumaluminiumalloy", 4), ("ballisticfiber", 3), ("oxygenitetank", 1), ("physicorium", 1), ("incendium", 1)
    };

    private readonly Submarine wreck;
    private readonly HashSet<Item> items = new();
    private readonly Dictionary<Item, Character> claims = new();

    public Loot(Submarine wreck) => this.wreck = wreck;

    /// <summary>For salvagers who have already been to the wreck: puts what they found in the cabinets on their sub.</summary>
    public static void Stock(Submarine sub)
    {
        var prefabs = new List<ItemPrefab>();
        for (int i = Rand.Range(MinAmount, MaxAmount + 1); i > 0; i--)
        {
            if (ItemPrefab.Prefabs.TryGet(Pick().ToIdentifier(), out ItemPrefab prefab)) { prefabs.Add(prefab); }
        }
        Plugin.Log($"The salvagers have {StoreIn(sub, prefabs)} items from the wreck on board.");
    }

    /// <summary>Spawns items in random cabinets. Returns how many of them there was room for.</summary>
    public static int StoreIn(Submarine sub, IEnumerable<ItemPrefab> prefabs)
    {
        var cabinets = FindCabinets(sub);
        int stored = 0;
        foreach (ItemPrefab prefab in prefabs)
        {
            Item cabinet = cabinets.Where(c => HasRoomFor(c.GetComponent<ItemContainer>(), prefab)).GetRandomUnsynced();
            if (cabinet == null) { continue; }
            Entity.Spawner.AddItemToSpawnQueue(prefab, cabinet.GetComponent<ItemContainer>().Inventory, spawnIfInventoryFull: false);
            stored++;
        }
        return stored;
    }

    private static List<Item> FindCabinets(Submarine sub) => Item.ItemList.Where(i => i.Submarine == sub && !i.Removed && !i.IsHidden && IsCabinet(i)).ToList();

    public void Place()
    {
        // They only search rooms.
        var cabinets = FindCabinets(wreck).Where(c => c.CurrentHull != null).ToList();
        var floors = WayPoint.WayPointList.Where(w => w.Submarine == wreck && w.CurrentHull != null && w.ConnectedGap == null && w.Ladders == null).ToList();
        int amount = Rand.Range(MinAmount, MaxAmount + 1), inCabinets = 0, placed = 0;
        for (int i = 0; i < amount; i++)
        {
            if (!ItemPrefab.Prefabs.TryGet(Pick().ToIdentifier(), out ItemPrefab prefab)) { continue; }
            Item cabinet = cabinets.Where(c => HasRoomFor(c.GetComponent<ItemContainer>(), prefab)).GetRandomUnsynced();
            if (cabinet != null && Rand.Value() < InCabinetChance)
            {
                Entity.Spawner.AddItemToSpawnQueue(prefab, cabinet.GetComponent<ItemContainer>().Inventory, onSpawned: item => items.Add(item));
                inCabinets++;
                placed++;
            }
            else if (floors.GetRandomUnsynced() is { } floor)
            {
                Entity.Spawner.AddItemToSpawnQueue(prefab, floor.Position, wreck, onSpawned: item => items.Add(item));
                placed++;
            }
        }
        Plugin.Log($"There's extra salvage in the wreck: {placed} items, {inCabinets} of them in cabinets.");
    }

    public static bool IsCabinet(Item item) =>
        item.Prefab.Identifier.Value.Contains("cabinet") && item.GetComponent<ItemContainer>() is { Inventory: { Locked: false } };

    private static bool HasRoomFor(ItemContainer container, ItemPrefab prefab) =>
        container.CanBeContained(prefab) && Enumerable.Range(0, container.Inventory.Capacity).Any(slot => container.Inventory.CanBePutInSlot(prefab, slot, condition: null));

    private static string Pick()
    {
        int number = Rand.Range(0, Table.Sum(t => t.weight));
        foreach (var (identifier, weight) in Table)
        {
            number -= weight;
            if (number < 0) { return identifier; }
        }
        return Table[0].identifier;
    }

    // The item itself, or the cabinet that it's in.
    public static Item PlaceOf(Item item) => item.RootContainer ?? item;

    /// <summary>Not if somebody has it already.</summary>
    public bool IsAvailable(Item item) => !item.Removed && item.GetRootInventoryOwner() is not Character && PlaceOf(item).Submarine == wreck;

    /// <summary>Something in this room that no other diver is getting. Reserves it.</summary>
    public Item Claim(Hull room, Character diver, ICollection<Item> except)
    {
        Item found = items.Where(i => IsAvailable(i) && PlaceOf(i).CurrentHull == room && !except.Contains(i) && IsFree(i))
            .OrderBy(i => Vector2.DistanceSquared(PlaceOf(i).WorldPosition, diver.WorldPosition)).FirstOrDefault();
        if (found != null) { claims[found] = diver; }
        return found;

        bool IsFree(Item item) => !claims.TryGetValue(item, out Character other) || other == diver || other.Removed || other.IsDead;
    }

    public void Unclaim(Item item) => claims.Remove(item);
}
