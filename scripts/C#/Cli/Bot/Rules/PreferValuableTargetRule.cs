using System.Collections.Generic;
using System.Linq;

/// <summary>
/// When a card step asks for its target — a country, unit, faction, or the card a play step takes —
/// prefer the option whose outcome is worth the most victory points. The asking step lists what every option would do (<see cref="CardStep.PossibleOutcomes()"/>),
/// so each option is valued by projecting exactly the event it causes.
///
/// Fires only on the step's OWN choice: a prompt raised under the step for something else — the
/// unit recall an empty pool forces, a reaction window — matches no listed option and is left alone.
/// </summary>
public sealed class PreferValuableTargetRule : IBotRule
{
    public string Name => "prefer_valuable_target";

    public string Description =>
        "When a card asks for a target, prefer the one whose projected outcome gains the most victory points";

    public double DefaultWeight => 1.0;

    public bool EnabledByDefault => true;

    public IReadOnlySet<string> Kinds { get; } = new HashSet<string>
    {
        "SelectCountry", "SelectUnit", "SelectBattleTarget", "SelectFaction", "SelectCard",
    };

    public IReadOnlySet<CliOptionKind> OptionKinds { get; } = new HashSet<CliOptionKind>
    {
        CliOptionKind.Country, CliOptionKind.Unit, CliOptionKind.Faction, CliOptionKind.Card,
    };

    public bool AppliesTo(BotDecision decision)
        => decision.Request.OriginStepId >= 0 && decision.Request is not InputRequest.SelectUnitRequestHandler { IsRecall: true };

    /// <summary>
    /// A play step asking which card to take (Reallocate Resources): each candidate is worth what playing
    /// it would achieve. Only the step's own candidates are scored, so any other card prompt raised under
    /// it is left alone.
    /// </summary>
    private static void ScorePlays(BotDecision decision, CardStep step, IBotVerdictSink sink)
    {
        IReadOnlyList<int> candidates;
        try { candidates = step.PossiblePlays(StepContext.Live(step.PreviousOutcome)); }
        catch (System.Exception) { return; }
        if (candidates == null) return;

        for (int i = 0; i < decision.Options.Count; i++)
        {
            CliOption option = decision.Options[i];
            if (option.Kind != CliOptionKind.Card || !candidates.Contains(option.Id)) continue;

            double? value = ProjectionValuer.ValuePlay(option.Id, decision.Faction);
            if (value == null) sink.Unvalued(i);
            else if (value.Value != 0) sink.Score(i, value.Value);
        }
    }

    public void Apply(BotDecision decision, IBotVerdictSink sink)
    {
        if (!GameSession.Current.GameState.CardStepsById.TryGetValue(decision.Request.OriginStepId, out CardStep step)) return;

        if (step.Kind == StepKind.PlayCard) { ScorePlays(decision, step, sink); return; }

        IReadOnlyList<StepOption> outcomes = step.PossibleOutcomes();
        if (outcomes == null)
        {
            for (int i = 0; i < decision.Options.Count; i++) sink.Unvalued(i);
            return;
        }
        try
        {
            Dictionary<TargetRef, ChangeEvent> byTarget = outcomes
                .Where(o => o.Target != null)
                .GroupBy(o => o.Target.Value)
                .ToDictionary(g => g.Key, g => g.First().Event);

            double?[] values = new double?[decision.Options.Count];
            bool[] home = new bool[decision.Options.Count], vital = new bool[decision.Options.Count];
            bool?[] fits = new bool?[decision.Options.Count];
            BotDanger.Choice carried = BotDanger.CarriedFor(decision.Faction);
            for (int i = 0; i < decision.Options.Count; i++)
            {
                CliOption option = decision.Options[i];
                TargetKind? kind = option.Kind switch
                {
                    CliOptionKind.Country => TargetKind.Country,
                    CliOptionKind.Unit => TargetKind.Unit,
                    CliOptionKind.Faction => TargetKind.Faction,
                    _ => null,
                };
                if (kind == null) continue;
                if (!byTarget.TryGetValue(new TargetRef(kind.Value, option.Id), out ChangeEvent outcome)) { sink.Unvalued(i); continue; }

                values[i] = ProjectionValuer.ValueOf(outcome, decision.Faction);
                if (values[i] == null) sink.Unvalued(i);
                if (carried != null) fits[i] = BotDanger.Fits(outcome, decision.Faction, carried);
                int hit = HitUnit(outcome);
                CountryState at = hit >= 0 ? BoardState.Live.CountryStateOf(UnitState.ForId(hit)) : null;
                home[i] = at != null && BotThreats.AtCapital(decision.Faction, at.Id);
                vital[i] = at != null && BotThreats.InVitalSea(decision.Faction, at.Id);
            }

            // The danger the card was played to answer (BotDanger) keeps only the targets that answer it, when any does.
            if (carried != null) KeepFitting(decision, carried, fits, sink);

            // On the options' 1-10 scale (BotThreats): a piece at our capital is pressed hard, and an enemy Navy in our vital
            // sea (the North Sea, the Sea of Japan) is the top priority.
            List<double> known = values.Where(v => v != null).Select(v => v.Value).ToList();
            double point = known.Count == 0 ? 0 : System.Math.Max(known.Max() - known.Min(), 1) / 9;
            for (int i = 0; i < values.Length; i++)
            {
                if (values[i] == null) continue;
                double value = values[i].Value + (vital[i] || home[i] ? BotThreats.Pressure(decision.Faction, vital[i]) * point : 0);
                if (value != 0) sink.Score(i, value);
            }
        }
        finally
        {
            StepChoice.Release(outcomes);
        }
    }

    /// <summary>Veto the options that do not answer <paramref name="carried"/>'s danger, unless none does; noted for the AI CHOICE line.</summary>
    private static void KeepFitting(BotDecision decision, BotDanger.Choice carried, bool?[] fits, IBotVerdictSink sink)
    {
        int fitting = fits.Count(f => f == true), judged = fits.Count(f => f != null);
        if (fitting == 0 || fitting == judged) return;
        for (int i = 0; i < fits.Length; i++)
            if (fits[i] == false) sink.Veto(i, $"does not answer the {carried.Summary}");
        string note = $"{carried.Summary}: {fitting} of {judged} targets answer it";
        BotDanger.NoteTargets(decision.Faction, note);
        if (CliArgs.Verbose)
            DebugUtilities.PrintAi($"DANGER {decision.Faction} {decision.Spec.Kind}: {note} -> " +
                                     string.Join(", ", decision.Options.Where((o, i) => fits[i] == true).Select(o => o.Label)));
    }

    /// <summary>The piece <paramref name="outcome"/> battles or removes, or -1.</summary>
    private static int HitUnit(ChangeEvent outcome) => outcome switch
    {
        BattleUnitChangeEvent battle => battle.UnitId,
        RemoveUnitChangeEvent removal => removal.UnitId,
        _ => -1,
    };
}
