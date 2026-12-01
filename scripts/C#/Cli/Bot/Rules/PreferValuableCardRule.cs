using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// When choosing which card to play or activate, prefer the one whose projected outcome is worth the
/// most victory points — see <see cref="ProjectionValuer.ValueCard"/>, or with <c>bot_lookahead</c> on,
/// the best line of the faction's next own turns that opens with it (<see cref="TurnLookahead"/>).
///
/// A card the projection cannot value (a free-form step, a nested card play) is left unscored, i.e. at
/// 0: it neither wins nor loses on a number nobody computed. A card valued below 0 therefore ranks
/// under it, which is the point — that card is known to cost more than it gains on the board.
/// </summary>
public sealed class PreferValuableCardRule : IBotLateRule
{
    public string Name => "prefer_valuable_card";

    public string Description =>
        "When playing a card, prefer the one whose projected board outcome gains the most victory points";

    public double DefaultWeight => 1.0;

    public bool EnabledByDefault => true;

    public IReadOnlySet<string> Kinds { get; } = new HashSet<string> { "HandCardPlay", "ActivateCard" };

    public IReadOnlySet<CliOptionKind> OptionKinds { get; } = new HashSet<CliOptionKind> { CliOptionKind.Card };

    public bool AppliesTo(BotDecision decision) => true;

    public void Apply(BotDecision decision, IBotVerdictSink sink)
    {
        bool line = TurnLookahead.Applies(decision.Faction);
        if (line) EnemyTurnValue.NewDecision(decision.Faction);
        bool delayed = decision.Spec.Kind == "HandCardPlay" && DelayedCardValue.Applies(decision.Faction);
        double?[] values = new double?[decision.Options.Count];
        double[] later = new double[decision.Options.Count];
        for (int i = 0; i < decision.Options.Count; i++)
        {
            if (decision.Options[i].Kind != CliOptionKind.Card) continue;

            int cardId = decision.Options[i].Id;
            values[i] = line ? TurnLookahead.ValueLine(cardId, decision.Faction) : ProjectionValuer.ValueCard(cardId, decision.Faction);
            // A Status or Response card put down now pays on later turns, which the play alone does not show.
            if (!line && delayed) DelayedCardValue.NotePlayValue(cardId, values[i]);
            // A Response whose steps cannot run now (Rasputitsa) is only put down: nothing changes this turn, its worth is later.
            if (values[i] == null && !line && delayed && CardState.ForId(cardId)?.CardLogic?.IsResponse == true) values[i] = 0;
            if (!line && values[i] != null && delayed) later[i] = DelayedCardValue.Of(cardId, decision.Faction);
            // A card its persona's agenda names is played for that agenda: part of its floor on top of what the play shows.
            if (values[i] != null && decision.Spec.Kind == "HandCardPlay") later[i] += BotPersonas.PlayBonus(decision.Faction, cardId);
        }

        for (int i = 0; i < decision.Options.Count; i++)
        {
            if (decision.Options[i].Kind != CliOptionKind.Card) continue;
            if (values[i] == null) sink.Unvalued(i);
            else if (values[i].Value + later[i] != 0) sink.Score(i, values[i].Value + later[i]);
        }

        if (decision.Spec.Kind == "HandCardPlay" && (PimcSearch.Applies(decision.Faction) || IsmctsSearch.Applies(decision.Faction)))
            decision.Scratch[ScratchKey] = (values, later);
    }

    private const string ScratchKey = "prefer_valuable_card.values";

    /// <summary>How many times the best other play Reallocate Resources must score to be played (<c>bot_reallocate_lead</c>, 1.5).</summary>
    public static double ReallocateLead => CliArgs.GetDouble("bot_reallocate_lead", 1.5);

    private static bool IsReallocate(int cardId) => CardState.ForId(cardId)?.CardLogic is MutatorReallocateResources;

