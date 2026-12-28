using Godot;
using System;
using System.Linq;

/// <summary>
/// Says whether the phone layout is on, and how far the HUD has to stay from the screen edges. On for
/// every mobile device, and for a desktop window that is physically as small as a phone, so it follows
/// a window resize. <c>phone_layout=true</c> / <c>phone_layout=false</c> on the command line forces it.
///
/// Purely local presentation: nothing here reaches the network, a bot or a CLI run.
/// </summary>
public partial class PhoneLayout : Node
{
	/// <summary>Shorter than this (in points, not pixels) and the desktop HUD is too small to use.</summary>
	private const float SmallWindowPoints = 440f;

	/// <summary>Kept free at the left and right edge even where the device reports no notch or rounding.</summary>
	private const float MinimumSideInset = 100f;

	/// <summary>How far past <see cref="SideInset"/> something at the very top or bottom starts, to clear a rounded corner.</summary>
	private const float CornerClearance = 130f;

	/// <summary>True while the phone layout is on.</summary>
	public static bool IsActive { get; private set; }

	/// <summary>Free space at the left and right edge, in canvas units. Zero on the desktop layout.</summary>
	public static float SideInset { get; private set; }

	/// <summary>Free space at the bottom edge (the home indicator), in canvas units. Zero on the desktop layout.</summary>
	public static float BottomInset { get; private set; }

	/// <summary>The side inset for anything that touches the top or bottom edge. Zero on the desktop layout.</summary>
	public static float CornerInset => IsActive ? SideInset + CornerClearance : 0f;

	/// <summary>How wide the history strip is on the phone.</summary>
	public const float HistoryWidth = 124f;

	/// <summary>The right inset for anything beside the history strip, which runs the full height there. Zero on the desktop layout.</summary>
	public static float HistoryInset => IsActive ? SideInset + HistoryWidth + 16f : 0f;

	/// <summary>The layout switched, or the insets moved. Unsubscribe in _ExitTree: this outlives every scene.</summary>
	public static event Action Changed;

	private static bool? _forced;

	public override void _Ready()
	{
		string argument = OS.GetCmdlineUserArgs().FirstOrDefault(arg => arg.StartsWith("phone_layout="));
		if (argument != null) _forced = argument == "phone_layout=true";
		if (GameContext.IsHeadless) return;

		AddChild(new HoldToTarget.Layer());
		GetTree().Root.SizeChanged += Refresh;
		Refresh();
	}

	private void Refresh()
	{
		bool active = _forced ?? (OS.HasFeature("mobile") || IsSmallWindow());
		(float side, float bottom) = active ? MeasureInsets() : (0f, 0f);
		if (active == IsActive && Mathf.IsEqualApprox(side, SideInset) && Mathf.IsEqualApprox(bottom, BottomInset)) return;

		IsActive = active;
		SideInset = side;
		BottomInset = bottom;
		Changed?.Invoke();
	}

	private static bool IsSmallWindow()
	{
		Vector2I window = DisplayServer.WindowGetSize();
		// Zero while minimised, which says nothing about the size it comes back at.
		if (window.X <= 0 || window.Y <= 0) return IsActive;
		return Mathf.Min(window.X, window.Y) / DisplayServer.ScreenGetScale() < SmallWindowPoints;
	}

	/// <summary>
	/// The device's safe area in canvas units. The larger of the left and right inset is used on both
	/// sides, so the HUD stays put when the phone is turned the other way round.
	/// </summary>
	private (float Side, float Bottom) MeasureInsets()
	{
		// On a desktop the safe area is the screen minus the taskbar, which is not about this window.
		if (!OS.HasFeature("mobile")) return (MinimumSideInset, 0f);

		Vector2I window = DisplayServer.WindowGetSize();
		if (window.Y <= 0) return (MinimumSideInset, 0f);
		Rect2I safe = DisplayServer.GetDisplaySafeArea();
		float toCanvas = GetTree().Root.GetVisibleRect().Size.Y / window.Y;
		float side = Mathf.Max(safe.Position.X, window.X - safe.End.X) * toCanvas;
		float bottom = (window.Y - safe.End.Y) * toCanvas;
		return (Mathf.Max(side, MinimumSideInset), Mathf.Max(bottom, 0f));
	}
}
