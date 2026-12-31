using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

/// <summary>
/// One modal, for one <see cref="ModalConfig"/>, resolved once and then freed. The scene root is the
/// styled panel itself and shrinks to its content, so <see cref="ModalStack"/> can place several of
/// them side by side; all the full-screen chrome — backdrop, click-blocking, gutter, centring —
/// belongs to that host, once.
///
/// One-shot is what makes a modal prompt recallable. The old single instance answered its pending
/// request as <see cref="ModalResult.Cancelled"/> every time anything else needed the modal, so
/// dismissing was answering and there was nothing to come back to. Here putting a prompt aside is
/// <see cref="Park"/> — <c>Visible = false</c> on an intact subtree — which leaves the
/// <see cref="TaskCompletionSource{TResult}"/>, the selection lists and the item subscriptions
/// completely untouched.
/// </summary>
public partial class PresentationModal : PanelContainer, LoadableUI
{
	public RichTextLabel TitleText => GetNode<RichTextLabel>("%TitleText");
	public GridContainer GridCardContainer => GetNode<GridContainer>("%GridCardContainer");
	public ScrollContainer CardScrollContainer => GetNode<ScrollContainer>("%CardScrollContainer");
	public Button ExitButton => GetNode<Button>("%ExitButton");
	public Button ConfirmButton => GetNode<Button>("%ConfirmButton");
	public Button ParkButton => GetNodeOrNull<Button>("%ParkButton");

	/// <summary>The stack that owns this instance. Set by <see cref="ModalStack.Open"/> before Prepare.</summary>
	internal ModalStack Host;

	private ModalConfig _activeConfig;
	private List<int> _selectedItems = new();
	private List<int> _orderedItems = new();
	private TaskCompletionSource<ModalResult> _tcs;

	private Tween _activeTween;
	public List<PresentationItem> PresentationItems = new();
	public List<Control> PresentationItemControls = new();

	/// <summary>Resolved (answered, cancelled or abandoned). Nothing may reopen or re-place it.</summary>
	private bool _closed;

	/// <summary>On screen, as decided by the host's layout pass. Not the same as parked.</summary>
	private bool _placed;

	/// <summary>The player put this aside deliberately; only a recall brings it back.</summary>
	public bool IsParked { get; private set; }

	/// <summary>
	/// Playing an outgoing fade: still visible, so still holding its slot in the host's row, but on its
	/// way off screen. The host holds off placing anything new while this is true — a modal faded in
	/// beside a departing neighbour is laid out around width that is about to vanish, and slides across
	/// the moment it does.
	/// </summary>
	public bool IsFadingOut { get; private set; }

	/// <summary>
	/// The burn has been set going, so it - not <see cref="DismissAfterDelay"/> - decides when this
	/// closes. Latched rather than read off the effects, because the host re-places a modal on every
	/// relayout and each of those fades it back in.
	/// </summary>
	private bool _burning;

	/// <summary>Asks the player for something, as opposed to only showing them something.</summary>
	public bool IsRequest => _activeConfig != null && _activeConfig.Mode != ModalSelectionMode.Display;

	public bool CanPark => IsRequest && !_activeConfig.AutoDismiss && !IsParked && !_closed
						   && _tcs != null && !_tcs.Task.IsCompleted;

	public Task<ModalResult> Result => _tcs.Task;

	public string Title => _activeConfig?.Title ?? "(untitled)";

	/// <summary>This modal's identity for <see cref="ModalStack"/>'s toggle check, or null.</summary>
	public string DedupeKey => _activeConfig?.DedupeKey;

	public override void _Ready()
	{
		Hide();
		LoadUI();
	}

	public void LoadUI()
	{
		if (ConfirmButton != null)
		{
			ConfirmButton.Pressed += OnConfirmButtonPressed;
			ConfirmButton.Visible = false;
		}
		Visible = false;
		Modulate = new Color(1, 1, 1, 0);
		ExitButton.Visible = false;
		ExitButton.Pressed += OnExitButtonPressed;
		if (ParkButton != null)
		{
			ParkButton.Pressed += OnParkButtonPressed;
			ParkButton.Visible = false;
			// Names the action, because the button itself is now just a glyph in the title bar.
			ParkButton.TooltipText = "HUD_MODAL_TOOLTIP_PARK";
		}
	}

	/// <summary>Show and hide speed, kept off the presentation-speed setting.</summary>
	private const int FadeMilliseconds = 250;

