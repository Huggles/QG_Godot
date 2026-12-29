using Godot;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// Moves the camera by touch on the phone layout: one finger pans the board, two pinch to zoom and pan
/// at once. The board point under the fingers stays under them. A press that starts on the HUD is not
/// the board's and moves nothing. In a phone-sized desktop window the mouse is the one finger.
///
/// Added by the local player's <see cref="InputManager"/>, which owns the camera and its limits.
/// </summary>
public partial class BoardTouch : Node
{
	private const int MouseFinger = 0;

	/// <summary>Where each finger that went down on the board is now, by touch index.</summary>
	private readonly SortedDictionary<int, Vector2> _fingers = new();
	private Vector2 _pressedAt;
	/// <summary>False while a single finger may still be holding a target rather than panning.</summary>
	private bool _moving;

	private InputManager Camera => GetParent<InputManager>();

	/// <summary>
	/// Seen before the board's own controls, which keep every press for themselves. Moves and lifts are
	/// followed anywhere, or a finger sliding over the HUD would stop or stick.
	/// </summary>
	public override void _Input(InputEvent e)
	{
		switch (e)
		{
			case InputEventScreenTouch { Pressed: true } touch: Press(touch.Index, touch.Position); break;
			case InputEventScreenTouch lift: Lift(lift.Index, lift.Position); break;
			case InputEventScreenDrag drag: Move(drag.Index, drag.Position); break;
			case InputEventMouseButton { ButtonIndex: MouseButton.Left } click when IsRealMouse(e):
				if (click.Pressed) Press(MouseFinger, click.Position);
				else Lift(MouseFinger, click.Position);
				break;
			case InputEventMouseMotion motion when IsRealMouse(e): Move(MouseFinger, motion.Position); break;
		}
	}

	/// <summary>Every touch is also sent as a mouse event, which must not count twice.</summary>
	private static bool IsRealMouse(InputEvent e) => e.Device != InputEvent.DeviceIdEmulation;

	private void Press(int finger, Vector2 at)
	{
		if (!PhoneLayout.IsActive) return;
		// The first finger is on the HUD, dragging a card perhaps: the board stays put.
		if (_fingers.Count == 0 && finger != MouseFinger) return;
		if (IsOnHud(GetTree().Root, at, false)) return;
		_fingers[finger] = at;
		_moving = _fingers.Count > 1;
		_pressedAt = at;
	}

	private void Move(int finger, Vector2 to)
	{
		if (!_fingers.ContainsKey(finger)) return;
		(Vector2 oldCentre, float oldSpread) = Grip();
		_fingers[finger] = to;
		if (!_moving)
		{
			// The same distance that ends a hold, so a press is always one or the other.
			_moving = to.DistanceTo(_pressedAt) > HoldToTarget.DriftAllowed;
			if (!_moving) return;
			// Only that distance is lost: a fast swipe can cover most of its way in this one step.
			oldCentre = _pressedAt.MoveToward(to, HoldToTarget.DriftAllowed);
		}
		if (!PhoneLayout.IsActive || Camera.CameraLocked) return;

		(Vector2 centre, float spread) = Grip();
		Camera.PanBoard(oldCentre, centre);
		if (oldSpread > 1f && spread > 1f) Camera.ZoomBoard(spread / oldSpread, centre);
	}

	/// <summary>The last stretch before a finger lifts comes with the lift alone.</summary>
	private void Lift(int finger, Vector2 at)
	{
		Move(finger, at);
		_fingers.Remove(finger);
	}

	/// <summary>The middle of the first two fingers and how far apart they are; 0 apart for a single one.</summary>
	private (Vector2 Centre, float Spread) Grip()
	{
		Vector2 first = _fingers.Values.First();
		if (_fingers.Count == 1) return (first, 0f);
		Vector2 second = _fingers.Values.ElementAt(1);
		return ((first + second) / 2f, first.DistanceTo(second));
	}

	/// <summary>Whether something on a canvas layer takes a press here. The board is on none, and other viewports have their own input.</summary>
	private static bool IsOnHud(Node node, Vector2 at, bool onLayer)
	{
		if (node is CanvasLayer layer)
		{
			if (!layer.Visible) return false;
			onLayer = true;
		}
		else if (node is CanvasItem { Visible: false }) return false;
		else if (onLayer && node is Control { MouseFilter: not Control.MouseFilterEnum.Ignore } control
			&& new Rect2(Vector2.Zero, control.Size).HasPoint(control.GetGlobalTransformWithCanvas().AffineInverse() * at)) return true;

		foreach (Node child in node.GetChildren())
			if (child is not Viewport && IsOnHud(child, at, onLayer)) return true;
		return false;
	}
}
