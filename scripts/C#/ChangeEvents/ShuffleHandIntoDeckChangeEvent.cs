using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

/// <summary>A faction's whole hand goes back into its draw deck, which is shuffled: the opening mulligan.</summary>
public partial class ShuffleHandIntoDeckChangeEvent : ChangeEvent
{
    /// <summary>The deck's order afterwards, decided by the host and replicated, like RecycleCardChangeEvent.ShuffledOrder.</summary>
    public List<int> ShuffledOrder { get; set; }

    public ShuffleHandIntoDeckChangeEvent(Faction targetFaction) : base(Faction.NONE)
    {
        TargetFaction = targetFaction;
    }

    public override ChangeEventDto ToDto()
    {
        ShuffleHandIntoDeckChangeEventDto dto = ChangeEventDto.Build<ShuffleHandIntoDeckChangeEventDto>(this, Id);
        dto.ShuffledOrder = ShuffledOrder;
        return dto;
    }

    protected override void ApplyDtoFields(GameMessageDto dto)
    {
        base.ApplyDtoFields(dto);
        if (dto is ShuffleHandIntoDeckChangeEventDto d) ShuffledOrder = d.ShuffledOrder;
    }

    protected override Task ResolveChoicesAsync()
    {
        if (!IsServer || ReplayContext.IsReplaying) return Task.CompletedTask;

        FactionRecord piles = BoardState.Live.ForFaction(TargetFaction);
        List<int> order = piles.Deck.Concat(piles.Hand).ToList();
        GameRandom.Shuffle(order);
        ShuffledOrder = order;
        return Task.CompletedTask;
    }

    public override void Mutate(BoardState board)
    {
        FactionRecord piles = board.ForFaction(TargetFaction);
        List<int> hand = piles.Hand.ToList();
        piles.Hand.Clear();
        // An unresolved projection keeps the deck unshuffled: a fork does not draw.
        if (ShuffledOrder == null)
        {
            piles.Deck.AddRange(hand);
            return;
        }
        piles.Deck.Clear();
        piles.Deck.AddRange(ShuffledOrder);
    }

    public override string SummaryText()
        => $"{TargetFaction.WithPlayer()} shuffled their hand into their draw deck ({ShuffledOrder?.Count ?? 0} cards)";
}
