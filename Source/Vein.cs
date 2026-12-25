using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Barotrauma;
using Barotrauma.Extensions;
using Barotrauma.Items.Components;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace WorkingSalvagersAndMiners;

/// <summary>
/// A few extra pieces of ore on a cave wall, on top of what the game puts there. The miners only ever take these.
/// But the player can take them too, if they get there first.
/// </summary>
public sealed class Vein
{
    private const int MinAmount = 3, MaxAmount = 4;
    private const float DistFromOtherOre = 300;
    private static readonly Identifier OreTag = "ore".ToIdentifier(), AlienOreTag = "alienore".ToIdentifier();

    private List<Item> items = new();
    private readonly ItemPrefab ore;
    private readonly int amount;
    private readonly Level.ClusterLocation wall;
    private readonly HashSet<Item> skipped = new();
    private readonly Dictionary<Item, Character> claims = new();

    /// <summary>Straight away from the wall.</summary>
    public Vector2 Normal { get; }
    /// <summary>Where to swim to, in front of the wall.</summary>
    public Vector2 Front { get; }

    private Vein(ItemPrefab ore, int amount, Level.ClusterLocation wall, Vector2 normal, Vector2 front) => (this.ore, this.amount, this.wall, Normal, Front) = (ore, amount, wall, normal, front);

    /// <summary>For miners who have already been to the cave: puts what they found in the cabinets on their sub.</summary>
    public static void Stock(Submarine sub)
    {
        ItemPrefab ore = PickOre();
        if (ore == null) { return; }
        int stored = Loot.StoreIn(sub, Enumerable.Repeat(ore, Rand.Range(MinAmount, MaxAmount + 1)));
        Plugin.Log($"The miners have {stored} pieces of ore on board: {ore.Name}.");
    }

    // By name, because the type of this property is from a newer version of .NET than the one that this plugin is built for.
    private static IEnumerable<Identifier> TagsOf(ItemPrefab prefab) => (IEnumerable<Identifier>)TagsProperty.GetValue(prefab);
    private static readonly PropertyInfo TagsProperty = AccessTools.Property(typeof(ItemPrefab), "Tags");

    // Something that occurs in caves around here.
    private static ItemPrefab PickOre()
    {
        var options = ItemPrefab.Prefabs.Where(p => TagsOf(p).Contains(OreTag) && !TagsOf(p).Contains(AlienOreTag))
            .Select(p => (prefab: p, commonness: p.GetCommonnessInfo(Level.Loaded)?.CaveCommonness ?? 0)).Where(o => o.commonness > 0)
            .OrderBy(o => o.prefab.Identifier.Value).ToList();
        float number = Rand.Range(0f, options.Sum(o => o.commonness));
        foreach (var (prefab, commonness) in options)
        {
            number -= commonness;
            if (number <= 0) { return prefab; }
        }
        return options.LastOrDefault().prefab;
    }