	private void FadeIn(Action onComplete = null)
	{
		_activeTween?.Kill();
		_activeTween = GetTree().CreateTween();
		_activeTween.TweenProperty(this, "modulate:a", 1, GameSettings.GetFixedDurationSeconds(FadeMilliseconds))
			.Finished += () => onComplete?.Invoke();
	}

	private void FadeOut(Action onComplete = null)
	{
		_activeTween?.Kill();
		_activeTween = GetTree().CreateTween();
		_activeTween.TweenProperty(this, "modulate:a", 0, GameSettings.GetFixedDurationSeconds(FadeMilliseconds))
			.Finished += () => onComplete?.Invoke();
	}

	// ── Setup ────────────────────────────────────────────────────────────────

	/// <summary>
	/// Build this instance's content. Called once, by <see cref="ModalStack.Open"/>, after the node is
	/// in the tree so the %-unique lookups resolve and the grid can be measured.
	///
	/// Deliberately does not show anything: placement is the host's decision, and Escape is the host's
	/// to route, because with several modals up there is no single "top" for either.
	/// </summary>
	public Task<ModalResult> Prepare(ModalConfig config)
	{
		if (_activeConfig != null)
		{
			DebugUtilities.PrintPeerErrorRaw(
				"PresentationModal.Prepare called twice on one instance; ignoring the second config.");
			return _tcs.Task;
		}

		_activeConfig = config;
		_selectedItems.Clear();
		_orderedItems.Clear();
		_tcs = new TaskCompletionSource<ModalResult>();

		HandlePresentationItems(config.Items, config.Mode != ModalSelectionMode.Display);
		TitleText.Text = config.Title.ToUpperInvariant();

		ConfirmButton.Visible = config.ShowApplyButton;
		// Through UpdateConfirmButton rather than setting the plain label, so the count is right from the
		// start: it used to read a bare "Apply" until the first click. That matters more now that Apply
		// with nothing selected is the only way to decline an optional prompt — "Apply (0)" says what
		// pressing it will do, "Apply" does not.
		UpdateConfirmButton();
		ExitButton.Visible = config.ShowCancelButton;
		// The label becomes the tooltip, not the caption: this is the "×" in the title bar now, and
		// writing "Close" over it would replace the glyph with a word. Hovering still tells the player
		// whether this closes, cancels or quits.
		ExitButton.TooltipText = config.CancelLabel;
		if (ParkButton != null)
			ParkButton.Visible = config.ShowParkButton;

		if (config.AutoDismiss && GameSettings.IsAutoDismissModal)
		{
			// Not gated on Visible any more. That guard let a stale timer from an already-dismissed
			// modal hide the *next* one, and it would now be worse: an overflow-hidden auto-dismiss
			// modal would never resolve at all, stalling whichever animation is awaiting it.
			_ = DismissAfterDelay();
		}
		else if (config.AutoDismiss)
		{
			ShowExitButton();
		}

		return _tcs.Task;
	}

	private async Task DismissAfterDelay()
	{
		await Task.Delay(GameSettings.DurationLong);
		// A burn already under way owns the closing — it ends when the cards are gone, not on a clock.
		// The timer still runs for a burn-away modal, because one that never got room on screen never
		// starts its burn, and something is awaiting it.
		if (!_closed && !_burning) Close(ModalResult.Cancelled, dock: true);
	}

	private void ShowExitButton()
	{
		ExitButton.Visible = true;
	}

	/// <summary>
	/// Set the items burning, and close this once the last of them has gone. Called at the end of every
	/// fade-in and does nothing unless the config asked for it (see <see cref="ModalConfig.WithBurnAway"/>).
	///
	/// A burn per item rather than one over the modal: the shader burns a subtree in that subtree's own
	/// coordinates, so this is what lets each card fray to its own shape instead of the whole panel —
	/// title bar included — dissolving as one sheet.
	/// </summary>
	private void BurnItemsAway()
	{
		if (_burning || _closed || _activeConfig?.BurnAway != true) return;
		if (!GameSettings.IsAutoDismissModal) return;
		// A docking modal burns in the dock at the end of its linger, not here; the timer closes it.
		if (_activeConfig.Dock && RevealDock.CanAccept) return;

		_burning = true;

		float seconds = (float)GameSettings.DurationLongSeconds;
		// Zero while headless or fast-forwarding a save-game restore, where there is nothing to watch and
		// a zero-length tween would only cost a frame before closing anyway.
		if (seconds <= 0 || PresentationItemControls.Count == 0)
		{
			Close(ModalResult.Cancelled);
			return;
		}

		Tween burn = BurnItems(seconds);
		if (burn == null) Close(ModalResult.Cancelled);
		else burn.Finished += () => { if (!_closed) Close(ModalResult.Cancelled); };
	}

