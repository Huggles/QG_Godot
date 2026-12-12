using System.Collections.Generic;
using System.Linq;

/// <summary>
/// The board facts the battle rules and the search share, in one place so the card-level rule, the target-level
/// rule and the search's projections cannot come to different conclusions about the same board.
///
/// That matters more than it sounds: <see cref="AvoidDeadBattleCardRule"/> decides whether to play a
/// battle card, and <see cref="AvoidEmptyBattleRule"/> decides what to hit once it is played. If the
/// first says "there is nothing to attack, don't bother" and the second says "there is something to
/// attack" the bot spends the card and then wastes it, which is worse than either rule alone.
///
/// A battle on an empty space changes nothing on the board; its one effect is setting off battle triggers. So it
/// counts only where one of the battling faction's own Status/Response cards on the table has a trigger that
/// matches that battle (<see cref="CardLogic.TriggeredBy"/>). In the search, 90% of the battle targets tried were
/// empty spaces, none worth anything without a trigger (2026-12-07).
/// </summary>
public static class BotBattleFacts
{
    /// <summary>
    /// Whether the faction has an enemy unit it could actually fight with a battle card of this type, on the live board.
    /// The same accessors the battle cards themselves target with.
    /// </summary>
    public static bool HasRealTarget(CardType cardType, Faction faction) => HasRealTarget(BoardState.Live, cardType, faction);

    /// <summary>Whether <paramref name="faction"/> has an enemy unit to fight with a battle card of this type on <paramref name="board"/>.</summary>
    public static bool HasRealTarget(BoardState board, CardType cardType, Faction faction) => cardType switch
    {
        CardType.LAND_BATTLE => board.AttackableArmies(faction).Count > 0,
        CardType.SEA_BATTLE => board.AttackableNavies(faction).Count > 0,
        _ => true,   // not a battle card: this rule has no opinion
    };

    /// <summary>Whether a card of this type resolves into a battle at all.</summary>
    public static bool IsBattleCard(CardType cardType)
        => cardType is CardType.LAND_BATTLE or CardType.SEA_BATTLE;

    /// <summary>A battle card with no enemy piece to fight and no table card an empty-space battle would set off: it does nothing.</summary>
    public static bool IsDead(BoardState board, CardType cardType, Faction faction) =>
        IsBattleCard(cardType) && !HasRealTarget(board, cardType, faction) && !EmptyBattleTriggers(board, cardType, faction);

    private sealed record Triggers(List<CardState> Stamp, int Count, Dictionary<int, CountrySet> Spaces)
    {
        public bool For(List<CardState> cards) => ReferenceEquals(Stamp, cards) && Count == cards.Count;
    }
    private static volatile Triggers _triggers;

    /// <summary>
    /// Per Status/Response card, the spaces where its own faction's battle on an empty space matches one of its triggers.
    /// Built once a game, on the main thread before any bot rule runs: a battle event is a Godot object, which a search
    /// thread must not make or free.
    /// </summary>
    public static void Prepare()
    {
        List<CardState> cards = GameSession.Current?.GameState?.CardStates;
        if (cards == null || _triggers?.For(cards) == true) return;
        Dictionary<int, CountrySet> spaces = new();
        foreach (Faction faction in StaticGameData.PlayableFactions)
        {
            List<CardLogic> table = cards.Where(c => c.Faction == faction && c.CardLogic is { IsStatus: true } or { IsResponse: true })
                                         .Select(c => c.CardLogic).ToList();
            if (table.Count == 0) continue;
            foreach (CountryState country in CountryState.AllCountryStates)
            {
                BattleCountryChangeEvent battle = new(faction, country.Id);
                try
                {
                    foreach (CardLogic logic in table)
                        if (logic.TriggeredBy(battle)) spaces[logic.CardState.Id] = spaces.GetValueOrDefault(logic.CardState.Id).With(country.Id);
                }
                finally { battle.Free(); }
            }
        }
        _triggers = new Triggers(cards, cards.Count, spaces);
        if (CliArgs.Verbose)
            DebugUtilities.PrintAi("BATTLE TRIGGERS " + string.Join(", ", spaces.Select(kv => $"{CardState.ForId(kv.Key).CardName} ({kv.Value.Count} spaces)")));
    }

    /// <summary>The faction's table cards an empty-space battle could set off, as the spaces that would; Empty when none.</summary>
    private static CountrySet TriggerSpaces(BoardState board, Faction faction)
    {
        Triggers triggers = _triggers;
        if (triggers?.For(GameSession.Current.GameState.CardStates) != true)
            throw new System.InvalidOperationException("BotBattleFacts.Prepare() was not called for this game.");
        FactionRecord table = board.ForFaction(faction);
        CountrySet set = CountrySet.Empty;
        foreach (int id in table.Status) if (CanFireAgain(board, id)) set |= triggers.Spaces.GetValueOrDefault(id);
        foreach (int id in table.Response) if (CanFireAgain(board, id)) set |= triggers.Spaces.GetValueOrDefault(id);
        return set;
    }

    /// <summary>
    /// Whether a table card could still be set off this turn: a once-per-turn card already used this turn cannot. Without
    /// this, Frontal Assault's own second battle counted as setting off Frontal Assault, so the empty spaces it offered
    /// were never vetoed and the Soviets paid two cards to battle an empty space (2026-12-12).
    /// </summary>
    private static bool CanFireAgain(BoardState board, int cardId)
    {
        CardState card = CardState.ForId(cardId);
        if (card?.CardData == null || card.CardData.MultipleActivationsPerTurn) return true;
        return !board.Of(card).ActivatedInTurns.Contains(board.GameTurn);
    }

    /// <summary>Whether <paramref name="faction"/>'s battle on the empty space <paramref name="countryId"/> would set off one of its table cards.</summary>
    public static bool EmptyBattleTriggers(BoardState board, Faction faction, int countryId) => TriggerSpaces(board, faction).Has(countryId);

    /// <summary>Whether a battle card of this type could hit an empty space that sets off one of <paramref name="faction"/>'s table cards.</summary>
    public static bool EmptyBattleTriggers(BoardState board, CardType cardType, Faction faction)
    {
        CountrySet set = TriggerSpaces(board, faction);
        if (set.IsEmpty) return false;
        List<int> empty = cardType == CardType.SEA_BATTLE ? board.AttackableSeaIds(faction) : board.AttackableLandIds(faction);
        return empty.Any(set.Has);
    }
}