    /// <summary>
    /// Sampled worlds (<see cref="PimcSearch"/>, or the tree of <see cref="IsmctsSearch"/>) for the <see cref="PimcSearch.Top"/> best cards no rule vetoed, by play
    /// plus delayed value: each one's play value becomes the search's, tilted by the faction's traits (BotTraits). The rest
    /// are pruned — their totals held just under the weakest searched card's, so the choice never goes to a card the search
    /// did not look at. A danger <see cref="BotPurposes"/> finds (a threat to answer, a free star) decides which cards are
    /// searched; otherwise value first, and the traits roll a purpose among the plays within a margin of the best (<see cref="BotPurposes.Roll"/>).
    /// </summary>
    public void ApplyLate(BotDecision decision, BotAdvice advice)
    {
        if (!decision.Scratch.TryGetValue(ScratchKey, out object stashed)) return;
        (double?[] values, double[] later) = ((double?[], double[]))stashed;

        Faction faction = decision.Faction;
        BotPurposes.Clear(faction);
        List<int> valued = Enumerable.Range(0, values.Length).Where(i => values[i] != null && !advice.IsVetoed(i)).ToList();
        if (valued.Count < 2) return;

        // Danger first: a card answering it (BotPurposes) is all that is compared.
        bool purposes = BotPurposes.Applies(faction);
        BotPurposes.Choice choice = purposes ? BotPurposes.ChooseDanger(decision, valued) : null;
        List<int> pool = choice?.Shortlist is { Count: > 0 } shortlist ? shortlist : valued;

        // The cards searched are the best by play, later and trait value, so a trait tilt can bring a card into the search.
        double before = Math.Max(pool.Max(i => values[i].Value + later[i]) - pool.Min(i => values[i].Value + later[i]), 1) / 9;
        List<int> top = pool
            .OrderByDescending(i => values[i].Value + later[i] + BotTraits.Bonus(decision.Options[i].Id, faction) * before).ThenBy(i => i)
            .Take(PimcSearch.Top).ToList();

        bool tree = IsmctsSearch.Applies(faction);
        List<int> ids = top.Select(i => decision.Options[i].Id).ToList();
        Dictionary<int, double> searched = top.Count < 2 ? top.ToDictionary(i => decision.Options[i].Id, i => values[i].Value)
            : tree ? IsmctsSearch.Values(ids, faction) : PimcSearch.Values(ids, faction);
        List<int> found = top.Where(i => searched.ContainsKey(decision.Options[i].Id)).ToList();
        if (found.Count == 0) return;

        // The faction's traits (BotTraits) in points of the searched cards' 1-10 scale, turned back into VP.
        double low = found.Min(i => searched[decision.Options[i].Id] + later[i]);
        double high = found.Max(i => searched[decision.Options[i].Id] + later[i]);
        double point = Math.Max(high - low, 1) / 9;
        Dictionary<int, double> trait = found.ToDictionary(i => i, i => BotTraits.Bonus(decision.Options[i].Id, decision.Faction) * point);
        double Total(int i) => searched[decision.Options[i].Id] + later[i] + trait[i];

        // Reallocate Resources is a last resort: kept only while it beats the best other play by half again (bot_reallocate_lead).
        List<int> all = found;
        List<int> others = found.Where(i => !IsReallocate(decision.Options[i].Id)).ToList();
        if (others.Count > 0 && others.Count < found.Count)
        {
            double second = others.Max(Total);
            List<int> kept = found.Where(i => !IsReallocate(decision.Options[i].Id) || Total(i) >= second + (ReallocateLead - 1) * Math.Abs(second)).ToList();
            if (CliArgs.Verbose && kept.Count < found.Count)
                DebugUtilities.PrintAi($"REALLOCATE {faction}: dropped, {found.Except(kept).Max(Total):0.##} is under {ReallocateLead:0.#}x the best other play {second:0.##}");
            found = kept;
        }

        // Value first, then the traits: they roll a purpose among the plays within the margin of the best, never a clearly worse one.
        List<int> chosen = found;
        if (purposes && choice == null && found.Count > 1)
        {
            double best = found.Max(Total);
            double margin = Math.Max(BotPurposes.MarginVp, BotPurposes.MarginShare * Math.Abs(best));
            choice = BotPurposes.Roll(decision, found.Where(i => Total(i) >= best - margin).ToList(), found.Count, best, margin, Total);
            if (choice?.Shortlist is { Count: > 0 } kept) chosen = kept;
        }
        double Penalty(int i) => choice != null && choice.Penalty.TryGetValue(i, out double p) ? p : 0;

        // What the margin and the purpose roll saw, for the AI PICK line (the scores below are held under the pick, not values).
        advice.SearchValues = new();
        foreach (int i in all)
            advice.SearchValues[decision.Options[i].Label] = (Total(i),
                (later[i] != 0 ? $", later {later[i]:0.##}" : "") + (trait[i] != 0 ? $", traits {trait[i]:+0.##;-0.##}" : "")
                + (Penalty(i) != 0 ? $", -{Penalty(i):0.##} to fetch for {choice.Purpose}" : "")
                + (found.Contains(i) ? "" : $", dropped: under {ReallocateLead:0.#}x the best other play"));

        // Written as differences on top of what Apply scored, so this rule's total is the new value.
        foreach (int i in chosen) advice.Score(i, searched[decision.Options[i].Id] - Penalty(i) + trait[i] - values[i].Value);
        // Held on the totals, every rule's points included, so no other rule lifts a card left out over the ones chosen from.
        double floor = chosen.Min(advice.ScoreAt) - 0.01;
        double weight = advice.CurrentWeight;
        for (int i = 0; i < values.Length; i++)
            if (weight > 0 && decision.Options[i].Kind == CliOptionKind.Card && !advice.IsVetoed(i) && !chosen.Contains(i) && advice.ScoreAt(i) > floor)
                advice.Score(i, (floor - advice.ScoreAt(i)) / weight);

        if (CliArgs.Verbose)
        {
            // On the searched cards' 1-10 scale, best 10, with the raw VP and its later and trait parts after it.
            var totals = found.Select(i => (i, total: searched[decision.Options[i].Id] + later[i] + trait[i])).OrderByDescending(p => p.total).ToList();
            double best = totals[0].total, worst = totals[^1].total;
            if (choice != null) DebugUtilities.PrintAi($"PURPOSE {faction}: {choice.Summary} -> {string.Join(", ", choice.Shortlist.Select(i => decision.Options[i].Label))}");
            DebugUtilities.PrintAi($"{(tree ? "ISMCTS" : "PIMC")} RANK {decision.Faction}: " + string.Join(", ", totals.Select(p =>
                $"{decision.Options[p.i].Label}={(best > worst ? 1 + 9 * (p.total - worst) / (best - worst) : 10):0.#} ({p.total:0.##}"
                + (later[p.i] != 0 ? $", later {later[p.i]:0.##}" : "") + (trait[p.i] != 0 ? $", traits {trait[p.i]:+0.##;-0.##}" : "") + ")")));
        }
    }
}