    /// <summary>Picks a wall that can be reached. Returns null if there's no good place for it. The ore isn't there until <see cref="Spawn"/>.</summary>
    /// <param name="preferIce">Whether to pick a place behind some ice, if there is one.</param>
    public static Vein Find(Level.Cave cave, CaveMap map, CaveMap.Reach reach, float maxLength, bool preferIce, out List<PathPoint> path)
    {
        path = null;
        ItemPrefab ore = PickOre();
        if (ore == null) { return null; }
        int amount = Rand.Range(MinAmount, MaxAmount + 1);
        float minWidth = amount * ore.Size.X * 0.6f;
        var otherOre = Item.ItemList.Where(i => cave.Area.Contains(i.WorldPosition) && i.HasTag(OreTag)).Select(i => i.WorldPosition).ToList();

        var walls = ((List<Level.ClusterLocation>)GetWalls.Invoke(Level.Loaded, null))
            .Where(w => w.Edge.NextToCave && cave.Area.Contains(w.EdgeCenter) && w.Edge.Length >= minWidth)
            .Where(w => otherOre.None(o => Vector2.Distance(o, w.EdgeCenter) < DistFromOtherOre)).ToList();
        walls.Shuffle(Rand.RandSync.Unsynced);
        // The safest one, and behind ice if that's wanted. The wall is random otherwise.
        (Level.ClusterLocation wall, Vector2 normal, Vector2 front, List<PathPoint> path)? best = null;
        float bestScore = float.MaxValue;
        foreach (var wall in walls)
        {
            Vector2 normal = wall.Edge.GetNormal(wall.Cell);
            if (map.FindOpenPlace(wall.EdgeCenter + normal * DistFromWall, 100) is not { } front || !reach.Contains(front)) { continue; }
            // Make sure that it's on the right side of the wall, and that nothing's in the way.
            if (Vector2.Dot(front - wall.EdgeCenter, normal) < 30 || !Parking.HasClearPath(front, wall.EdgeCenter + normal * 40)) { continue; }
            var way = reach.PathTo(front);
            if (CaveMap.LengthOf(way) > maxLength) { continue; }
            float score = way.Count(p => p.IsDangerous) + (map.IsSafe(front) && !map.IsDangerous(wall.EdgeCenter) ? 0 : 100) + way.Select(p => p.Obstacle).OfType<Shards>().Distinct().Count() * 10 + (preferIce && !way.Any(p => p.Obstacle is IceChunk) ? 1000 : 0);
            if (score >= bestScore) { continue; }
            (best, bestScore) = ((wall, normal, front, way), score);
            if (score == 0) { break; }
        }
        if (best is not { } spot) { return null; }

        path = spot.path;
        return new Vein(ore, amount, spot.wall, spot.normal, spot.front);
    }

    /// <summary>Where the pieces are that are still stuck to the wall.</summary>
    public IEnumerable<Vector2> AttachedPositions => items.Where(IsAttached).Select(i => i.WorldPosition);

    /// <summary>Puts the ore on the wall.</summary>
    public void Spawn()
    {
        var arguments = new object[] { ore, amount, wall, null, null, 0.4f };
        PlaceOre.Invoke(Level.Loaded, arguments);
        items = (List<Item>)arguments[3];
        foreach (Item item in items) { Multiplayer.Announce(item); }
    }

    private const float DistFromWall = 160;

    // The same ones that the game uses for mining missions.
    private static readonly MethodInfo GetWalls = AccessTools.DeclaredMethod(typeof(Level), "GetAllValidClusterLocations");
    private static readonly MethodInfo PlaceOre = AccessTools.DeclaredMethod(typeof(Level), "PlaceResources");

    public string Description => $"{amount} x {ore.Name}";

    public bool IsAttached(Item ore) => !ore.Removed && ore.GetComponent<Holdable>() is { Attached: true };

    /// <summary>Not if somebody has it already.</summary>
    public bool IsAvailable(Item ore) => !ore.Removed && !skipped.Contains(ore) && ore.ParentInventory == null;

    public void Skip(Item ore) => skipped.Add(ore);

    /// <summary>The next piece to cut loose, or null if there aren't any left.</summary>
    public Item NextAttached => items.FirstOrDefault(i => IsAvailable(i) && IsAttached(i));

    public IEnumerable<Item> Loose => items.Where(i => IsAvailable(i) && !IsAttached(i));

    /// <summary>Whether anybody has taken all of it, or it's impossible to get.</summary>
    public bool IsGone => items.None(IsAvailable);

    /// <summary>The nearest loose piece that nobody else is getting. Reserves it.</summary>
    public Item Claim(Character miner, ICollection<Item> except)
    {
        Item found = Loose.Where(i => !except.Contains(i) && IsFree(i)).OrderBy(i => Vector2.DistanceSquared(i.WorldPosition, miner.WorldPosition)).FirstOrDefault();
        if (found != null) { claims[found] = miner; }
        return found;

        bool IsFree(Item item) => !claims.TryGetValue(item, out Character other) || other == miner || other.Removed || other.IsDead || other.IsIncapacitated;
    }

    public void Unclaim(Item ore) => claims.Remove(ore);
}
