using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

/// <summary>
/// A game in progress on disk: the base scenario, plus every <see cref="ChangeEvent"/> that has been
/// applied, in order.
///
/// Loading replays that log through the normal Apply() pipeline with animations off, on the host and then
/// on every client (the host sends them the log), so the board, decks, victory points, card history and
/// the history panel all reconstruct through the live code rather than through a parallel deserializer. Each event's DTO
/// carries its own outcome (the shuffled order, the cards discarded, the modifiers applied), so replay
/// is re-APPLYING decisions rather than re-MAKING them: it does not depend on the game being
/// deterministic, and a save survives most changes to card logic.
///
/// Two things are deliberately not in here:
///
/// • Player-to-faction ownership is not authoritative. <see cref="Seats"/> records who held what only so
///   the lobby can pre-fill it; players re-claim factions before the board is restored, and may pick
///   differently. Nothing about the replay depends on it — the host replays alone.
/// • The suspended call stack. When the save was taken the host was parked deep inside an await chain,
///   and nothing can serialize that. This is why saving is restricted to the two checkpoints in
///   <c>GameFlow.CanSave</c>, and why <see cref="PendingInput"/> is an assertion rather than an input.
/// </summary>
public class SaveGame
{
    public const int CurrentVersion = 1;

    /// <summary>Schema version. A save from a different version is refused rather than half-read.</summary>
    public int Version { get; set; } = CurrentVersion;

    public string SavedAtIso { get; set; }

    /// <summary>Shown in the load list, e.g. "Standard Game — Round 4, Japan".</summary>
    public string DisplayName { get; set; }

    /// <summary>
    /// A record of a finished game, written automatically at game end. There is nothing left to resume,
    /// so the load list hides it; the file stays readable as a full event log of the game.
    /// </summary>
    public bool Completed { get; set; }

    // ── Setup: self-contained ───────────────────────────────────────────────

    /// <summary>
    /// The scenario itself, base64 of the UTF-8 text the running session was built from — not a path.
    /// A save therefore does not care whether the original file still exists, is still at the same
    /// path, or still has the same contents.
    /// </summary>
    public string ScenarioJsonBase64 { get; set; }

    /// <summary>Display only. Nothing resolves this against the locally available scenarios.</summary>
    public string ScenarioTitle { get; set; }

    /// <summary>Informational, for bug reports. Nothing resolves it, and it may be null.</summary>
    public string ScenarioPath { get; set; }

    /// <summary>The RESOLVED value in force, after any lobby override — not the scenario's own.</summary>
    public bool OpeningDiscard { get; set; }

    /// <summary>
    /// The expansions the game was played with. A restore pins them: the log only replays onto the
    /// units, decks and step table they produce. Saves from before expansions existed read as empty,
    /// which is exactly the game they recorded.
    /// </summary>
    public List<string> Expansions { get; set; } = new();

    /// <summary>
    /// The ruleset's text in base64, like <see cref="ScenarioJsonBase64"/>; a restore pins it. Empty for the
    /// standard game, which is what a save from before rulesets reads as.
    /// </summary>
    public string RulesetJsonBase64 { get; set; } = string.Empty;

    /// <summary>Display only, for the load list and the lobby: the ruleset's title, or null for the standard game.</summary>
    public string RulesetTitle { get; set; }

    /// <summary>The ruleset text <see cref="RulesetJsonBase64"/> holds; empty for the standard game.</summary>
    [JsonIgnore]
    public string RulesetJson => string.IsNullOrEmpty(RulesetJsonBase64)
        ? string.Empty
        : System.Text.Encoding.UTF8.GetString(System.Convert.FromBase64String(RulesetJsonBase64));

    public int Seed { get; set; }

    /// <summary>Kept across restores so the game's rating is only ever settled once. Null in older saves.</summary>
    public string GameId { get; set; }

    /// <summary>Whether the game began ranked. A restore can keep that, never gain it.</summary>
    public bool Ranked { get; set; }

    /// <summary>
    /// What kind of game this was, which decides where loading it goes: a skirmish straight back into
    /// the game with its bots, an online or ranked game through the lobby so players can re-claim seats.
    /// Null in saves written before this existed; read it through <see cref="ResolvedGameType"/>.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter<SaveGameType>))]
    public SaveGameType? GameType { get; set; }

    /// <summary>One difficulty for every AI seat, in saves from before it was set per faction; never written now.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter<AiDifficulty>))]
    public AiDifficulty? AiDifficulty { get; set; }

    /// <summary>The factions whose AI plays at Normal, so a reloaded skirmish keeps it. Null in older saves.</summary>
    public List<Faction> NormalAiFactions { get; set; }

    /// <summary>Whether it was a <see cref="global::HotSeat"/>, so loading it does not show everyone's cards. False in older saves.</summary>
    public bool HotSeat { get; set; }

