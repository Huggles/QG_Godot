using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

/// <summary>
/// <c>card_audit_out=path</c>: at the opening discard, every Status and Response card in each faction's hand and deck priced
/// as a Hard AI seat prices it, part by part, with the trigger lines behind each part; then the process quits. A deck card is
/// moved into the hand while it is measured (the valuation only prices hand cards) and put back after.
/// </summary>
public static class CardAudit
{
    /// <summary>At the opening discard, or with <c>card_audit_turn=N</c> at the first play step from game turn N on.</summary>
    public static bool Wanted
    {
        get
        {
            if (_done || CliArgs.Get("card_audit_out", "") is not { Length: > 0 }) return false;
            int turn = CliArgs.GetInt("card_audit_turn", 0);
            BoardState live = BoardState.Live;
            return turn <= 0 ? live.GameTurn < 1 : live.GameTurn >= turn && live.TurnStep == TurnStep.PLAY_CARD;
        }
    }

    private static bool _done;

    public static void Run()
    {
        _done = true;
        foreach (Faction faction in StaticGameData.PlayableFactions)
        {
            foreach (string name in AiSeatRuntime.HardSwitches) BotSides.Force(name, faction, true);
            foreach (string name in AiSeatRuntime.SeatSwitches) BotSides.Force(name, faction, true);
        }
        ProjectionValuer.ForgetCaches();
        BotBattleFacts.Prepare();

        StringBuilder tsv = new(), why = new();
        tsv.AppendLine("faction\tcard\ttype\tfrom\tnow\theld\town\tenemy\tquality\tdelayed\tkeep\taverage\tengine\tthreat\ttext");
        why.AppendLine($"Card audit at game turn {BoardState.Live.GameTurn} ({BoardState.Live.CurrentFaction}, step {BoardState.Live.TurnStep}): round {GameFlow.Instance?.Round}, horizon {ProjectionValuer.Horizon}, status turns {DelayedCardValue.StatusTurns}, discount {DelayedCardValue.Discount}");
        foreach (Faction faction in StaticGameData.PlayableFactions)
            if (FactionState.ForEnum(faction) != null) Audit(faction, tsv, why);

        string path = CliArgs.Get("card_audit_out", "");
        System.IO.File.WriteAllText(path, tsv.ToString());
        System.IO.File.WriteAllText(System.IO.Path.ChangeExtension(path, ".why.txt"), why.ToString());
    }

    private static void Audit(Faction faction, StringBuilder tsv, StringBuilder why)
    {
        FactionRecord own = BoardState.Live.ForFaction(faction);
        double average = ProjectionValuer.CardWorth(faction);
        why.AppendLine($"\n===== {faction}: average card {average:0.##}; hand {string.Join(", ", CardState.ForIds(own.Hand.ToList()).Select(c => c.CardName))}");
        List<int> hand = own.Hand.ToList();
        double[] keeps = GiveUpWorstCardsRule.Keeps(hand, faction);
        why.AppendLine("Discard order (keep score, floors and intruder pressure in): " + string.Join(", ",
            hand.Select((id, i) => (id, keep: keeps[i])).OrderBy(p => p.keep).Select(p => $"{CardState.ForId(p.id).CardName} {p.keep:0.##}")));
        DelayedCardValue.Forget();

        // The hand's other cards first, as the yardstick: what a Build or Battle is kept at.
        foreach (int id in own.Hand.ToList())
        {
            CardState card = CardState.ForId(id);
            if (card.CardLogic.IsStatus || card.CardLogic.IsResponse) continue;
            Row(tsv, faction, card, "hand", ProjectionValuer.ValueCard(id, faction), HeldCardValue.Of(faction).GetValueOrDefault(id),
                0, 0, false, 0, DelayedCardValue.KeepValue(id, faction), average);
        }

        IEnumerable<IGrouping<string, int>> tables = own.Hand.Concat(own.Deck)
            .Where(id => CardState.ForId(id).CardLogic is { } logic && (logic.IsStatus || logic.IsResponse))
            .GroupBy(id => CardState.ForId(id).CardName);
        foreach (IGrouping<string, int> copies in tables)
        {
            int id = copies.OrderBy(c => own.Hand.Contains(c) ? 0 : 1).First();
            CardState card = CardState.ForId(id);
            bool moved = !own.Hand.Contains(id);
            if (moved)
            {
                own.Deck.Remove(id);
                own.Hand.Add(id);
                GameStateCalculator.CalculateAll();
            }
            try
            {
                List<string> lines = new();
                DelayedCardValue.Trace = lines.Add;
                double? now = ProjectionValuer.ValueCard(id, faction);
                double held = HeldCardValue.Of(faction).GetValueOrDefault(id);
                double delayed = DelayedCardValue.Of(id, faction);
                var parts = DelayedCardValue.LastParts;
                double keep = DelayedCardValue.KeepValue(id, faction);
                DelayedCardValue.Trace = null;
                Row(tsv, faction, card, moved ? "deck" : "hand", now, held, parts.Own, parts.Enemy, parts.Quality, delayed, keep, ProjectionValuer.CardWorth(faction));
                why.AppendLine($"\n{card.CardName} ({card.CardData.CardType}, {(moved ? "deck" : "hand")}): keep {keep:0.##} = max(now {now?.ToString("0.##") ?? "-"}, held {held:0.##}) + delayed {delayed:0.##}");
                why.AppendLine($"  text: {card.CardData.Text}");
                foreach (string line in lines) why.AppendLine("  " + line);
            }
            finally
            {
                DelayedCardValue.Trace = null;
                if (moved)
                {
                    own.Hand.Remove(id);
                    own.Deck.Add(id);
                    GameStateCalculator.CalculateAll();
                }
                DelayedCardValue.Forget();
            }
        }
    }

    private static void Row(StringBuilder tsv, Faction faction, CardState card, string from, double? now, double held, double own, double enemy,
                            bool quality, double delayed, double keep, double average)
    {
        string text = (card.CardData.Text ?? "").Replace('\t', ' ').Replace('\n', ' ');
        tsv.AppendLine(string.Join("\t", faction, card.CardName, card.CardData.CardType, from, now?.ToString("0.##") ?? "-", held.ToString("0.##"),
            own.ToString("0.##"), enemy.ToString("0.##"), quality ? "yes" : "", delayed.ToString("0.##"), keep.ToString("0.##"), average.ToString("0.##"),
            GiveUpWorstCardsRule.IsEngine(card.Id, faction) ? "yes" : "", BotThreats.Bonus(card.Id, faction).ToString("0.##"), text));
    }
}