	/// <summary>Burn every item. Returns the last burn's tween (they all run the same length), or null.</summary>
	internal Tween BurnItems(float seconds)
	{
		Tween burn = null;
		foreach (Control control in PresentationItemControls)
		{
			if (!IsInstanceValid(control)) continue;
			burn = BurnEffect.Attach(control).Play(seconds);
		}
		return burn;
	}

	/// <summary>Whether the dock should burn this one's items before it leaves.</summary>
	internal bool BurnsInDock => _activeConfig?.BurnAway == true;

	// ── Placement, parking and recall ────────────────────────────────────────

	/// <summary>
	/// The host's only visibility lever. Un-placing is instant rather than faded so a relayout settles
	/// in a single pass; the player's own <see cref="Park"/> is the one that fades.
	/// </summary>
	internal void SetPlaced(bool placed)
	{
		if (_closed || placed == _placed) return;
		_placed = placed;

		if (placed)
		{
			Visible = true;
			// A recall lands here mid-park-fade and takes that fade's tween with it, so its callback will
			// never clear this.
			IsFadingOut = false;
			// The burn waits for the fade rather than starting with it, so the player gets to read the
			// cards at full opacity before they start going.
			FadeIn(BurnItemsAway);
		}
		else
		{
			_activeTween?.Kill();
			IsFadingOut = false;
			Visible = false;
			Modulate = new Color(1, 1, 1, 0);
		}
	}

	/// <summary>
	/// Put this prompt aside without answering it. Nothing about <c>_tcs</c>, the selection lists, the
	/// reorder badges, the scroll position or the item subscriptions is touched, so a recall returns the
	/// player to exactly where they were. A hidden Control receives no mouse input, which is why the
	/// item subscriptions can safely stay live.
	/// </summary>
	public bool Park()
	{
		if (!CanPark) return false;

		IsParked = true;
		// Cleared here rather than in the fade callback so the host's relayout sees it already unplaced
		// and its SetPlaced(false) becomes a no-op, letting this fade play out.
		_placed = false;
		IsFadingOut = true;
		FadeOut(() =>
		{
			// A recall during the fade wins: it has already put this back on screen.
			if (!IsParked) return;
			IsFadingOut = false;
			Visible = false;
			// The host measures "is anything on screen" off its row's visible children, so it cannot know
			// this fade finished. Without telling it, the full-screen backdrop would stay up over a
			// prompt nobody can see — with parking, that would block the very board the player parked to
			// look at.
			Host?.OnModalVisibilityChanged();
		});
		Host?.OnModalParked(this);
		return true;
	}

	/// <summary>
	/// Mark this no longer put aside; the host's relayout is what actually places it again. Emits
	/// nothing — a recall is not an answer.
	/// </summary>
	internal void Unpark()
	{
		IsParked = false;
		// A recall inside the park fade: the fade's callback no longer clears IsFadingOut, and the
		// host's relayout waits on it, so drop the fade here or the stack never places anything again.
		if (!IsFadingOut) return;
		_activeTween?.Kill();
		IsFadingOut = false;
	}

	/// <summary>
	/// Escape, routed here by the host because only it knows which of several modals is on top.
	/// Returns whether the key was consumed.
	/// </summary>
	public bool HandleEscape()
	{
		if (_closed || _activeConfig == null) return false;

		// An info modal: Escape closes it, exactly as before.
		if (_activeConfig.ShowCancelButton)
		{
			OnExitButtonPressed();
			return true;
		}
		// Any prompt: Escape means "get this out of my way", never an answer. Since no prompt carries a
		// Cancel button any more this is the only branch they take — so Escape can no longer silently
		// decline an optional discard the way it used to.
		if (CanPark)
		{
			Park();
			return true;
		}
		return false;
	}

