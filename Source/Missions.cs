using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using Barotrauma;
using HarmonyLib;

namespace WorkingSalvagersAndMiners;

// Turns the salvage and mining missions into the real thing, and adds divers to the crew. The base game has its own versions of them, where
// the sub doesn't move. The Home & Harbor DLC replaces those with other ones, which are really food transports.
// Done here instead of in XML, so that the mod works with and without the DLC, and doesn't need copies of its missions.
[HarmonyPatch(typeof(SubmarineEncounterMission), MethodType.Constructor, typeof(MissionPrefab), typeof(Location[]), typeof(Submarine))]
public static class SendDiversAlong
{
    private const int DiverCount = 2;
    private const string DiverSet = "salvagedivernpcs", DiverIdentifier = "salvagediver_", GuardIdentifier = "salvageguard"; // in NPCs.xml

    private static readonly Dictionary<Identifier, EncounterType> Missions = new()
    {
        ["coalitionwreckencounter1".ToIdentifier()] = EncounterType.Wreck,
        ["separatistwreckencounter1".ToIdentifier()] = EncounterType.Wreck,
        ["coalitioncaveencounter1".ToIdentifier()] = EncounterType.Cave,
        ["separatistcaveencounter1".ToIdentifier()] = EncounterType.Cave,
        // Home & Harbor
        ["coalition_wreckencounter1".ToIdentifier()] = EncounterType.Wreck,
        ["separatists_wreckencounter1".ToIdentifier()] = EncounterType.Wreck,
        ["coalition_caveencounter1".ToIdentifier()] = EncounterType.Cave,
        ["separatists_caveencounter1".ToIdentifier()] = EncounterType.Cave,
    };

    private static readonly System.Reflection.MethodInfo SetRequireWreck = AccessTools.PropertySetter(typeof(MissionPrefab), nameof(MissionPrefab.RequireWreck));

    // Before the mission reads its settings.
    public static void Prefix(MissionPrefab prefab)
    {
        try { AddDivers(prefab); }
        catch (System.Exception e) { Plugin.LogError($"Couldn't add divers to the mission {prefab?.Identifier}", e); }
    }

    private static void AddDivers(MissionPrefab prefab)
    {
        if (!Missions.TryGetValue(prefab.Identifier, out EncounterType type)) { return; }
        XElement config = prefab.ConfigElement;
        // With the DLC, there's nothing left of the base game's versions.
        if (prefab.ConfigElement.GetChildElement("Characters") is not { } crew) { return; }

        SetAttribute(config, "EncounterType", type.ToString());
        if (type == EncounterType.Wreck) { SetRequireWreck.Invoke(prefab, new object[] { true }); }
        // The settings are shared by all missions of this kind, so they may have been added before.
        if (crew.Elements().Any(c => c.GetAttributeString("from", "") == DiverSet)) { return; }
        string faction = prefab.ConfigElement.GetAttributeString("faction", "") == "coalition" ? "coalition" : "separatist";
        crew.Element.Add(new XElement("Character",
            new XAttribute("identifier", DiverIdentifier + faction), new XAttribute("from", DiverSet),
            new XAttribute("minamount", DiverCount), new XAttribute("maxamount", DiverCount)));
    }

    /// <summary>How many guards come along, and how well they're armed, depending on how difficult the biome is. There are none in the first one.</summary>
    public static (int count, int tier) GuardsFor(float biomeDifficulty) => biomeDifficulty switch
    {
        >= 65 => (2, 2), // Hydrothermal Wastes
        >= 35 => (1, 2), // Aphotic Plateau and The Great Sea
        >= 10 => (1, 1), // Europan Ridge
        _ => (0, 1)
    };

    /// <summary>Changes the settings of the mission, because that's where the game gets the crew from. They're shared with other levels, so this has to be done every time.</summary>
    public static void AddGuards(Mission mission, LevelData level)
    {
        if (!Missions.ContainsKey(mission.Prefab.Identifier) || mission.Prefab.ConfigElement.GetChildElement("Characters") is not { } crew) { return; }
        foreach (XElement old in crew.Element.Elements().Where(e => e.GetAttributeString("identifier", "").StartsWith(GuardIdentifier)).ToList()) { old.Remove(); }
        XElement diver = crew.Element.Elements().FirstOrDefault(e => e.GetAttributeString("from", "") == DiverSet);
        var (count, tier) = GuardsFor(TestSettings.GuardDifficulty ?? level?.Biome?.MinDifficulty ?? 0);
        if (diver == null || count == 0) { return; }
        string faction = diver.GetAttributeString("identifier", "").Substring(DiverIdentifier.Length);
        diver.AddAfterSelf(new XElement("Character",
            new XAttribute("identifier", $"{GuardIdentifier}{tier}_{faction}"), new XAttribute("from", DiverSet),
            new XAttribute("minamount", count), new XAttribute("maxamount", count)));
    }

    // Names aren't case sensitive in the game's files, but they are here.
    private static void SetAttribute(XElement element, string name, string value)
    {
        XAttribute existing = element.Attributes().FirstOrDefault(a => a.Name.ToString().Equals(name, System.StringComparison.OrdinalIgnoreCase));
        element.SetAttributeValue(existing?.Name ?? name, value);
    }
}

// By now, the mission knows which level it's in.
[HarmonyPatch(typeof(SubmarineEncounterMission), "InitCrew")]
public static class SendGuardsAlong
{
    public static void Prefix(SubmarineEncounterMission __instance, LevelData ___levelData)
    {
        try { SendDiversAlong.AddGuards(__instance, ___levelData); }
        catch (System.Exception e) { Plugin.LogError("Couldn't add guards to the crew", e); }
    }
}
