using Godot;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// The game history strip: a bottom-aligned column of <see cref="GameHistoryItem"/> badges, newest at
/// the bottom, capped at <see cref="MaxItems"/>.
///
/// No ScrollContainer and no fading. With a hard cap the content can never overflow the strip, which
/// is what lets the whole thing stay on screen permanently — the badges are narrow enough to cost
/// almost nothing, so there is nothing to hide.
/// </summary>
public partial class GameHistoryList : VBoxContainer
{
    /// <summary>
    /// How many badges the strip keeps. Must satisfy <c>MaxItems * row height &lt;= strip height</c>
    /// (30px rows against the 630px strip laid out in user_interface.tscn: offset_top 200,
    /// offset_bottom -250 of 1080). Raise it past that and the oldest badges get silently clipped by
    /// clip_contents instead of freed, which looks like a bug rather than a cap.
    /// </summary>
    private const int MaxItems = 20;

    /// <summary>On the phone only the newest few show, each large enough that together they fill the screen's height.</summary>
    private const int PhoneItems = 10;
    public const float PhoneMargin = 12f;

    /// <summary>The local strip, for <see cref="RevealDock"/> to sit beside. Null on headless and between games.</summary>
    public static GameHistoryList Current { get; private set; }

    /// <summary>The newest badge, or null when the strip is empty.</summary>
    public Control NewestBadge => GetChildCount() > 0 ? GetChild<Control>(GetChildCount() - 1) : null;

    private List<int> DisplayedChangeEventIds = new(); // to prevent duplicates when joining mid-game

    /// <summary>
    /// The number shown on the next badge. Its own counter rather than GameMessage.Id, which counts
    /// every message on the channel — including the ones that never become history — so the badges
    /// would read 3, 7, 8, 14. Not derived from the child count either, because trimming must not
    /// renumber the entries still on screen.
    /// </summary>
    private int nextSequence = 1;

    /// <summary>
    /// Whether this is the locally-controlled copy. user_interface.tscn is instanced once per
    /// PlayerScene, each with its own multiplayer authority, and only the local one draws history.
    /// </summary>
    private bool isLocalList;

    public override void _Ready()
    {
        // RemoveChild before QueueFree: a queued child still counts in GetChildren() this frame, so
        // leaving the design-time placeholders in place would make TrimToWindow free the real badges
        // it had just added.
        foreach (Node child in GetChildren())
        {
            RemoveChild(child);
            child.QueueFree();
        }

        isLocalList = SessionIdentity.IsLocalAuthority(this);
        if (!isLocalList) return;
        Current = this;

        AddUnprocessedChangeEvents();
        EventBus.Instance.GameChangeEventAfter += OnGameChangeEventApplied;
        PhoneLayout.Changed += FitItems;
    }

    public override void _ExitTree()
    {
        base._ExitTree();
        if (Current == this) Current = null;
        PhoneLayout.Changed -= FitItems;
        if (isLocalList && EventBus.Instance != null)
        {
            EventBus.Instance.GameChangeEventAfter -= OnGameChangeEventApplied;
        }
    }

    private void AddUnprocessedChangeEvents()
    {
        foreach (GameMessage message in GetUnprocessedChangeEvents())
        {
            AddChild(GameHistoryItem.Create(GameHistoryEntry.For(message, nextSequence)));
            nextSequence++;
        }
        TrimToWindow();
    }

    private void OnGameChangeEventApplied(string changeEventName)
    {
        AddUnprocessedChangeEvents();
    }

    /// <summary>
    /// Drop the oldest badges back down to <see cref="MaxItems"/>. RemoveChild is immediate, so a
    /// second call in the same frame counts correctly; the freed item's _ExitTree releases the hover
    /// popup if that badge happened to own it.
    /// </summary>
    private void TrimToWindow()
    {
        List<Node> items = GetChildren().ToList();
        for (int i = 0; i < items.Count - MaxItems; i++)
        {
            RemoveChild(items[i]);
            items[i].QueueFree();
        }
        FitItems();
    }