	// ── Item rendering ───────────────────────────────────────────────────────
	private void HandlePresentationItems(List<PresentationItem> presentationItems, bool darkInitially)
	{
		const int maxColumns = 7;
		if (presentationItems == null || presentationItems.Count == 0) return;

		PresentationItems = presentationItems;

		foreach (PresentationItem item in presentationItems)
		{
			Control control = item.InitializeControl();
			GridCardContainer.AddChild(control);
			PresentationItemControls.Add(control);
			item.LoadControl();
			LetScrollThrough(control);
			item.ItemClicked += HandleItemClick;

			if (darkInitially)
				control.Modulate = new Color(0.5f, 0.5f, 0.5f);
		}

		// The grid never scrolls sideways, so a row of cards above 100% Pop-up Card Size is cut to what
		// fits across the screen inside the frame (the 32px content margins, plus the scrollbar). The card
		// area is at most one and a half full-size cards tall, so bigger cards scroll rather than grow the modal.
		const float frameWidth = 90f;
		float maxCardAreaHeight = PresentationItemCard.FullCardSize.Y * 1.5f;
		Vector2 itemSize = PresentationItemControls[0].Size;
		Vector2 screen = GetViewportRect().Size;
		float separation = GridCardContainer.GetThemeConstant("h_separation");
		int fitColumns = (int)((screen.X - frameWidth + separation) / (itemSize.X + separation));
		int columnLimit = Math.Clamp(fitColumns, 1, maxColumns);
		int rows = (int)Math.Ceiling((double)presentationItems.Count / columnLimit);
		// Spread the items evenly over the rows they need: 7 cards where 5 fit go 4 and 3, not 5 and 2.
		GridCardContainer.Columns = (int)Math.Ceiling((double)presentationItems.Count / rows);

		CardScrollContainer.CustomMinimumSize =
			new Vector2(0, Mathf.Min(itemSize.Y * Mathf.Clamp(rows, 1, 2.1f), maxCardAreaHeight));
		CardScrollContainer.ScrollVertical = 0;
		CardScrollContainer.ScrollDeadzone = TapDrift;
	}

	/// <summary>How far a finger may move and still tap a card rather than scroll the cards.</summary>
	private const int TapDrift = 24;

	/// <summary>
	/// Lets a press on an item reach the scroll container as well. An item that keeps the press for itself cannot be
	/// scrolled by finger; the wheel gets through either way. Once a scroll starts, the engine drops the item's press.
	/// </summary>
	private static void LetScrollThrough(Control control)
	{
		if (control.MouseFilter == MouseFilterEnum.Stop) control.MouseFilter = MouseFilterEnum.Pass;
		foreach (Control child in control.GetChildren().OfType<Control>()) LetScrollThrough(child);
	}

	// ── Click handling ───────────────────────────────────────────────────────
	private void HandleItemClick(int identifier)
	{
		if (_activeConfig == null || _closed) return;

		switch (_activeConfig.Mode)
		{
			case ModalSelectionMode.Display:
				break;

			case ModalSelectionMode.MultiSelect:
				if (_selectedItems.Contains(identifier))
				{
					_selectedItems.Remove(identifier);
					UpdateItemVisual(identifier, false);
				}
				else if (_activeConfig.MaxSelections < 0 || _selectedItems.Count < _activeConfig.MaxSelections)
				{
					_selectedItems.Add(identifier);
					UpdateItemVisual(identifier, true);
				}
				UpdateConfirmButton();
				break;

			case ModalSelectionMode.Reorder:
				if (_orderedItems.Contains(identifier))
					_orderedItems.Remove(identifier);
				else
					_orderedItems.Add(identifier);
				RefreshOrderBadges();
				UpdateConfirmButton();
				break;
		}
	}

	// ── Visual helpers ───────────────────────────────────────────────────────
	private void UpdateItemVisual(int identifier, bool selected)
	{
		PresentationItem item = PresentationItems.Find(p => p.Identifier == identifier);
		if (item?.Control != null)
			item.Control.Modulate = selected ? new Color(1, 1, 1) : new Color(0.5f, 0.5f, 0.5f);
	}

	private void RefreshOrderBadges()
	{
		foreach (PresentationItem item in PresentationItems)
		{
			int pos = _orderedItems.IndexOf(item.Identifier);
			if (pos >= 0)
			{
				item.UpdateOrderBadge(pos + 1);
				item.Control.Modulate = new Color(1, 1, 1);
			}
			else
			{
				item.UpdateOrderBadge(null);
				item.Control.Modulate = new Color(0.5f, 0.5f, 0.5f);
			}
		}
	}

	private void UpdateConfirmButton()
	{
		if (ConfirmButton == null || _activeConfig == null) return;
		int count = _activeConfig.Mode == ModalSelectionMode.Reorder ? _orderedItems.Count : _selectedItems.Count;
		ConfirmButton.Disabled = count < _activeConfig.MinSelections;
		ConfirmButton.Text = count == 0 && _activeConfig.EmptyApplyLabel != null
			? _activeConfig.EmptyApplyLabel.ToUpperInvariant()
			: _activeConfig.MinSelections > 0
			? $"{Tr(_activeConfig.ApplyLabel).ToUpperInvariant()} ({count}/{_activeConfig.MinSelections})"
			: $"{Tr(_activeConfig.ApplyLabel).ToUpperInvariant()} ({count})";
	}

