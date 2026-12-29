using Godot;
using System.Collections.Generic;

/// <summary>
/// Moves the HUD into its phone arrangement while <see cref="PhoneLayout"/> is on, and puts every
/// control back exactly where user_interface.tscn has it when it goes off. Nothing sits in a corner:
/// the scores flank the turn steps, and the toolbar and the skip buttons stand either side of the hand.
/// </summary>
public partial class PhoneHud : Node
{
	/// <summary>Everything a thumb has to hit is drawn this much larger.</summary>
	private const float TouchScale = 1.5f;

	/// <summary>Half the turn-step panel in FactionsContainer.tscn, plus a gap: where the scores start.</summary>
	private const float TurnPanelHalfWidth = 347f;

	private const float BottomGap = 16f;

	/// <summary>Where the flagpole starts, and the gap it keeps to the toolbar under it.</summary>
	private const float PoleTop = 110f;
	private const float PoleGap = 12f;

	/// <summary>How tall the flagpole can be on a screen <paramref name="screenHeight"/> high before it reaches the toolbar.</summary>
	public static float PoleRoom(float screenHeight) => screenHeight - ToolbarReserve - PoleGap - PoleTop;

	/// <summary>The height the toolbar takes at the bottom of the screen, the gap under it included. Zero on the desktop layout.</summary>
	public static float ToolbarReserve => PhoneLayout.IsActive ? PhoneLayout.BottomInset + BottomGap + 40 * TouchScale : 0f;

	private readonly record struct Placement(
		Vector4 Anchors, Vector4 Offsets, Vector2 Scale, Vector2 Pivot, Control.GrowDirection GrowHorizontal);

	private readonly Dictionary<Control, Placement> _authored = new();

	public override void _Ready()
	{
		PhoneLayout.Changed += Apply;
		Get("FactionHandDisplay").VisibilityChanged += PlacePrompt;
		// Deferred: the siblings below this node have not run their own _Ready yet.
		Callable.From(Apply).CallDeferred();
	}

	public override void _ExitTree()
	{
		PhoneLayout.Changed -= Apply;
	}

	private void Apply()
	{
		if (!IsInsideTree()) return;
		foreach (var (control, placement) in _authored)
			if (IsInstanceValid(control)) Restore(control, placement);
		if (PhoneLayout.IsActive) Arrange();
	}

	private void Arrange()
	{
		float side = PhoneLayout.SideInset;
		float beside = PhoneLayout.HistoryInset;
		float bottom = PhoneLayout.BottomInset + BottomGap;

		// Top, outwards from the turn steps: a score either side, then the players and the input timer.
		Place("FactionsContainer/AxisTotal", 0.5f, 0, -TurnPanelHalfWidth - 125, 8, 100, 60, 1.25f);
		Place("FactionsContainer/AlliesTotal", 0.5f, 0, TurnPanelHalfWidth, 8, 100, 60, 1.25f);
		Place("PlayersPanel", 0.5f, 0, -TurnPanelHalfWidth - 345, 8, 200, 40);
		Get("PlayersPanel").GrowHorizontal = Control.GrowDirection.Begin;
		Place("InputTimerDisplay/InputTimerPanel", 0.5f, 0, TurnPanelHalfWidth + 145, 8, 230, 70);
		PlacePrompt();

		// Sides: clear of the rounding and the camera cut-out.
		Control pole = Get("FactionsContainer/FactionsPole");
		// FactionsContainer.ApplyBannerScale owns its scale.
		Place(pole, 0, 0, side, PoleTop, 8, 400, pole.Scale.X);
		Control history = Get("GameHistoryList");
		Remember(history);
		history.OffsetLeft = -side - PhoneLayout.HistoryWidth;
		history.OffsetRight = -side;
		history.OffsetTop = GameHistoryList.PhoneMargin;
		history.OffsetBottom = -GameHistoryList.PhoneMargin;

		// The announced card stands beside the history strip, which is where it flies off to, and low enough
		// to cover open ocean rather than a country: a phone cannot pan the map out from under it.
		Place("TriggerContextDisplay/Control", 1, 0, -beside - 650, 470, 650, 550);

		// Bottom: the toolbar left of the hand, under the flags, the skip buttons right of it.
		Place("MiniMenu", 0, 1, side, -bottom - 40 * TouchScale, 40, 40, TouchScale);
		PlaceChat();
		Place("Control", 1, 1, -beside - 180 * TouchScale, -bottom - 250 * TouchScale, 180, 250, TouchScale);
		// Above the hand rather than behind it, since it is what brings a prompt back.
		Place("ShowActionButton", 1, 0.5f, -beside - 180 * TouchScale, -30 * TouchScale - 20, 180, 30, TouchScale);
	}

