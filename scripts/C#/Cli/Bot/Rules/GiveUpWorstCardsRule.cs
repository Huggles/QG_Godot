using System.Collections.Generic;
using System.Linq;

/// <summary>
/// When the faction must give up hand cards (Reallocate's discards, a discard cost, the opening discard,
/// Rosie the Riveter), give up the ones worth least to keep (<see cref="DelayedCardValue.KeepValue"/>, a card that deals
/// with an intruder at the capital or in the vital sea kept more readily, as in a card play); when
/// it reorders its deck (Superior Planning), put the best on top. An optional give-up (Rosie) only takes
/// cards worth less than an average card (<see cref="ProjectionValuer.CardWorth"/>), and declines when there are none.
/// </summary>
public sealed class GiveUpWorstCardsRule : IBotRule
{
    public string Name => "give_up_worst_cards";

    public string Description => "Discard or put back the hand cards worth least to keep; reorder the deck best first";

    public double DefaultWeight => 1.0;

    public bool EnabledByDefault => false;

    public IReadOnlySet<string> Kinds { get; } = new HashSet<string>
        { "ForceDiscardHandCards", "SelectCards", "ReorderCards" };

    public IReadOnlySet<CliOptionKind> OptionKinds { get; } = new HashSet<CliOptionKind> { CliOptionKind.Card };

    /// <summary>Only the faction's own cards: a multi-select over anything else is not a give-up.</summary>
    public bool AppliesTo(BotDecision decision)
    {
        if (GameFlow.Instance == null) return false;
        FactionRecord own = BoardState.Live.ForFaction(decision.Faction);
        HashSet<int> pile = decision.Spec.Kind == "ReorderCards" ? own.Deck.ToHashSet() : own.Hand.ToHashSet();
        return decision.Options.All(o => o.Kind == CliOptionKind.Card && pile.Contains(o.Id));
    }

    public void Apply(BotDecision decision, IBotVerdictSink sink)
    {
        bool reorder = decision.Spec.Kind == "ReorderCards";
        bool optional = decision.Spec.MinSelections == 0 && decision.Spec.Kind == "SelectCards";
        double draw = optional ? ProjectionValuer.CardWorth(decision.Faction) : 0;
        double[] keeps = Keeps(decision.Options.Select(o => o.Id).ToList(), decision.Faction);
        for (int i = 0; i < decision.Options.Count; i++)
        {
            double keep = keeps[i];
            // A persona's start card (BotPersonas.StartCards) is kept through the opening discard.
            if (!reorder && BotPersonas.IsStartCard(decision.Faction, decision.Options[i].Id)) sink.Veto(i, "a persona start card");
            else if (optional && keep >= draw) sink.Veto(i, $"worth {keep:0.##}, an average draw {draw:0.##}");
            else sink.Score(i, reorder ? keep : -keep);
        }
    }

    /// <summary>What keeping each of <paramref name="cardIds"/> is worth to the faction, floors and intruder pressure included.</summary>
    internal static double[] Keeps(IReadOnlyList<int> cardIds, Faction faction)
    {
        // A Build or Battle card always finds a use, however idle it is now and next turn: never worth less than an average card in hand.
        double average = ProjectionValuer.CardWorth(faction);
        double[] keeps = cardIds.Select(id =>
        {
            // A basic card a touch above the floor: kept over a card merely average, as in a tie at the opening.
            double keep = DelayedCardValue.KeepValue(id, faction);
            if (IsBasic(id)) return System.Math.Max(keep, average * 1.05);
            return IsEngine(id, faction) ? System.Math.Max(keep, average) : keep;
        }).ToArray();
        // The intruder pressure (BotThreats) on the cards' 1-10 scale: a card that deals with it is kept more readily.
        double point = keeps.Length == 0 ? 0 : System.Math.Max(keeps.Max() - keeps.Min(), 1) / 9;
        return keeps.Select((keep, i) => keep + BotThreats.Bonus(cardIds[i], faction) * point).ToArray();
    }

    /// <summary>
    /// A Status or Response card that fires on one of those basic plays (Frontal Assault and Blitzkrieg on a land battle,
    /// Aircraft Carriers on a sea battle, Wartime Production on an Army built) while the faction still holds at least two
    /// such cards in hand and deck: it pays all game once contact comes, however idle it is the next turn or two.
    /// </summary>
    internal static bool IsEngine(int cardId, Faction faction)
    {
        if (CardState.ForId(cardId)?.CardData is not { } data || data.CardType is not (CardType.STATUS or CardType.RESPONSE)) return false;
        string text = data.Text?.ToLowerInvariant() ?? "";
        CardType? trigger = text.Contains("battle a land space") ? CardType.LAND_BATTLE
            : text.Contains("battle a sea space") ? CardType.SEA_BATTLE
            : text.Contains("build an army") || text.Contains("play a build army") ? CardType.BUILD_ARMY
            : text.Contains("build a navy") ? CardType.BUILD_NAVY
            : null;
        if (trigger == null) return false;
        FactionRecord piles = BoardState.Live.ForFaction(faction);
        return CardState.ForIds(piles.Hand.Concat(piles.Deck).ToList()).Count(c => c.CardData.CardType == trigger) >= 2;
    }

    /// <summary>A Build Army, Build Navy, Land Battle or Sea Battle: the cards every faction plays all game.</summary>
    private static bool IsBasic(int cardId) => CardState.ForId(cardId)?.CardData.CardType is
        CardType.BUILD_ARMY or CardType.BUILD_NAVY or CardType.LAND_BATTLE or CardType.SEA_BATTLE;
}
