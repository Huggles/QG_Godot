using System.Collections.Generic;
using Godot;

/// <summary>
/// The hover detail for one game history badge: the card that triggered it, drawn as a real card,
/// the cards it acted on beside it, and the message summary.
///
/// One instance owned by the Interface CanvasLayer rather than one popup per badge. GameHistoryList
/// sets clip_contents, so anything parented under a badge is clipped by the 48px strip; and a strip
/// full of badges would mean a CardScene each, every one of them loading a card texture. Same
/// singleton shape as <see cref="TriggerContextDisplay"/>, for the same reasons.
/// </summary>
public partial class HistoryDetailPopup : Control, LoadableUI
{
    public static HistoryDetailPopup Current;

    /// <summary>Gap between the hovered badge and the popup's near edge.</summary>
    private const float GapFromBadge = 8f;
    /// <summary>How close the popup may get to the edge of the screen.</summary>
    private const float ScreenMargin = 10f;

    /// <summary>
    /// Narrowest the text column gets. With cards shown it widens to the card grid so the two edges
    /// line up; a text-only entry wraps at this width and the panel shrinks to fit.
    /// </summary>
    private const float TextWidthAlone = 170f;

    /// <summary>Must match CardRow's separation and TargetGrid's h/v_separation in the scene.</summary>
    private const float CardGap = 6f;
    /// <summary>Must match HistoryArrow's custom_minimum_size.x in the scene.</summary>
    private const float ArrowWidth = 28f;
    /// <summary>Height kept free under the card grid for the summary text.</summary>
    private const float SummaryReserve = 120f;
    /// <summary>Panel margins around the grid, on top of the stylebox's own; see the Margin node.</summary>
    private const float MarginChrome = 16f;

    /// <summary>
    /// The card size the scene was designed at; a big entry shrinks below it, never above. CardScene
    /// derives its fonts from height, so this matches the hand's CardPreview (250x350), the size known to read.
    /// </summary>
    private Vector2 fullCardSize;

    private PanelContainer DetailPanel => GetNode<PanelContainer>("%HistoryDetailPanel");
    private GridContainer  TargetGrid => GetNode<GridContainer>("%TargetGrid");
    private HistoryArrow   Arrow => GetNode<HistoryArrow>("%HistoryArrow");
    private CardScene      CardSceneNode => GetNode<CardScene>("%HistoryCard");
    private RichTextLabel  SummaryLabel => GetNode<RichTextLabel>("%HistorySummary");

    /// <summary>
    /// The extra card slots for <see cref="GameHistoryEntry.TargetCardIds"/>, drawn in the grid after
    /// the source card. Grown on demand and then hidden rather than freed, so hovering along a strip
    /// of discard badges does not instantiate and free a CardScene per badge.
    /// </summary>
    private readonly List<CardScene> targetCards = new();

    /// <summary>
    /// Which badge the popup currently belongs to. The token that makes the hover hand-off between
    /// two adjacent badges order-independent: Godot does not guarantee whether exited(A) or
    /// entered(B) fires first inside one motion event, and <see cref="HideFor"/> being a no-op
    /// unless the caller still owns the popup is correct either way.
    /// </summary>
    private Control owner;

    public override void _Ready()
    {
        if (SessionIdentity.IsLocalAuthority(this))
        {
            Current = this;
            LoadUI();
        }
    }

    public void LoadUI()
    {
        fullCardSize = CardSceneNode.CustomMinimumSize;
        AsHistoryCard(CardSceneNode);
        DetailPanel.Visible = false;
        SetProcess(false);
    }

    /// <summary>How every card in this popup is drawn, source card and target cards alike.</summary>
    private static void AsHistoryCard(CardScene card)
    {
        card.TriggersEmphasis(false);   // a history hover must not drive the hand's card preview
        card.SetClickable(false);
        card.SetActivatable(true);      // clears the red "cannot use this" scrim
        card.SetMousePassthrough(true); // the popup floats over the board; it must not eat clicks
    }

    public override void _ExitTree()
    {
        base._ExitTree();
        if (Current == this) Current = null;
    }

