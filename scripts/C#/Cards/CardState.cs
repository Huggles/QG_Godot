using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json.Serialization;
public partial class CardState : StateObject
{
    [JsonIgnore] public CardData CardData { get; set; }
    public Faction Faction { get; set; }

    public string CardName => CardData != null ? CardData.Label : string.Empty;
    public ChangeEvent TriggeredByChangeEvent { get; set; }

    [JsonIgnore] public CardLogic CardLogic { get; set; } = null;

    /// <summary>This card's runtime data on the live board.</summary>
    [JsonIgnore] public CardRecord Record { get; } = new();
    [JsonIgnore] public override TagContainer Tags => Record.Tags;

    public List<int> PlayedInTurn { get => Record.PlayedInTurn; set => Record.PlayedInTurn = value; }
    public List<int> ActivatedInTurns { get => Record.ActivatedInTurns; set => Record.ActivatedInTurns = value; }
    public int EnteredHandInTurn { get => Record.EnteredHandInTurn; set => Record.EnteredHandInTurn = value; }

    /// <summary>Drawn this round or last; a starting-hand card never is.</summary>
    [JsonIgnore] public bool IsRecentlyDrawn => EnteredHandInTurn > 0 && GameFlow.Instance != null
        && StaticGameData.RoundForTurn(GameFlow.Instance.GameTurn) - StaticGameData.RoundForTurn(EnteredHandInTurn) <= 1;

    /// <summary>
    /// True once this card's face has been shown to every player, and false again as soon as it
    /// returns to play. Only Response cards are ever hidden, so this only matters for them.
    ///
    /// Deliberately NOT derived from <see cref="ActivatedInTurns"/>: that list gates real rules
    /// (CardData.MultipleActivationsPerTurn, Condition.CardHasNotBeenActivatedThisTurn), so clearing
    /// it to re-hide a recycled card would also let the card be activated again in the same turn.
    ///
    /// Written only from ChangeEvent.Mutate bodies, so every peer derives the same value by
    /// replaying the message stream. Like ActivatedInTurns it is deliberately outside ComputeHash — a
    /// peer cannot get it wrong independently, it can only learn it from the wire.
    /// </summary>
    public bool IsRevealed { get => Record.IsRevealed; set => Record.IsRevealed = value; }

    /// <summary>
    /// Whether the card was blocked by a card reaction. This is set by the card logic that blocks the card, and is used to prevent the card from being activated.
    /// </summary>
    public bool IsBlocked { get => Record.IsBlocked; set => Record.IsBlocked = value; }

    /// <summary>
    /// Whether this peer may see the card's face. A Response card is played face down and stays
    /// secret until it is activated; every other card type is public when played/revealed, or when the player owns the card's faction. 
    /// Purely a presentation rule — the authoritative state is identical on every peer, only the render differs.
    ///
    /// Read only by the UI (CardFace.ForCard), so the headless-false answer from LocalPlayerControls
    /// is never reached on a server. The card type check is first so a non-Response card never
    /// touches PlayerScene.
    /// </summary>
    [JsonIgnore]
    public bool IsFaceVisibleToLocalPlayer {
        get {
            return IsRevealed || PresentationServices.Notification.LocalPlayerControls(Faction);
        }
        
    }

    public bool IsPlayed => IsPlayedOn(BoardState.Live);

    /// <summary>Whether this card is played on <paramref name="board"/>. The override point: see BulletinCardState.</summary>
    public virtual bool IsPlayedOn(BoardState board) => board.Of(this).Tags.Has(Tag.IsPlayed, Faction);

    /// <summary>
    /// In its owner's discard pile. Deliberately not derived from Tag.IsPlayed — discarded cards keep
    /// that tag (see GameStateCalculator.CalculatePlayedCardsForFaction), so "played" and "discarded"
    /// cannot be told apart by tag alone.
    /// </summary>
    public bool IsDiscarded => IsDiscardedOn(BoardState.Live);

    /// <inheritdoc cref="IsDiscarded"/>
    public virtual bool IsDiscardedOn(BoardState board) => board.ForFaction(Faction).Discarded.Contains(Id);