    /// <summary><see cref="NormalAiFactions"/>, or for an older save all of them or none, by its <see cref="AiDifficulty"/> (Hard without one).</summary>
    [JsonIgnore]
    public HashSet<Faction> ResolvedNormalAiFactions =>
        NormalAiFactions?.ToHashSet()
        ?? (AiDifficulty == global::AiDifficulty.Normal ? StaticGameData.PlayableFactions.ToHashSet() : new HashSet<Faction>());

    /// <summary>
    /// <see cref="GameType"/>, or for a save that predates it, the best guess: every such save went
    /// through the lobby, so it is Online unless it was ranked.
    /// </summary>
    [JsonIgnore]
    public SaveGameType ResolvedGameType => GameType ?? (Ranked ? SaveGameType.Ranked : SaveGameType.Online);

    /// <summary>
    /// GameRandom.DrawCount at save time. Re-seeding and then fast-forwarding this many draws puts the
    /// restored game's randomness where the saved one left it, rather than handing the continuation the
    /// numbers the opening shuffle already used.
    /// </summary>
    public int RngDraws { get; set; }

    // ── The payload ─────────────────────────────────────────────────────────

    /// <summary>
    /// The ordered ChangeEvent log — the whole reconstruction source, replayed in sequence. It already
    /// contains every setup event (deck order, deploys, initial cards, starting VP, round and step
    /// changes), which is why no scenario setup runs on load.
    ///
    /// PresentationEvents are not here: they mutate nothing and a replay suppresses animations anyway.
    /// Neither are RecalculateTagsMessages, which are derived state the host recomputes per event.
    ///
    /// Typed as GameMessageDto even though every element is a ChangeEventDto, and that is load-bearing:
    /// the [JsonPolymorphic] configuration lives on GameMessageDto, and System.Text.Json resolves
    /// polymorphism from the type it is handed. Declaring this List&lt;ChangeEventDto&gt; would write every
    /// event with no "$type" discriminator and make the save unreadable. Same footgun as
    /// GameMessage.BroadCast, which passes typeof(GameMessageDto) by hand for exactly this reason.
    /// </summary>
    public List<GameMessageDto> Events { get; set; } = new();

    // ── Live engine state that no ChangeEvent reconstructs ──────────────────

    public GameFlowSnapshot Flow { get; set; }

    // ── Resume and verification ─────────────────────────────────────────────

    public ResumeMode Resume { get; set; }

    /// <summary>
    /// The prompt that was open when the save was taken, or null if the game was between actions.
    ///
    /// NOT injected on load — it cannot be, because the await that was waiting for it is gone. It is
    /// stored so the resumed step, which re-issues its own opening prompt, can be checked against the
    /// one that was actually open. A mismatch means the resume landed somewhere other than where the
    /// save was taken, and that is worth a line in the log.
    /// </summary>
    public PendingPrompt PendingInput { get; set; }

    /// <summary>MultiplayerGameState.ComputeHash() at save time, compared after replay.</summary>
    public string StateHash { get; set; }

    /// <summary>Who held which factions: a lobby pre-fill, enforced only when restoring a ranked game.</summary>
    public List<SavedSeat> Seats { get; set; } = new();

    /// <summary>
    /// The AI factions' personas and agendas at save time (<see cref="BotPersonas"/>), so a reloaded game's bots follow
    /// the agendas they were on. Named for the traits older saves also stored here, which are now ignored.
    /// </summary>
    public SavedBotPersonas AiTraits { get; set; }
}

/// <summary>The bots' personas as a save file keeps them (<see cref="BotPersonas.Snapshot"/>, <see cref="BotPersonas.Restore"/>).</summary>
public sealed class SavedBotPersonas
{
    /// <summary>Each faction's persona, agenda and own turns on it as "PersonaId/AgendaId/Turns"; null in a save from before personas.</summary>
    public Dictionary<Faction, string> Personas { get; set; }
}

/// <summary>The kind of game a save came from. Stored by name, so reordering this is safe.</summary>
public enum SaveGameType
{
    /// <summary>Offline, one human against bots. Loads straight into the game, no lobby.</summary>
    Skirmish,

    /// <summary>An unranked networked game. Loads through the multiplayer lobby.</summary>
    Online,

    /// <summary>A ranked networked game. Loads through the lobby, and stays ranked only if it still qualifies.</summary>
    Ranked
}

/// <summary>Turn-engine state that lives on <see cref="GameFlow"/> and is not derivable from the log.</summary>
public class GameFlowSnapshot
{
    public bool GameStarted { get; set; }
    public int GameTurn { get; set; }