    /// <summary>Open the popup for <paramref name="badge"/>, taking ownership from whoever had it.</summary>
    public void ShowFor(Control badge, GameHistoryEntry entry)
    {
        if (DetailPanel == null) return;

        owner = badge;

        // CardState.ForId returns null for an id that is not in game state, and CardFace.ForCard
        // would NRE on it. ShowCard routes through CardFace.ForCard, which branches on
        // IsFaceVisibleToLocalPlayer — so a face-down Response renders as the faction card back for
        // free, and because that is evaluated per hover, a card revealed later starts showing its
        // face in the history too.
        CardState card = entry.SourceCardId > -1 ? CardState.ForId(entry.SourceCardId) : null;
        bool hasSource = card != null || entry.BulletinLabel != null;
        List<int> targetIds = ResolvableCards(entry.TargetCardIds);

        // The arrow reads "source acted on these"; with only one side there is nothing to point at.
        // Hidden children are skipped by the HBox, separation included.
        bool hasArrow = hasSource && targetIds.Count > 0;
        Arrow.Visible = hasArrow;
        TargetGrid.Visible = targetIds.Count > 0;

        // Sized before anything is shown: ShowCard scales the card's fonts off its current Size.
        Vector2 cardSize = LayoutGrid(targetIds.Count, hasSource, badge);
        SetCardSize(CardSceneNode, cardSize);

        if (card != null)
        {
            CardSceneNode.Visible = true;
            CardSceneNode.ShowCard(entry.SourceCardId);
        }
        else if (entry.BulletinLabel != null)
        {
            CardSceneNode.Visible = true;
            CardSceneNode.ShowFace(CardFace.Bulletin(entry.BulletinLabel, entry.BulletinText));
        }
        else
        {
            // Containers skip hidden children, so this genuinely collapses the popup down to its text.
            CardSceneNode.Visible = false;
        }

        int targetsShown = ShowTargetCards(targetIds, cardSize);

        // Drives both the wrap width and, through it, the whole panel's width — the PanelContainer has
        // no minimum of its own, so a text-only entry collapses to just this column plus the margins.
        int cardsShown = (CardSceneNode.Visible ? 1 : 0) + targetsShown;
        float rowWidth = CardRowWidth(targetsShown > 0 ? TargetGrid.Columns : 0, CardSceneNode.Visible, cardSize.X);
        SummaryLabel.CustomMinimumSize = new Vector2(
            cardsShown > 0 ? Mathf.Max(TextWidthAlone, rowWidth) : TextWidthAlone, 0);

        // The sequence number is the same one on the badge, so a player can tie the popup back to the
        // entry they are pointing at.
        SummaryLabel.Text = $"[color=#888888]{entry.Sequence}.[/color] {entry.Summary}";

        DetailPanel.Visible = true;
        Reposition(badge);
        SetProcess(true);
    }

    /// <summary>
    /// The ids that are in game state; CardFace.ForCard would NRE on any other. Resolved per hover
    /// rather than at capture time, like the source card, so a card revealed later shows its face.
    /// </summary>
    private static List<int> ResolvableCards(IReadOnlyList<int> cardIds)
    {
        List<int> resolvable = new();
        if (cardIds == null) return resolvable;
        foreach (int id in cardIds)
            if (CardState.ForId(id) != null) resolvable.Add(id);
        return resolvable;
    }

    /// <summary>Fill the slots after the source card with the cards the entry acted on.</summary>
    private int ShowTargetCards(List<int> cardIds, Vector2 cardSize)
    {
        for (int i = 0; i < cardIds.Count; i++)
        {
            CardScene slot = TargetCardAt(i);
            SetCardSize(slot, cardSize);
            slot.ShowCard(cardIds[i]);  // ShowCard makes the slot visible again
        }
        for (int i = cardIds.Count; i < targetCards.Count; i++) targetCards[i].Visible = false;
        return cardIds.Count;
    }

    /// <summary>
    /// Pick TargetGrid's column count and the one card size for the source card, the arrow and
    /// <paramref name="targets"/> target cards so the row fits between the screen edge and the badge.
    /// Tries every column count and keeps the one with the largest cards; a single full-size row wins
    /// whenever it fits.
    /// </summary>
    private Vector2 LayoutGrid(int targets, bool hasSource, Control badge)
    {
        TargetGrid.Columns = Mathf.Max(targets, 1);
        if (targets + (hasSource ? 1 : 0) <= 1) return fullCardSize;

        float chrome = MarginChrome + (DetailPanel.GetThemeStylebox("panel")?.GetMinimumSize().X ?? 0f);
        Rect2 bounds = GetGlobalRect();
        float width  = badge.GetGlobalRect().Position.X - GapFromBadge - bounds.Position.X - ScreenMargin - chrome;
        float height = bounds.Size.Y - 2 * ScreenMargin - chrome - SummaryReserve;

        float bestScale = 0f;
        for (int cols = targets; cols >= 1; cols--)
        {
            int rows = Mathf.CeilToInt(targets / (float)cols);
            // Gaps and arrow are fixed pixels: the row width at card width 0 is exactly them.
            float fixedWidth = CardRowWidth(cols, hasSource, 0f);
            int across = cols + (hasSource ? 1 : 0);
            float scale = Mathf.Min(1f, Mathf.Min(
                (width  - fixedWidth) / (across * fullCardSize.X),
                (height - CardGap * (rows - 1)) / (rows * fullCardSize.Y)));
            if (scale > bestScale)
            {
                bestScale = scale;
                TargetGrid.Columns = cols;
            }
        }
        return (fullCardSize * Mathf.Max(bestScale, 0.1f)).Floor();
    }

