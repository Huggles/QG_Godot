using System.Collections.Generic;
using System.Threading.Tasks;

public partial class DrawCardsChangeEvent : ChangeEvent
{
    public int NumberOfCards { get; set; }
    public bool ShowDrawnCards { get; set; }

    public DrawCardsChangeEvent(Faction triggeringFaction, Faction targetFaction, int numberOfCards, bool showDrawnCards = true) : base(triggeringFaction)
    {
        TriggeringFaction = triggeringFaction;
        TargetFaction = targetFaction;
        NumberOfCards = numberOfCards;
        ShowDrawnCards = showDrawnCards;
    }

    public override ChangeEventDto ToDto()
    {
        DrawCardsChangeEventDto dto = ChangeEventDto.Build<DrawCardsChangeEventDto>(this, Id);
        dto.NumberOfCards = NumberOfCards;
        dto.ShowDrawnCards = ShowDrawnCards;
        return dto;
    }

    /// <summary>Filled by Mutate; read by the draw presentation and the history popup.</summary>
    public IReadOnlyList<int> DrawnCardIds => _drawnCardIds;
    private List<int> _drawnCardIds = new();
    private bool _mutated;

    /// <summary>What actually reached the hand: fewer than NumberOfCards when the deck ran short. The request until Mutate has run.</summary>
    public int DrawnCount => _mutated ? _drawnCardIds.Count : NumberOfCards;

    public override void Mutate(BoardState board)
    {
        _drawnCardIds = board.DrawCards(TargetFaction, NumberOfCards);
        _mutated = true;
    }

    protected override Task OnLiveMutatedAsync() => GameAPI.PresentDraw(TargetFaction, _drawnCardIds, ShowDrawnCards);

    /// <summary>
    /// Cards move from the draw pile to the hand (and, on a reshuffle, from the discard back to the
    /// draw pile). Piles only — no piece moves and no turn/step/trigger context shifts.
    /// </summary>
    public override RecalcScope RecalcScope => RecalcScope.Decks;

    public override string SummaryText()
    {
        return DrawnCount == 0
            ? $"{TargetFaction.WithPlayer()} had no cards left to draw"
            : $"{TargetFaction.WithPlayer()} drew {DrawnCount} card(s) from the deck";
    }
}