    /// <summary>Sizes the badges for the layout in use. The older ones are only hidden on the phone, so the desktop strip gets them back.</summary>
    private void FitItems()
    {
        Vector2 size = PhoneLayout.IsActive
            ? new Vector2(PhoneLayout.HistoryWidth, Mathf.Floor((GetViewportRect().Size.Y - 2 * PhoneMargin) / PhoneItems))
            : GameHistoryItem.DefaultSize;
        int firstShown = PhoneLayout.IsActive ? GetChildCount() - PhoneItems : 0;
        foreach (GameHistoryItem item in GetChildren().OfType<GameHistoryItem>())
        {
            item.Visible = item.GetIndex() >= firstShown;
            item.FitTo(size);
        }
    }

    // Phone: a finger slides over the strip and the detail of each badge it crosses opens, as cards do in the hand.
    /// <summary>How far beside the narrow strip the finger may stray and still read it.</summary>
    private const float SlideReach = 48f;
    private bool sliding;
    private ulong slideStartedAt;
    private Vector2 slideStartedFrom;
    /// <summary>The badge whose detail the finger has open, or null beside the strip.</summary>
    private GameHistoryItem slidOver;

    /// <summary>A finger went down on a badge: its detail opens, and <see cref="_Input"/> follows the finger from there.</summary>
    public void StartSlide(GameHistoryItem badge, Vector2 at)
    {
        sliding = true;
        slideStartedAt = Time.GetTicksMsec();
        slideStartedFrom = at;
        slidOver = badge;
        badge.ShowDetail();
    }

    public override void _Input(InputEvent e)
    {
        if (!sliding) return;
        if (e is InputEventMouseMotion motion) SlideTo(motion.Position);
        else if (e is InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: false } release) EndSlide(release.Position);
    }

    private void SlideTo(Vector2 at)
    {
        GameHistoryItem under = GetChildren().OfType<GameHistoryItem>()
            .FirstOrDefault(item => item.Visible && item.GetGlobalRect().GrowIndividual(SlideReach, 0, SlideReach, 0).HasPoint(at));
        if (under == slidOver) return;
        LeaveBadge();
        slidOver = under;
        under?.ShowDetail();
    }

    /// <summary>Lifting the finger ends the reading, but after a short tap the detail stays until the next tap.</summary>
    private void EndSlide(Vector2 at)
    {
        sliding = false;
        bool tapped = Time.GetTicksMsec() - slideStartedAt < FactionHandDisplay.TapMilliseconds
            && at.DistanceTo(slideStartedFrom) < FactionHandDisplay.TapDrift;
        if (!tapped) LeaveBadge();
        slidOver = null;
    }

    /// <summary>The badge may have been trimmed away under the finger.</summary>
    private void LeaveBadge()
    {
        if (IsInstanceValid(slidOver)) slidOver.HideDetail();
    }

    /// <summary>
    /// The messages that still need a badge. State changes from before the first turn (starting units,
    /// opening hands, the opening discard) are setup, not play, and get none. Read off the log rather
    /// than GameFlow.GameTurn so a restored or rejoined game leaves out the same ones. Presentation
    /// messages stay: this strip is where a player re-reads an opening commander message.
    /// </summary>
    private List<GameMessage> GetUnprocessedChangeEvents()
    {
        List<GameMessage> unprocessed = new();
        bool firstTurnStarted = false;
        foreach (GameMessage ev in MultiplayerSession.Instance.GameState.GameMessages)
        {
            if (ev is ChangeRoundChangeEvent) firstTurnStarted = true;
            if (!firstTurnStarted && ev is ChangeEvent) continue;

            if (!DisplayedChangeEventIds.Contains(ev.Id) && ev.ToHistoryItem)
            {
                unprocessed.Add(ev);
                DisplayedChangeEventIds.Add(ev.Id);
            }
        }
        return unprocessed;
    }
}
