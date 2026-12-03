using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// Veto a play or activation that uses up extra cards (Reallocate, discard costs) when what is left in hand
/// and deck would no longer cover one play per remaining round, plus the cards enemies are expected to strip.
/// </summary>
public sealed class KeepCardsToEndRule : IBotRule
{
    /// <summary>The most a single play uses up (Reallocate: four discards and the card it takes), plus slack.</summary>
    private const int MaxConsumption = 6;

    /// <summary>Cards kept back on top of the expected losses.</summary>
    private const int Reserve = 1;

    public string Name => "keep_cards_to_end";

    public string Description =>
        "Never spend extra cards (Reallocate, discard costs) if hand and deck would then run out before the last round";

    public double DefaultWeight => 1.0;

    public bool EnabledByDefault => false;

    public IReadOnlySet<string> Kinds { get; } = new HashSet<string> { "HandCardPlay", "ActivateCard" };

    public IReadOnlySet<CliOptionKind> OptionKinds { get; } = new HashSet<CliOptionKind> { CliOptionKind.Card };

    public bool AppliesTo(BotDecision decision) => GameFlow.Instance != null;

    /// <summary>Scratch key of the over-budget plays left to the card search, option index to reason.</summary>
    internal const string OverBudgetKey = "keep_cards_to_end.over";

    /// <summary>
    /// An over-budget play is vetoed, unless the card search will run (a Hard play step): it is then left to
    /// PreferValuableCardRule, which keeps it only when every other play is worth under a VP.
    /// </summary>
    public void Apply(BotDecision decision, IBotVerdictSink sink)
    {
        bool searched = decision.Scratch.ContainsKey(PreferValuableCardRule.ScratchKey);
        Dictionary<Faction, int> spare = new();
        for (int i = 0; i < decision.Options.Count; i++)
        {
            CardState card = decision.Options[i].Kind == CliOptionKind.Card ? CardState.ForId(decision.Options[i].Id) : null;
            if (card == null) continue;
            if (!spare.TryGetValue(card.Faction, out int left)) spare[card.Faction] = left = Spare(card.Faction);
            if (left >= MaxConsumption) continue;   // nothing could break the budget: skip the projection

            // A normal play uses its own card, which the budget already counts; anything beyond it is extra.
            int free = decision.Spec.Kind == "HandCardPlay" ? 1 : 0;
            int? used = ProjectionValuer.CardsConsumed(card.Id);
            if (used is not int u || u <= free || u - free <= left) continue;
            string why = $"would run out of cards ({u} used, {left} spare)";
            if (!searched) { sink.Veto(i, why); continue; }
            if (!decision.Scratch.TryGetValue(OverBudgetKey, out object over)) decision.Scratch[OverBudgetKey] = over = new Dictionary<int, string>();
            ((Dictionary<int, string>)over)[i] = why;
        }
    }

    /// <summary>Cards in hand and deck beyond one play per remaining round and the expected enemy deck discards.</summary>
    internal static int Spare(Faction faction)
    {
        GameFlow flow = GameFlow.Instance;
        int roundsLeft = Math.Max(flow.MaxRound - flow.Round + 1, 0);
        FactionRecord piles = BoardState.Live.ForFaction(faction);
        return piles.Hand.Count + piles.Deck.Count - roundsLeft - ExpectedLosses(faction, flow.Round, roundsLeft) - Reserve;
    }

    /// <summary>
    /// Deck cards enemy effects are expected to take over the rounds left: this game's rate so far, blended with a prior
    /// of <c>bot_deck_loss_rate</c> (0.4/round; sims show 5-8 a game) worth <c>bot_deck_loss_prior_rounds</c> (4) rounds.
    /// As a floor, a faction no enemy had touched in seven rounds still budgeted 6 losses and never took Reallocate.
    /// </summary>
    private static int ExpectedLosses(Faction faction, int round, int roundsLeft)
    {
        double prior = CliArgs.GetDouble("bot_deck_loss_rate", 0.4), weight = CliArgs.GetDouble("bot_deck_loss_prior_rounds", 4);
        int lost = 0;
        List<GameMessage> messages = MultiplayerSession.Instance?.GameState?.GameMessages;
        if (messages != null)
        {
            FactionTeam team = StaticGameData.FactionTeamForFaction(faction);
            lost = messages.OfType<ForceDiscardCardsChangeEvent>()
                .Where(e => e.TargetFaction == faction && StaticGameData.FactionTeamForFaction(e.TriggeringFaction) != team)
                .Sum(e => e.DiscardedCardIds.Count);
        }
        double rate = (lost + prior * weight) / (Math.Max(round - 1, 0) + weight);
        return (int)Math.Ceiling(rate * roundsLeft);
    }
}
