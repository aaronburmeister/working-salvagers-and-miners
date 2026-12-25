using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;

namespace WorkingSalvagersAndMiners;

/// <summary>
/// In multiplayer, the server runs the NPCs and the missions, and the clients only show what it tells them. The mod has a separate build for the server,
/// because that's a different program. The clients need the mod too, because the missions have to have the same settings.
/// </summary>
public static class Multiplayer
{
    /// <summary>Whether somebody else is running the game.</summary>
    public static bool IsClient => GameMain.NetworkMember is { IsClient: true };

    /// <summary>Whether there are any clients who need to see the same thing.</summary>
    public static bool IsServer => GameMain.NetworkMember is { IsServer: true };

    /// <summary>Tells the clients about an item that wasn't created by the spawner.</summary>
    public static void Announce(Item item)
    {
#if SERVER
        Entity.Spawner.CreateNetworkEvent(new EntitySpawner.SpawnEntity(item));
        // Otherwise it would fall off the wall.
        if (item.GetComponent<Holdable>() is { Attached: true } holdable) { item.CreateServerEvent(holdable); }
#endif
    }

    /// <summary>Lets the players hear something over the radio.</summary>
    public static void Broadcast(Character speaker, string message)
    {
#if SERVER
        GameMain.Server?.SendChatMessage(message, ChatMessageType.Radio, senderCharacter: speaker);
#else
        GameMain.GameSession?.CrewManager?.AddSinglePlayerChatMessage(speaker.Name, message, ChatMessageType.Radio, speaker);
#endif
    }
}
