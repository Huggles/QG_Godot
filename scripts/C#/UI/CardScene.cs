using Godot;
using System;
using System.Collections.Generic;
using System.Diagnostics;

public partial class CardScene : Control
{
	public static readonly PackedScene CardScenePackedPath = GD.Load<PackedScene>("res://scenes/cards/CardScene.tscn");
	public static Vector2 DEFAULT_SIZE = new Vector2(500, 700);
	public static Vector2 DEFAULT_TEXT_BLOCK_SIZE = new Vector2(500, 250);
	public float CalculatedScale => Size.Y / DEFAULT_SIZE.Y;

	public int CardId = -1;
	public CardState CardState => CardState.ForId(CardId);
	public FactionState FactionState => FactionState.ForEnum(CardState.Faction);

	private bool triggersEmphasis = true;

	/// <summary>
	/// How the card is drawn. Both non-Available states use the CardCaution shader: <c>Unavailable</c>
	/// in steady red with a darker veil ("cannot use this"); <c>Caution</c> in breathing amber — the card
	/// CAN be used, but every effect it offers is hollow on the current board (see
	/// <see cref="Tag.NeedsAttention"/>), so it stays clickable.
	/// </summary>
	public enum CardAvailability { Available, Caution, Unavailable }

	// Held rather than read back off the node: callers may set it before the ColorRect is in the tree,
	// and _Ready re-applies whatever was last asked for.
	private CardAvailability availability = CardAvailability.Available;

	private bool mousePassthrough = false;

	// Same holding pattern as availability above.
	private bool emphasized = false;

	/// <summary>The option this card stands for, and the face drawn for it; null for a real card. See <see cref="ShowOption"/>.</summary>
	private InputRequest.OptionCard option;
	private CardFace optionFace;

	private VBoxContainer textBackgroundContainerNode => GetNode<VBoxContainer>("%TextBackgroundBox");
	private VBoxContainer textContainerNode => GetNode<VBoxContainer>("%TextContainer");
	private VBoxContainer textInnerContainerNode => GetNode<VBoxContainer>("%TextInnerContainer");
	private RichTextLabel titleNode => GetNode<RichTextLabel>("%Title");
	private RichTextLabel textNode => GetNode<RichTextLabel>("%Text");
	private TextureRect cardTextureNode => GetNode<TextureRect>("%CardTexture");
	private TextureRect textBoxTexture => GetNode<TextureRect>("%TextBoxTexture");
	private Button cardButton => GetNode<Button>("%CardButton");
	private ColorRect activatableColorOverlay => GetNode<ColorRect>("ActivatableColorOverlay");
	private ColorRect emphasizeOverlay => GetNode<ColorRect>("EmphasizeOverlay");
	private ColorRect cautionOverlay => GetNode<ColorRect>("CautionOverlay");

	[Signal] public delegate void SelectedEventHandler(int cardId);

	public override void _Ready()
	{     
		cardButton.Pressed += CardButton_Pressed;
		cardButton.GuiInput += CardButton_GuiInput;
		cardButton.MouseEntered += CardButton_MouseEntered;
		cardButton.MouseExited += CardButton_MouseExited;

		SetAvailability(availability);
		SetEmphasized(emphasized);
	}

	/// <summary>Asked before a press reaches the card; true takes the press, so the card is not chosen. Works on an unclickable card too.</summary>
	public Func<bool> InterceptPress { get; set; }

	/// <summary>The frame of the last press <see cref="InterceptPress"/> took, or null when it left the press to the card.</summary>
	private ulong? takenPressFrame;

	private void CardButton_GuiInput(InputEvent e)
	{
		if (e is not (InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: true } or InputEventScreenTouch { Pressed: true })) return;