	// ── Button handlers ──────────────────────────────────────────────────────
	private void OnConfirmButtonPressed()
	{
		List<int> result = _activeConfig?.Mode == ModalSelectionMode.Reorder
			? new List<int>(_orderedItems)
			: new List<int>(_selectedItems);
		Close(new ModalResult(result));
	}

	private void OnExitButtonPressed() => Close(ModalResult.Cancelled);

	private void OnParkButtonPressed() => Park();

	// ── Resolution ───────────────────────────────────────────────────────────

	/// <summary>
	/// Close this modal as though the player dismissed it, releasing whatever awaits it. Used when
	/// re-opening the same modal toggles it shut, by the host's <see cref="ModalStack.CancelAll"/>, and
	/// so by error recovery.
	///
	/// Every caller awaits the task from <see cref="Prepare"/>, so completing <c>_tcs</c> is sufficient —
	/// the signal emits this once needed went away with the legacy wrappers. Correct for a parked
	/// instance too: the guard this replaced tested <c>Visible</c> and so would have skipped one.
	/// </summary>
	public void Dismiss()
	{
		if (_closed) return;
		Close(ModalResult.Cancelled);
	}

	/// <summary>
	/// Close this to free room for a higher-priority modal. Hidden at once rather than faded out, because
	/// a container still reserves space for a visible child: left fading, this would keep occupying the
	/// width it was closed to give away, and the row would overlap for the length of the fade.
	/// </summary>
	internal void DismissForSpace()
	{
		if (_closed) return;
		_activeTween?.Kill();
		Visible = false;
		_placed = false;
		Dismiss();
	}

	/// <param name="dock">Timed out on its own: hand it to <see cref="RevealDock"/> if it asked to dock.</param>
	private void Close(ModalResult result, bool dock = false)
	{
		if (_closed) return;
		_closed = true;

		// No need to stop input explicitly: HandleItemClick and every button handler bail on _closed.

		// Out of the stack *before* resolving: the handler this releases may open the next modal, and it
		// must not see an instance that has already answered still competing for space. The node itself
		// lives on through the fade, so the row does not reflow mid-animation.
		Host?.OnModalResolved(this);

		_tcs?.TrySetResult(result);

		// Docked rather than faded: the dock reparents it out of the row, which frees the slot at once.
		if (dock && _activeConfig?.Dock == true && Visible && IsInsideTree() && RevealDock.CanAccept)
		{
			_activeTween?.Kill();
			IsFadingOut = false;
			RevealDock.Current.Accept(this);
			return;
		}

		// Freed on the way out rather than at once, so an answered modal still fades like it always did.
		// Only a modal that is actually on screen holds a slot worth waiting for; one closed while hidden
		// (overflow, parked, never placed) must not stall the modal opening behind it.
		if (IsInsideTree())
		{
			IsFadingOut = Visible;
			FadeOut(() =>
			{
				// Hidden and cleared here rather than left to the free, which only lands at the end of the
				// frame: a hidden child claims no width, so a relayout in that gap already sees the slot
				// given up. Invisible either way — the fade just took the alpha to zero.
				Visible = false;
				IsFadingOut = false;
				QueueFree();
			});
		}
		else
		{
			QueueFree();
		}
	}

	/// <summary>
	/// <see cref="PresentationItem"/> extends <c>GodotObject</c> rather than <c>Node</c>, so freeing
	/// this node does not free them and they leaked. Done at predelete rather than in
	/// <see cref="Close"/> so the items outlive a click queued in the same frame.
	///
	/// Safe to own them: <see cref="HandlePresentationItems"/> takes the caller's list, and every
	/// producer (<c>PresentationItemCard.FromCardIds</c>, <c>PresentationItem.ForFactions</c>,
	/// <c>PresentationItemBulletin.Single</c>) allocates fresh items per call.
	/// </summary>
	public override void _Notification(int what)
	{
		if (what != NotificationPredelete) return;

		foreach (PresentationItem item in PresentationItems)
		{
			if (IsInstanceValid(item)) item.Free();
		}
		PresentationItems.Clear();
		PresentationItemControls.Clear();
	}
}
