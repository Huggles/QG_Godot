using System;
using System.Threading.Tasks;

/// <summary>
/// One device shared by several people: a prompt for another faction than the last one asks first to pass the
/// device on (<see cref="PassDeviceDialog"/>), and only the faction holding it sees its cards. Chosen on the
/// Skirmish screen and kept in the save. Local presentation only; nothing here changes the game.
/// </summary>
public static class HotSeat
{
    /// <summary>On, and the game has at least two factions to pass between.</summary>
    public static bool IsOn { get; private set; }

    /// <summary>The faction whose player has the device. NONE before the first prompt and while it is being passed.</summary>
    public static Faction Holder { get; private set; } = Faction.NONE;

    /// <summary><see cref="Holder"/> changed, so everything that shows cards has to look again.</summary>
    public static event Action HolderChanged;

    /// <summary>Whether <paramref name="faction"/>'s hidden cards may be on screen now, as far as the hot seat is concerned.</summary>
    public static bool MaySee(Faction faction) => !IsOn || faction == Holder;

    /// <summary>Called as a session starts, once the factions have been handed out.</summary>
    public static void Begin(bool wanted)
    {
        IsOn = wanted && PlayerFactionRegistry.GetLocalHumanFactions().Count > 1;
        Holder = Faction.NONE;
    }

    /// <summary>For a session being left.</summary>
    public static void Reset()
    {
        IsOn = false;
        Holder = Faction.NONE;
    }

    /// <summary>
    /// Hands the device to <paramref name="faction"/>'s player, hiding every card until they press Continue. At once
    /// when they already have it. False when the prompt was withdrawn meanwhile, and must not be shown.
    /// </summary>
    public static async Task<bool> PassTo(Faction faction)
    {
        if (MaySee(faction)) return true;

        SetHolder(Faction.NONE);
        if (!await PassDeviceDialog.PromptAsync(PlayerScene.Current.GetTree().CurrentScene, faction)) return false;
        SetHolder(faction);
        return true;
    }

    private static void SetHolder(Faction faction)
    {
        Holder = faction;
        HolderChanged?.Invoke();
    }
}