		// A touchscreen delivers one press twice in a frame, as a touch and as a mouse button.
		ulong frame = Engine.GetProcessFrames();
		if (takenPressFrame != frame) takenPressFrame = InterceptPress?.Invoke() == true ? frame : null;
		if (takenPressFrame != null) cardButton.AcceptEvent();
	}

	private void CardButton_Pressed()
	{
		if (takenPressFrame == null) Choose();
	}

	/// <summary>Chooses the card, as a click on it does.</summary>
	public void Choose()
	{
		// An option's CardId is -1, which would read as a pass.
		EmitSignal(SignalName.Selected, option?.OptionId ?? CardId);
	}
	// Both handlers are null-guarded on Current: a CardScene can now be rendered outside the hand
	// (a Bulletin in a modal or the trigger context), where FactionHandDisplay.Current may not exist.
	// MouseExited in particular ignored triggersEmphasis, so TriggersEmphasis(false) was not enough.
	private void CardButton_MouseEntered()
	{
		if (triggersEmphasis && option != null)
		{
			FactionHandDisplay.Current?.ShowFaceEmphasis(optionFace);
			CardTargetPreviewDisplay.ShowOption(option);
		}
		else if (triggersEmphasis)
		{
			FactionHandDisplay.Current?.ShowCardEmphasis(CardId);
			// Inside the triggersEmphasis guard on purpose: the CardScene copies rendered in the
			// trigger-context panel, the history popup and the presentation modals all clear that flag,
			// and none of them should be able to paint the board.
			CardTargetPreviewDisplay.Show(CardId);
		}

	}
	private void CardButton_MouseExited()
	{
		DebugUtilities.PrintPeerFinest($"Mouse exited card with ID: {CardId}");
		FactionHandDisplay.Current?.HideCardEmphasis();
		// Ownership-checked rather than unconditional: Godot can deliver this exit after the next
		// card's MouseEntered, and clearing then would blank a preview that has already moved on.
		// Unguarded by triggersEmphasis so a card that stops emphasising mid-hover still cleans up.
		if (option != null) CardTargetPreviewDisplay.ClearOption(option.OptionId);
		else CardTargetPreviewDisplay.Clear(CardId);
	}

	public void ShowCard(int cardId)
	{
		if (cardId > -1)
		{
			// ShowFace clears CardId, so assign after it — CardId is what the Selected signal carries.
			ShowFace(CardFace.ForCard(CardState.ForId(cardId)));
			CardId = cardId;
			return;
		}

		Visible = true;
		MouseFilter = mousePassthrough ? MouseFilterEnum.Ignore : MouseFilterEnum.Stop;
		CardId = cardId;
		titleNode.Text = "Card Not Found";
		textNode.Text = $"Card Id = {CardId}";
		SetClickable(false);
		RecalculateSizes();
	}

	/// <summary>Draws the card face up whoever owns it: the debug view of another faction's hand (PileDetailPopup).</summary>
	public void ShowCardRevealed(int cardId)
	{
		ShowFace(CardFace.Revealed(CardState.ForId(cardId)));
		CardId = cardId;
	}

	/// <summary>
	/// Render an arbitrary card front. The render primitive ShowCard is built on, and the way anything
	/// without a CardState — a Bulletin for an automatic step mutator — gets drawn as a card.
	/// CardId is cleared so a leftover id from a previous ShowCard cannot be emitted by Selected.
	/// </summary>
	public void ShowFace(CardFace face)
	{
		Visible = true;
		MouseFilter = mousePassthrough ? MouseFilterEnum.Ignore : MouseFilterEnum.Stop;
		CardId = -1;
		option = null;

		cardTextureNode.Texture = face.Front;
		if (!string.IsNullOrEmpty(face.Text))
		{
			textContainerNode.Visible = true;
			textBackgroundContainerNode.Visible = true;
			titleNode.Text = face.Title;
			textNode.Text = face.Text;
		}
		else
		{
			textContainerNode.Visible = false;
			textBackgroundContainerNode.Visible = false;
		}
		RecalculateSizes();
	}

	/// <summary>Render an option as a card: it has no CardState, so a click emits the option's id and hovering lights its own targets.</summary>
	public void ShowOption(InputRequest.OptionCard optionCard, CardFace face)
	{
		ShowFace(face);
		option = optionCard;
		optionFace = face;
	}

	/// <summary>
	/// Rescale with every resize, so a card is drawn right at whatever size its container gives it —
	/// ShowCard often runs before layout, while Size is still the scene's default 500x700.
	/// </summary>
	public override void _Notification(int what)
	{
		if (what == NotificationResized && IsNodeReady()) RecalculateSizes();
	}

	public void RecalculateSizes()
	{
		textInnerContainerNode.CustomMinimumSize = new Vector2(Size.X, DEFAULT_TEXT_BLOCK_SIZE.Y * CalculatedScale);
		textBoxTexture.CustomMinimumSize = new Vector2(Size.X, DEFAULT_TEXT_BLOCK_SIZE.Y * CalculatedScale);
		titleNode.AddThemeFontSizeOverride("normal_font_size", (int)(30f * CalculatedScale));
		textNode.AddThemeFontSizeOverride("normal_font_size", (int)(20f * CalculatedScale));
		// Inset the text from the card edges, scaled like the fonts; the boxes are reused across resizes.
		titlePadding ??= new StyleBoxEmpty();
		textPadding ??= new StyleBoxEmpty();
		SetPadding(titlePadding, TEXT_PADDING_SIDE, TEXT_PADDING_EDGE, 0);
		SetPadding(textPadding, TEXT_PADDING_SIDE, 0, TEXT_PADDING_EDGE);
		titleNode.AddThemeStyleboxOverride("normal", titlePadding);
		textNode.AddThemeStyleboxOverride("normal", textPadding);
	}

	private const float TEXT_PADDING_SIDE = 16f;
	private const float TEXT_PADDING_EDGE = 8f;
	private StyleBoxEmpty titlePadding;
	private StyleBoxEmpty textPadding;

	private void SetPadding(StyleBoxEmpty box, float side, float top, float bottom)
	{
		box.ContentMarginLeft = box.ContentMarginRight = side * CalculatedScale;
		box.ContentMarginTop = top * CalculatedScale;
		box.ContentMarginBottom = bottom * CalculatedScale;
	}

	public bool IsClickable => !cardButton.Disabled;

	public void SetClickable(bool clickable)
	{
		cardButton.Disabled = !clickable;
	}
	public void SetAvailability(CardAvailability cardAvailability)
	{
		availability = cardAvailability;
		if (activatableColorOverlay != null) activatableColorOverlay.Visible = cardAvailability == CardAvailability.Unavailable;
		if (cautionOverlay != null) cautionOverlay.Visible = cardAvailability == CardAvailability.Caution;
	}

	/// <summary>
	/// The two-state form, kept for the callers that only ever clear the scrim (a card shown in a modal,
	/// the history popup, the "Reacting to:" panel). The hand uses <see cref="SetAvailability"/>.
	/// </summary>
	public void SetActivatable(bool activatable)
	{
		SetAvailability(activatable ? CardAvailability.Available : CardAvailability.Unavailable);
	}
	/// <summary>
	/// Nothing to do with <see cref="SetEmphasized"/> despite the shared word: this is about whether
	/// hovering the card drives the hand's enlarged preview and the board target overlay.
	/// </summary>
	public void TriggersEmphasis(bool triggersEmphasis)
	{
		this.triggersEmphasis = triggersEmphasis;
	}

	/// <summary>The folded corner for a card drawn this round or last. Only the hand fan sets it.</summary>
	public void SetRecentlyDrawn(bool recentlyDrawn) => GetNode<Control>("%RecentlyDrawnFold").Visible = recentlyDrawn;

	public bool IsEmphasized => emphasized;

	/// <summary>
	/// The "look at this card" cue: a foil reflection sweeps across the face every few seconds. Off by
	/// default, and independent of the availability scrim, so an emphasised card can still be greyed out.
	///
	/// The sweep runs off the shader's own clock, which every card shares — so cards emphasised together
	/// gleam together, and one turned on mid-cycle joins the sweep wherever it already is rather than
	/// starting a pass of its own. See CardReflection.gdshader for why that clock cannot be reset.
	///
	/// Not to be confused with <see cref="TriggersEmphasis"/>.
	/// </summary>
	public void SetEmphasized(bool emphasized)
	{
		this.emphasized = emphasized;
		if (emphasizeOverlay != null)
		{
			emphasizeOverlay.Visible = emphasized;
		}
	}

	/// <summary>
	/// Make the whole card mouse-transparent, for a card that is pure decoration — the game history
	/// hover popup floats over the 3D board and must not eat clicks meant for it.
	///
	/// Sticky rather than one-shot because ShowCard/ShowFace re-assign MouseFilter on every render,
	/// so a single assignment from outside would be undone by the next ShowCard. Covers %CardButton
	/// too: a *disabled* Button still consumes mouse events, because MOUSE_FILTER_STOP stops
	/// propagation whether or not the control acts on the event.
	/// </summary>
	public void SetMousePassthrough(bool passthrough)
	{
		mousePassthrough = passthrough;
		MouseFilter = passthrough ? MouseFilterEnum.Ignore : MouseFilterEnum.Stop;
		// Every descendant, not just the button: the inner Panel and the text labels stop clicks too.
		SetDescendantPassthrough(this, passthrough);
	}

	private readonly Dictionary<Control, MouseFilterEnum> filtersBeforePassthrough = new();

	private void SetDescendantPassthrough(Node parent, bool passthrough)
	{
		foreach (Node child in parent.GetChildren())
		{
			if (child is Control control)
			{
				if (passthrough)
				{
					filtersBeforePassthrough.TryAdd(control, control.MouseFilter);
					control.MouseFilter = MouseFilterEnum.Ignore;
				}
				else if (filtersBeforePassthrough.Remove(control, out MouseFilterEnum original))
					control.MouseFilter = original;
			}
			SetDescendantPassthrough(child, passthrough);
		}
	}
}
