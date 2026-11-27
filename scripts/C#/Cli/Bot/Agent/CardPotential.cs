using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Godot;

/// <summary>
/// What a card tends to be worth when its faction gets to play it: the mean score hand cards were played at over Hard
/// sim games of the base game (<c>card_values_out</c>, gathered into <see cref="TablePath"/>). A card with nothing to do
/// this turn (a Build Army with no useful space) is still worth that later, so giving it up costs it.
///
/// A card measured a few times is pulled toward its faction's mean (<see cref="PriorWeight"/> samples of it). In the last
/// rounds a card held may never be played, so the worth shrinks with the turns left to play it. Cards the table does not
/// know (an expansion's) have none. <c>bot_card_potential=all|none|AXIS|ALLIES</c>, all by default.
/// </summary>
public static class CardPotential
{
    private const string TablePath = "res://assets/data/bot/card_potential.json";

    /// <summary>Samples' worth of the faction's mean a card's own mean is blended with.</summary>
    private const double PriorWeight = 3;

    /// <summary>Turns a held card waits, about, before its faction plays it: fewer rounds left than this and it may never be.</summary>
    private const double TurnsToPlay = 4;

    private sealed record Entry(double Mean, int Count);

    private static readonly object Gate = new();
    private static Dictionary<(Faction, string), double> _worth;

    public static bool Applies(Faction faction) => BotSides.Includes("bot_card_potential", "all", faction);

    /// <summary>The worth of <paramref name="cardId"/> held for later, for <paramref name="valuer"/>; null when off or unmeasured.</summary>
    public static double? Of(int cardId, Faction valuer)
    {
        if (!Applies(valuer) || CardState.ForId(cardId) is not { } card) return null;
        if (!Table().TryGetValue((card.Faction, card.CardName), out double worth)) return null;
        GameFlow flow = GameFlow.Instance;
        int roundsLeft = flow == null ? 1 : Math.Max(flow.MaxRound - flow.Round + 1, 0);
        return worth * Math.Min(1.0, roundsLeft / TurnsToPlay);
    }

    /// <summary>The table, read once: each card's mean blended with its faction's.</summary>
    private static Dictionary<(Faction, string), double> Table()
    {
        lock (Gate)
        {
            if (_worth != null) return _worth;
            _worth = new Dictionary<(Faction, string), double>();
            if (!FileAccess.FileExists(TablePath)) return _worth;

            var byFaction = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, Entry>>>(FileAccess.GetFileAsString(TablePath));
            foreach ((string factionName, Dictionary<string, Entry> cards) in byFaction)
            {
                if (!Enum.TryParse(factionName, out Faction faction) || cards.Count == 0) continue;
                double prior = cards.Values.Sum(e => e.Mean * e.Count) / Math.Max(cards.Values.Sum(e => e.Count), 1);
                foreach ((string name, Entry entry) in cards)
                    _worth[(faction, name)] = (entry.Mean * entry.Count + prior * PriorWeight) / (entry.Count + PriorWeight);
            }
            return _worth;
        }
    }
}