    /// <summary>
    /// The card face CardScene renders. Virtual so a card that is not a faction card — see
    /// BulletinCardState — can supply its own art instead of a per-faction frame. Only ever read by the
    /// UI, so a headless server (which never loads card textures) never evaluates it.
    /// </summary>
    [JsonIgnore]
    public virtual Texture2D FrontTexture =>
        FactionState.ForEnum(Faction).FactionData.CardFrontTextures[CardData.CardType];

    /// <summary>
    /// The body text CardFace renders. Virtual for the same reason as <see cref="FrontTexture"/>: a
    /// Bulletin is not a card, and its text belongs to its ActivatableMutator — which may compute it
    /// from live game state, so it has to be read at render time rather than from the copy baked into
    /// the synthetic CardData when the Bulletin was registered.
    ///
    /// CardData.Label has no equivalent override: a card's title never changes.
    ///
    /// In the player's language: the key <c>CARD_&lt;UniqueName&gt;_TEXT</c>, falling back to the card
    /// data's English. Display only; <see cref="CardData"/>.Text stays the English the CLI and the wire use.
    /// </summary>
    [JsonIgnore]
    public virtual string DisplayText => Localization.TranslateOr(CardData.TextKey ?? $"CARD_{CardData.UniqueName}_TEXT", CardData.Text);

    // Constructor
    public CardState(CardData cardData)
    {
        CardData = cardData;
        this.CardLogic = InitiateCardLogicClass();
    }

    /// <summary>
    /// Takes a pre-built CardLogic instead of reflecting one from CardData.ExecutionClass. Used by
    /// BulletinCardState: an activatable mutator's Label/Text live on its CardLogic subclass, so the
    /// logic must exist before the synthetic CardData can be built. Callers are responsible for
    /// setting CardLogic.CardState and CardLogic.CardSteps, which InitiateCardLogicClass does itself.
    /// </summary>
    protected CardState(CardData cardData, CardLogic cardLogic)
    {
        CardData = cardData;
        this.CardLogic = cardLogic;
    }

    public CardLogic InitiateCardLogicClass()
    {
        // TypeRegistry rather than Type.GetType, which cannot see a card class in an expansion assembly.
        Type cardType = TypeRegistry.Resolve(CardData.ExecutionClass);
        if(cardType != null) {            
            CardLogic cardLogic = (CardLogic)Activator.CreateInstance(cardType);
            cardLogic.CardState = this;
            cardLogic.CardSteps = cardLogic.OnActivate();
            return cardLogic;
        }
        DebugUtilities.PrintPeerError($"Could not find card logic class for: {CardData.ExecutionClass}");
        return null;
    }

    // Static helpers
    public static CardState ForId(int cardId) => GameSession.Current.GameState.CardStatesById.TryGetValue(cardId, out var state) ? state : null;
    // Static helpers
    public static List<CardState> ForIds(List<int> cardIds)
    {
        // In card order, as the id lookup's values were, without copying every card first.
        List<CardState> all = GameSession.Current.GameState.CardStates;
        List<CardState> found = new(cardIds.Count);
        for (int i = 0; i < all.Count; i++)
            if (cardIds.Contains(all[i].Id)) found.Add(all[i]);
        return found;
    }

    public static CardState ForName(string cardName) => GameSession.Current.GameState.CardStatesByName.Keys.Contains(cardName) ? GameSession.Current.GameState.CardStatesByName[cardName] : GameSession.Current.GameState.CardStatesByName.ToList().Find(kv => kv.Key.StartsWith(cardName)).Value;
    public static CardState ForNumber(int cardNumber)
    {
        if (!StaticGameData.CardDataByNumber.TryGetValue(cardNumber, out CardData cardData))
            return null;
        return ForName(cardData.UniqueName);
    }
    

    public static Dictionary<int, CardState> All => GameSession.Current.GameState.CardStatesById;
    /// <summary>The faction's cards by id, in card order. Shared: read it, never change it.</summary>
    public static Dictionary<int, CardState> AllForFaction(Faction faction) =>
        GameSession.Current.GameState.CardStatesForFaction(faction);
}