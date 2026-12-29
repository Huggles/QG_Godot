using Godot;
using System;
using System.Collections.Generic;

/// <summary>
/// Picking a target on the board. With a mouse a press picks at once, as it always has. On the phone
/// layout a finger covers half a country, so the press has to be held for <see cref="HoldSeconds"/>
/// while a brass ring fills beside it; lifting or sliding away picks nothing.
///
/// Sits between the click and the CountryClicked / UnitClicked signals, so the selection handlers and
/// the request behind them never know the difference.
/// </summary>
public static partial class HoldToTarget
{
	public const double HoldSeconds = 1.0;

	/// <summary>How far the finger may drift, in canvas units, before the hold is taken as a slide.</summary>
	public const float DriftAllowed = 48f;

	private static Layer _layer;

	/// <param name="pick">Emits the pick.</param>
	/// <param name="stillOffered">Whether the target can still be picked; the prompt can close during the hold.</param>
	/// <param name="at">Where the finger is, for a caller that sees the press before the ring does.</param>
	public static void Press(Action pick, Func<bool> stillOffered, Vector2? at = null)
	{
		if (!PhoneLayout.IsActive || !GodotObject.IsInstanceValid(_layer)) pick();
		else _layer.Ring.Begin(pick, stillOffered, at);
	}

	/// <summary>Draws the ring above the HUD, the board and the faction intro. Owned by <see cref="PhoneLayout"/>.</summary>
	public partial class Layer : CanvasLayer
	{
		public HoldRing Ring { get; } = new() { MouseFilter = Control.MouseFilterEnum.Ignore };

		public override void _Ready()
		{
			Name = "HoldToTarget";
			Layer = 61; // over the faction intro too, which is skipped with it
			AddChild(Ring);
			_layer = this;
		}
	}

	public partial class HoldRing : Control
	{
		private const float Radius = 78f;
		private const float Thickness = 12f;
		/// <summary>From the finger to the ring's middle, so the finger does not cover it.</summary>
		private const float BesideFinger = 210f;
		private static readonly Color Brass = new(0.851f, 0.678f, 0.361f);
		private static readonly Color OliveGlass = new(0.047f, 0.051f, 0.039f, 0.74f);

		/// <summary>One press can land on a unit and the country under it; both get their say, in order.</summary>
		private readonly List<(Action Pick, Func<bool> StillOffered)> _targets = new();
		private Vector2 _at;
		/// <summary>Kept from the event, seen here before the board is: a touchscreen has no cursor to ask for.</summary>
		private Vector2 _pressedAt;
		private double _held;
		private ulong _startFrame;

		public override void _Ready() => SetProcess(false);

		public void Begin(Action pick, Func<bool> stillOffered, Vector2? at)
		{
			ulong frame = Engine.GetProcessFrames();
			if (_targets.Count == 0 || frame != _startFrame)
			{
				_targets.Clear();
				_at = at ?? _pressedAt;
				_held = 0;
				_startFrame = frame;
			}
			_targets.Add((pick, stillOffered));
			SetProcess(true);
			QueueRedraw();
		}

		private void Cancel()
		{
			_targets.Clear();
			SetProcess(false);
			QueueRedraw();
		}

		public override void _Input(InputEvent e)
		{
			if (e is InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: true } press) _pressedAt = press.Position;
			if (_targets.Count == 0) return;
			bool over = e switch
			{
				InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: false } => true,
				InputEventMouseMotion motion => motion.Position.DistanceTo(_at) > DriftAllowed,
				InputEventScreenTouch { Index: > 0, Pressed: true } => true,
				_ => false,
			};
			if (over) Cancel();
		}

		public override void _Process(double delta)
		{
			_targets.RemoveAll(target => !target.StillOffered());
			if (_targets.Count == 0 || !PhoneLayout.IsActive)
			{
				Cancel();
				return;
			}

			_held += delta;
			QueueRedraw();
			if (_held < HoldSeconds) return;

			var picked = _targets.ToArray();
			Cancel();
			foreach (var (pick, stillOffered) in picked)
				if (stillOffered()) pick();
		}

		/// <summary>Beside the finger, on the side with the most screen left, and whole on the screen.</summary>
		private Vector2 Center()
		{
			Vector2 screen = GetViewportRect().Size;
			float side = _at.X < screen.X / 2 ? BesideFinger : -BesideFinger;
			float edge = Radius + Thickness;
			return new Vector2(_at.X + side, Mathf.Clamp(_at.Y, edge, screen.Y - edge));
		}

		public override void _Draw()
		{
			if (_targets.Count == 0) return;
			float turn = Mathf.Tau * (float)Mathf.Min(_held / HoldSeconds, 1.0);
			Vector2 center = Center();
			DrawArc(center, Radius, 0, Mathf.Tau, 64, OliveGlass, Thickness + 6f, true);
			DrawArc(center, Radius, -Mathf.Pi / 2, -Mathf.Pi / 2 + turn, 64, Brass, Thickness, true);
		}
	}
}