	private float _keyboardHeight;

	public override void _Process(double delta)
	{
		if (!PhoneLayout.IsActive) return;
		float height = KeyboardHeight(GetViewport());
		if (Mathf.IsEqualApprox(height, _keyboardHeight)) return;
		_keyboardHeight = height;
		PlaceChat();
	}

	/// <summary>The on-screen keyboard's height in canvas units; 0 when it is down, or there is none.</summary>
	public static float KeyboardHeight(Viewport viewport)
	{
		if (!DisplayServer.HasFeature(DisplayServer.Feature.VirtualKeyboard)) return 0f;
		return DisplayServer.VirtualKeyboardGetHeight() * viewport.GetVisibleRect().Size.Y / DisplayServer.WindowGetSize().Y;
	}

	/// <summary>Over the toolbar, whose chat button opens it, or over the keyboard while that is up.</summary>
	private void PlaceChat()
	{
		// ChatBox frees itself when this is not the local player's HUD.
		if (GetNodeOrNull<Control>("../ChatBox") is not { } chat) return;
		const float width = 400f, height = 250f;
		float below = Mathf.Max(PhoneLayout.BottomInset + BottomGap + 40 * TouchScale, _keyboardHeight) + 10;
		Place(chat, 0, 1, PhoneLayout.SideInset, -below - height * TouchScale, width, height, TouchScale);
	}

	/// <summary>
	/// Above the map while a hand is up, so the cards are clear; under it otherwise, because a prompt with
	/// no hand is one about the map, and the bar would lie over a country the player has to hold.
	/// </summary>
	private void PlacePrompt()
	{
		if (!PhoneLayout.IsActive || !IsInsideTree()) return;
		float x = -250.5f * TouchScale;
		if (Get("FactionHandDisplay").Visible) Place("PlayerAction/MenuPanel", 0.5f, 0, x, 92, 501, 56, TouchScale);
		else Place("PlayerAction/MenuPanel", 0.5f, 1, x, -PhoneLayout.BottomInset - 8 - 40 * TouchScale, 501, 40, TouchScale);
	}

	private Control Get(string path) => GetNode<Control>($"../{path}");

	private void Place(string path, float anchorX, float anchorY, float x, float y, float width, float height, float scale = 1f)
		=> Place(Get(path), anchorX, anchorY, x, y, width, height, scale);

	/// <summary>Puts the control's top-left corner at an offset from one anchor point; the size is before scaling.</summary>
	private void Place(Control control, float anchorX, float anchorY, float x, float y, float width, float height, float scale)
	{
		Remember(control);
		control.PivotOffset = Vector2.Zero;
		control.Scale = Vector2.One * scale;
		SetAnchors(control, new Vector4(anchorX, anchorY, anchorX, anchorY));
		SetOffsets(control, new Vector4(x, y, x + width, y + height));
	}

	private void Remember(Control control)
	{
		_authored.TryAdd(control, new Placement(
			new Vector4(control.AnchorLeft, control.AnchorTop, control.AnchorRight, control.AnchorBottom),
			new Vector4(control.OffsetLeft, control.OffsetTop, control.OffsetRight, control.OffsetBottom),
			control.Scale, control.PivotOffset, control.GrowHorizontal));
	}

	private void Restore(Control control, Placement placement)
	{
		control.GrowHorizontal = placement.GrowHorizontal;
		control.PivotOffset = placement.Pivot;
		// FactionsContainer.ApplyBannerScale owns the pole's scale.
		if (control.Name != "FactionsPole") control.Scale = placement.Scale;
		SetAnchors(control, placement.Anchors);
		SetOffsets(control, placement.Offsets);
	}

	/// <summary>Pushes the opposite side along, or the engine clamps the first anchor to the one not set yet.</summary>
	private static void SetAnchors(Control control, Vector4 anchors)
	{
		control.SetAnchor(Side.Left, anchors.X, true, true);
		control.SetAnchor(Side.Top, anchors.Y, true, true);
		control.SetAnchor(Side.Right, anchors.Z, true, true);
		control.SetAnchor(Side.Bottom, anchors.W, true, true);
	}

	private static void SetOffsets(Control control, Vector4 offsets)
	{
		control.OffsetLeft = offsets.X;
		control.OffsetTop = offsets.Y;
		control.OffsetRight = offsets.Z;
		control.OffsetBottom = offsets.W;
	}
}