    /// <summary>Width of the card row: the source card, then the arrow, then <paramref name="cols"/> target columns.</summary>
    private static float CardRowWidth(int cols, bool hasSource, float cardWidth)
    {
        float grid = cols > 0 ? cols * cardWidth + CardGap * (cols - 1) : 0f;
        if (!hasSource) return grid;
        if (cols == 0) return cardWidth;
        return cardWidth + CardGap + ArrowWidth + CardGap + grid;
    }

    /// <summary>
    /// Size is assigned as well as the minimum so the card's first render is already at the right
    /// scale; CardScene rescales itself on every later resize.
    /// </summary>
    private static void SetCardSize(CardScene card, Vector2 size)
    {
        card.CustomMinimumSize = size;
        card.Size = size;
    }

    /// <summary>The nth target slot, created on first use.</summary>
    private CardScene TargetCardAt(int index)
    {
        if (index < targetCards.Count) return targetCards[index];

        CardScene card = CardScene.CardScenePackedPath.Instantiate<CardScene>();
        TargetGrid.AddChild(card);
        AsHistoryCard(card);
        targetCards.Add(card);
        return card;
    }

    /// <summary>Release the popup, but only if <paramref name="badge"/> still owns it.</summary>
    public void HideFor(Control badge)
    {
        if (owner != badge) return;
        Release();
    }

    /// <summary>
    /// Only runs while the popup is open, and does two things.
    ///
    /// It releases the popup on the one way a hover can end that the engine does not report as a
    /// MouseExited: a modal opening on top of a stationary cursor. (A badge trimmed out of the window
    /// or clipped away is caught here too, though GameHistoryItem._ExitTree already handles those.)
    ///
    /// And it re-places the popup every frame, which is not belt-and-braces. The strip is
    /// bottom-aligned, so every new history entry shifts every existing badge up by a row — a popup
    /// placed once would end up pointing at the wrong badge while the cursor never moved. Repositioning
    /// continuously also absorbs the frame of lag in RichTextLabel's fit_content height, which is
    /// computed from a width the label only has after a layout pass.
    ///
    /// One rect test and a handful of float ops a frame, and only while something is shown.
    /// </summary>
    public override void _Process(double delta)
    {
        if (owner == null || !IsInstanceValid(owner) || !owner.IsVisibleInTree()
            || (!PhoneLayout.IsActive && !owner.GetGlobalRect().HasPoint(owner.GetGlobalMousePosition())))
        {
            Release();
            return;
        }
        Reposition(owner);
    }

    /// <summary>On the phone the popup stays after the tap that opened it, until a tap anywhere but on another badge.</summary>
    public override void _Input(InputEvent e)
    {
        if (owner != null && PhoneLayout.IsActive
            && e is InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: true }) Release();
    }

    private void Release()
    {
        owner = null;
        SetProcess(false);
        if (DetailPanel != null) DetailPanel.Visible = false;
    }

    /// <summary>
    /// Place the popup to the left of the badge — the strip hugs the right screen edge — vertically
    /// centred on it and clamped to stay on screen.
    ///
    /// Note the coordinate space: GetGlobalRect()/GlobalPosition on a Control are in the owning
    /// CanvasLayer's canvas space, not screen space. Badge and popup both live in the Interface
    /// layer, so they compare directly. Clamping against this root's own rect (a full-rect control
    /// in that same canvas) rather than GetViewportRect() keeps all the arithmetic in one space —
    /// the viewport rect only coincides with canvas space while the layer transform is identity.
    /// </summary>
    private void Reposition(Control badge)
    {
        // GetCombinedMinimumSize rather than DetailPanel.Size: Size is still last layout's value in
        // the frame the summary text changed, which would misplace the popup by the size delta.
        Vector2 size = DetailPanel.GetCombinedMinimumSize();

        // Assigned, not left to the layout: the panel is freely positioned rather than in a container,
        // so Godot only ever clamps its size *up* to the minimum and it would otherwise keep whatever
        // the scene's offsets gave it — a card-sized box around a single line of text.
        DetailPanel.Size = size;

        Rect2 anchor = badge.GetGlobalRect();
        Rect2 bounds = GetGlobalRect();

        float x = anchor.Position.X - GapFromBadge - size.X;
        float y = anchor.Position.Y + anchor.Size.Y * 0.5f - size.Y * 0.5f;

        x = Mathf.Max(bounds.Position.X + ScreenMargin, x);
        y = Mathf.Clamp(
            y,
            bounds.Position.Y + ScreenMargin,
            Mathf.Max(bounds.Position.Y + ScreenMargin, bounds.End.Y - size.Y - ScreenMargin));

        DetailPanel.GlobalPosition = new Vector2(x, y);
    }
}