    /// <summary>
    /// The step counter to restore. NOT simply the live value: it is stored one lower for
    /// <see cref="ResumeMode.ReRunCurrentStep"/>, and GameFlow.ApplyFlowSnapshot adds the one back
    /// before re-running that step in place. See GameFlow.SaveStepCounter.
    /// </summary>
    public int TurnStepCounter { get; set; }

    public TurnStep TurnStep { get; set; }
    public int MaxRound { get; set; }

    public Dictionary<Faction, int> CardsPlayedThisTurnStep { get; set; } = new();
    public Dictionary<Faction, List<VPTurnSummary>> VictoryPointSummaries { get; set; } = new();

    /// <summary>
    /// The scoped reaction skips. Host-only and self-expiring, and they decide whether a reaction
    /// window opens at all — so a restore that dropped them would start asking a player questions they
    /// had explicitly opted out of for the rest of the step or round.
    /// </summary>
    public Dictionary<Faction, ReactionSkipWindow> ReactionSkipTurnStep { get; set; } = new();
    public Dictionary<Faction, int> ReactionSkipRound { get; set; } = new();
}

/// <summary>Serializable form of GameFlow's <c>(int Turn, TurnStep Step)</c> skip window.</summary>
public class ReactionSkipWindow
{
    public int Turn { get; set; }
    public TurnStep Step { get; set; }
}

/// <summary>How the turn machine picks up after a restore.</summary>
public enum ResumeMode
{
    /// <summary>The saved step had finished. Advance to the next one.</summary>
    NextStep,

    /// <summary>
    /// The save was taken on a step's opening prompt, before anything happened in it. Re-run the step's
    /// body — not BeginStep — so it re-issues that prompt.
    /// </summary>
    ReRunCurrentStep
}

/// <summary>An open input request, reduced to what a save needs to recognise it again.</summary>
public class PendingPrompt
{
    /// <summary>The request class name without its "RequestHandler" suffix, e.g. "HandCardPlay".</summary>
    public string Kind { get; set; }

    /// <summary>The faction the request was addressed to — its representative, when it asked several.</summary>
    public Faction Faction { get; set; }

    /// <summary>
    /// Every faction the prompt answered for, when it answered for more than one: a reaction window
    /// merges one seat's share of the reacting team into a single request
    /// (<see cref="InputRequest.AnsweringFactions"/>). Recorded so a save taken inside such a window
    /// describes the whole of it, and so the resume check does not report a mismatch merely because the
    /// group's representative moved — which it can, since the group is rebuilt from live state.
    ///
    /// Null in a save written before this existed, which <see cref="All"/> reads as
    /// <see cref="Faction"/> alone.
    /// </summary>
    public List<Faction> Factions { get; set; }

    private List<Faction> All => Factions is { Count: > 0 } ? Factions : new List<Faction> { Faction };

    public static string KindOf(InputRequest request)
    {
        string name = request.GetType().Name;
        const string suffix = "RequestHandler";
        return name.EndsWith(suffix) ? name.Substring(0, name.Length - suffix.Length) : name;
    }

    /// <summary>
    /// Same prompt, same factions — as a SET, because the order a group is built in is an artefact of
    /// the team's faction order and not something the save should insist on.
    /// </summary>
    public bool Matches(InputRequest request)
    {
        if (Kind != KindOf(request)) return false;

        List<Faction> saved = All;
        IReadOnlyList<Faction> actual = request.Answering;
        if (saved.Count != actual.Count) return false;

        foreach (Faction faction in actual)
            if (!saved.Contains(faction)) return false;
        return true;
    }

    public override string ToString() => $"{Kind} for {string.Join(", ", All)}";
}

/// <summary>One player's seat in the saved game, for lobby pre-fill.</summary>
public class SavedSeat
{
    /// <summary>The name as the host listed it, so a returning player can be matched back to their seat.</summary>
    public string DisplayName { get; set; }

    public List<Faction> Factions { get; set; } = new();

    /// <summary>
    /// The seat player's <see cref="GameSettings.PlayerToken"/>: a ranked restore seats only that player.
    /// Null for a bot, and in older saves (which then match on name).
    /// </summary>
    public string PlayerToken { get; set; }

    /// <summary>
    /// Whether a bot held this seat. A skirmish restore rebuilds its AI seats from this; the lobby
    /// ignores it. False in older saves.
    /// </summary>
    public bool IsAi { get; set; }
}

/// <summary>Header for the load list, so browsing does not mean holding every event log in memory.</summary>
public class SaveGameMeta
{
    public string FilePath { get; set; }
    public string DisplayName { get; set; }
    public string SavedAtIso { get; set; }
    public string ScenarioTitle { get; set; }
    public int Version { get; set; }
    public int EventCount { get; set; }
    public bool Completed { get; set; }
    public SaveGameType GameType { get; set; }
}
