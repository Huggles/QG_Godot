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
            // Not a Response no coming turn can set off: Japan put down China Offensive with no army near China, turn after turn,
            // instead of the Build Navy that would land there (2026-12-03).
            bool deadResponse = delayed && later[i] <= 0 && CardState.ForId(cardId)?.CardLogic?.IsResponse == true;
            if (values[i] != null && decision.Spec.Kind == "HandCardPlay" && !deadResponse) later[i] += BotPersonas.PlayBonus(decision.Faction, cardId);
        }

        for (int i = 0; i < decision.Options.Count; i++)
        {
            if (decision.Options[i].Kind != CliOptionKind.Card) continue;
            if (values[i] == null) sink.Unvalued(i);
            // A table card's use may be declined for free: one known to cost more than it gains is not used. Scores alone
            // never make the bot pass, so Frontal Assault paid two cards every time it was offered, for an empty space
            // when no enemy army was in reach (2026-12-12). Vetoing every option passes the prompt. A use with an enemy
            // piece to hit is always taken, as the user asked: early on two cards valued about one army kill, so Frontal
            // Assault was declined even with an army next door.
            else if (decision.Spec.Kind == "ActivateCard" && values[i].Value < 0 && !HasUnitTarget(decision.Options[i].Id))
                sink.Veto(i, $"costs more than it gains ({values[i].Value:0.##} VP)");
            else if (values[i].Value + later[i] != 0) sink.Score(i, values[i].Value + later[i]);
        }

        if (decision.Spec.Kind == "HandCardPlay" && (PimcSearch.Applies(decision.Faction) || IsmctsSearch.Applies(decision.Faction)))
            decision.Scratch[ScratchKey] = (values, later);
    }

    internal const string ScratchKey = "prefer_valuable_card.values";

    /// <summary>Whether the card, used now, could hit a piece (Frontal Assault: an enemy army in or next to the space battled).</summary>
    private static bool HasUnitTarget(int cardId) =>
        CardState.ForId(cardId)?.CardLogic?.Targets()?.Targets.Any(t => t.Kind == TargetKind.Unit) == true;

    /// <summary>A play over the card budget is kept while every other searched play is worth under this (<c>bot_budget_escape_vp</c>, 1).</summary>
    public static double BudgetEscapeVp => CliArgs.GetDouble("bot_budget_escape_vp", 1.0);

    /// <summary>How many times the best other play Reallocate Resources must score to be played (<c>bot_reallocate_lead</c>, 1.5).</summary>
    public static double ReallocateLead => CliArgs.GetDouble("bot_reallocate_lead", 1.5);

    private static bool IsReallocate(int cardId) => CardState.ForId(cardId)?.CardLogic is MutatorReallocateResources;

    /// <summary>A Status on <paramref name="faction"/>'s table used at the start of its turn without spending the play (Superior Planning, Volkssturm).</summary>
    internal static bool IsFreeStatus(int cardId, Faction faction) =>
        CardState.ForId(cardId)?.CardLogic is { IsFreePlayStepActivation: true } && BoardState.Live.ForFaction(faction).Status.Contains(cardId);

    /// <summary>Every other card held on the totals just under <paramref name="pick"/>, every rule's points included, so no other rule lifts one over it.</summary>
    private static void Hold(BotDecision decision, BotAdvice advice, double?[] values, int pick)
    {
        double hold = advice.ScoreAt(pick) - 0.01;
        double weight = advice.CurrentWeight;
        for (int i = 0; i < values.Length; i++)
            if (weight > 0 && decision.Options[i].Kind == CliOptionKind.Card && !advice.IsVetoed(i) && i != pick && advice.ScoreAt(i) > hold)
                advice.Score(i, (hold - advice.ScoreAt(i)) / weight);
    }

    /// <summary>A play this many VP below the best searched one still goes on the die (<c>bot_die_margin</c>, 1).</summary>
    public static double MarginVp => CliArgs.GetDouble("bot_die_margin", 1.0);

    /// <summary>Or this share of the best play's value, when more (<c>bot_die_margin_share</c>, 0.15).</summary>
    public static double MarginShare => CliArgs.GetDouble("bot_die_margin_share", 0.15);

    /// <summary>How far below a best play worth <paramref name="best"/> a play may be and still go on the die.</summary>
    private static double Margin(double best) => Math.Max(MarginVp, MarginShare * Math.Abs(best));

    /// <summary>Whether close plays are drawn by lot rather than the best always taken (<c>bot_die=all|none|AXIS|ALLIES</c>, all by default).</summary>
    public static bool RollsDie(Faction faction) => BotSides.Includes("bot_die", "all", faction);

    /// <summary>
    /// Sampled worlds (<see cref="PimcSearch"/>, or the tree of <see cref="IsmctsSearch"/>) for the <see cref="PimcSearch.Top"/> best cards no rule vetoed, by play
    /// plus delayed value: each one's play value becomes the search's, plus what dealing with an intruder adds (<see cref="BotThreats.Bonus"/>).
    /// The rest are held just under the pick, so the choice never goes to a card the search did not look at. A danger
    /// <see cref="BotDanger"/> finds (a threat to answer, a free star) decides which cards are searched. Then value: the plays
    /// within a margin of the best go on a die, each as likely as its value is above the margin's floor.
    /// </summary>
    public void ApplyLate(BotDecision decision, BotAdvice advice)
    {
        // Plays over the card budget (keep_cards_to_end) are vetoed here unless the search lifted them.
        Dictionary<int, string> over = decision.Scratch.TryGetValue(KeepCardsToEndRule.OverBudgetKey, out object o) ? (Dictionary<int, string>)o : new();
        HashSet<int> lifted = new();
        try { Search(decision, advice, over, lifted); }
        finally
        {
            foreach (var (i, why) in over)
                if (!lifted.Contains(i)) advice.Veto(i, $"keep_cards_to_end: {why}");
        }
    }

    private void Search(BotDecision decision, BotAdvice advice, Dictionary<int, string> over, HashSet<int> lifted)
    {
        if (!decision.Scratch.TryGetValue(ScratchKey, out object stashed)) return;
        (double?[] values, double[] later) = ((double?[], double[]))stashed;

        Faction faction = decision.Faction;
        BotDanger.Clear(faction);
        List<int> valued = Enumerable.Range(0, values.Length).Where(i => values[i] != null && !advice.IsVetoed(i)).ToList();
        if (valued.Count < 2) return;

        // A free start-of-turn Status (Superior Planning) leaves the play unspent, so it goes first unless it costs us;
        // played after a card, its "beginning of your turn" is gone. One that costs us is not searched as a play either.
        List<int> free = valued.Where(i => IsFreeStatus(decision.Options[i].Id, faction)).ToList();
        int first = free.Where(i => values[i] >= 0).DefaultIfEmpty(-1).First();
        if (first >= 0)
        {
            advice.PickNote = $"free start-of-turn {decision.Options[first].Label} first, the play stays";
            if (CliArgs.Verbose) DebugUtilities.PrintAi($"PICK {faction}: {advice.PickNote}");
            Hold(decision, advice, values, first);
            return;
        }
        valued = valued.Except(free).ToList();
        if (valued.Count < 2) return;

        // Danger first: a card clearing it (BotDanger) is all that is compared; one that only part-answers it is searched with the rest.
        BotDanger.Choice danger = BotDanger.Applies(faction) ? BotDanger.ChooseDanger(decision, valued) : null;
        List<int> pool = danger is { Exclusive: true, Shortlist.Count: > 0 } ? danger.Shortlist : valued;

        // The cards searched are the best by play, later and threat value, so a card that deals with an intruder is searched.
        // Copies of one card are one play: three Build Armies must not fill the plan's slots and push Build Navy out.
        double before = Math.Max(pool.Max(i => values[i].Value + later[i]) - pool.Min(i => values[i].Value + later[i]), 1) / 9;
        List<int> top = pool
            .OrderByDescending(i => values[i].Value + later[i] + BotThreats.Bonus(decision.Options[i].Id, faction) * before).ThenBy(i => i)
            .GroupBy(i => decision.Options[i].Label).Select(g => g.First())
            .Take(PimcSearch.Top).ToList();
        if (danger is { Exclusive: false }) top.AddRange(danger.Shortlist.Except(top));

        bool tree = IsmctsSearch.Applies(faction);
        List<int> ids = top.Select(i => decision.Options[i].Id).ToList();
        Dictionary<int, List<int>> plans = null;
        if (tree && top.Count >= 2 && OwnPlans.Applies(faction))
        {
            // Our own cards planned over the next turns, enemies idle; only the best few first cards meet the enemy search.
            List<OwnPlans.Plan> planned = OwnPlans.Best(ids.Prepend(IsmctsSearch.Pass).ToList(), faction);
            plans = planned.ToDictionary(p => p.First, p => p.Later);
            HashSet<int> kept = planned.Where(p => p.First != IsmctsSearch.Pass).Take(OwnPlans.Keep).Select(p => p.First).ToHashSet();
            top = top.Where(i => kept.Contains(decision.Options[i].Id)).ToList();
            ids = top.Select(i => decision.Options[i].Id).ToList();
        }
        // The search stops early on a card it compares as the pick below does: by its total, down to the die's margin.
        Dictionary<int, int> optionOf = top.ToDictionary(i => decision.Options[i].Id, i => i);
        IsmctsSearch.Comparison comparison = new(
            gains =>
            {
                if (gains.Count == 0) return new Dictionary<int, double>();
                Dictionary<int, double> sums = gains.ToDictionary(g => g.Key, g => g.Value + later[optionOf[g.Key]]);
                double step = Math.Max(sums.Values.Max() - sums.Values.Min(), 1) / 9;
                return sums.ToDictionary(s => s.Key, s => s.Value + BotThreats.Bonus(s.Key, faction) * step);
            },
            Margin,
            top.Where(i => over.ContainsKey(i) || IsReallocate(decision.Options[i].Id)).Select(i => decision.Options[i].Id).ToHashSet());
        Dictionary<int, double> searched = top.Count < 2 && plans == null ? top.ToDictionary(i => decision.Options[i].Id, i => values[i].Value)
            : tree ? IsmctsSearch.Values(ids, faction, plans, comparison) : PimcSearch.Values(ids, faction);
        List<int> found = top.Where(i => searched.ContainsKey(decision.Options[i].Id)).ToList();
        if (found.Count == 0) return;

        // The intruder pressure (BotThreats) in points of the searched cards' 1-10 scale, turned back into VP.
        double low = found.Min(i => searched[decision.Options[i].Id] + later[i]);
        double high = found.Max(i => searched[decision.Options[i].Id] + later[i]);
        double point = Math.Max(high - low, 1) / 9;
        Dictionary<int, double> threat = found.ToDictionary(i => i, i => BotThreats.Bonus(decision.Options[i].Id, faction) * point);
        double Total(int i) => searched[decision.Options[i].Id] + later[i] + threat[i];

        List<int> all = found;
        Dictionary<int, string> dropped = new();

        // A play over the card budget is kept only while every other searched play is worth under a VP: a dead turn now
        // costs more than running a card short at the end.
        List<int> within = found.Where(i => !over.ContainsKey(i)).ToList();
        if (within.Count < found.Count)
        {
            if (within.Count == 0) return;
            double bestWithin = within.Max(Total);
            List<int> overs = found.Except(within).ToList();
            bool keep = bestWithin < BudgetEscapeVp;
            if (keep) lifted.UnionWith(overs);
            else
            {
                foreach (int i in overs) dropped[i] = $"over the card budget, best other play {bestWithin:0.##}";
                found = within;
            }
            if (CliArgs.Verbose)
                DebugUtilities.PrintAi($"BUDGET {faction}: {string.Join(", ", overs.Select(i => decision.Options[i].Label))} " +
                                       (keep ? $"kept, every other play is under {BudgetEscapeVp:0.#} VP (best {bestWithin:0.##})"
                                             : $"dropped, the best other play is worth {bestWithin:0.##}"));
        }

        // Reallocate Resources is a last resort: kept only while it beats the best other play by half again (bot_reallocate_lead).
        List<int> others = found.Where(i => !IsReallocate(decision.Options[i].Id)).ToList();
        if (others.Count > 0 && others.Count < found.Count)
        {
            double second = others.Max(Total);
            List<int> kept = found.Where(i => !IsReallocate(decision.Options[i].Id) || Total(i) >= second + (ReallocateLead - 1) * Math.Abs(second)).ToList();
            foreach (int i in found.Except(kept)) dropped[i] = $"under {ReallocateLead:0.#}x the best other play";
            if (CliArgs.Verbose && kept.Count < found.Count)
                DebugUtilities.PrintAi($"REALLOCATE {faction}: dropped, {found.Except(kept).Max(Total):0.##} is under {ReallocateLead:0.#}x the best other play {second:0.##}");
            found = kept;
        }

        // Value decides; plays within the margin of the best are drawn by lot, each as likely as it is above the margin's floor.
        int pick = found.OrderByDescending(Total).ThenBy(i => i).First();
        Dictionary<int, double> chance = new();
        string note = null;
        double best = Total(pick), margin = Margin(best), floor = best - margin;
        // Copies of one card are one play: the best-valued copy goes on the die.
        List<int> near = found.Where(i => Total(i) > floor).OrderByDescending(Total).ThenBy(i => i)
            .GroupBy(i => decision.Options[i].Label).Select(g => g.First()).ToList();
        if (RollsDie(faction) && near.Count > 1)
        {
            double sum = near.Sum(i => Total(i) - floor);
            foreach (int i in near) chance[i] = (Total(i) - floor) / sum;
            double roll = new Random(PimcSearch.Seed(faction) ^ 0x5DEECE6).NextDouble();
            pick = near[^1];
            foreach (int i in near)
            {
                if (roll < chance[i]) { pick = i; break; }
                roll -= chance[i];
            }
            note = $"die over {near.Count} plays within {margin:0.##} of the best {best:0.##}: " +
                   string.Join(", ", near.Select(i => $"{decision.Options[i].Label} {100 * chance[i]:0}%"));
        }
        // The danger is named when it decided the shortlist, or when the pick is one of the cards that part-answer it.
        if (danger != null && (danger.Exclusive || danger.Shortlist.Contains(pick)))
            note = danger.Summary + (note != null ? "; " + note : "");
        advice.PickNote = note;

        // What the search saw, for the AI PICK line (the scores below are held under the pick, not values).
        advice.SearchValues = new();
        foreach (int i in all)
            advice.SearchValues[decision.Options[i].Label] = (Total(i),
                (later[i] != 0 ? $", later {later[i]:0.##}" : "") + (threat[i] != 0 ? $", threat +{threat[i]:0.##}" : "")
                + (chance.TryGetValue(i, out double c) ? $", die {100 * c:0}%" : "")
                + (dropped.TryGetValue(i, out string why) ? $", dropped: {why}" : ""));

        // Written as a difference on top of what Apply scored, so this rule's total is the new value.
        advice.Score(pick, searched[decision.Options[pick].Id] + threat[pick] - values[pick].Value);
        Hold(decision, advice, values, pick);

        if (CliArgs.Verbose)
        {
            // On the searched cards' 1-10 scale, best 10, with the raw VP and its later and threat parts after it.
            var totals = found.Select(i => (i, total: Total(i))).OrderByDescending(p => p.total).ToList();
            double worst = totals[^1].total;
            if (note != null) DebugUtilities.PrintAi($"PICK {faction}: {note} -> {decision.Options[pick].Label}");
            DebugUtilities.PrintAi($"{(tree ? "ISMCTS" : "PIMC")} RANK {decision.Faction}: " + string.Join(", ", totals.Select(p =>
                $"{decision.Options[p.i].Label}={(best > worst ? 1 + 9 * (p.total - worst) / (best - worst) : 10):0.#} ({p.total:0.##}"
                + (later[p.i] != 0 ? $", later {later[p.i]:0.##}" : "") + (threat[p.i] != 0 ? $", threat +{threat[p.i]:0.##}" : "") + ")")));
        }
    }
}
