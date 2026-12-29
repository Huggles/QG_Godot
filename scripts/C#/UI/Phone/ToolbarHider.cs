using Godot;
using System;

/// <summary>
/// Fades the toolbar to a faint outline on the phone once it has not been used for a while. This control
/// lies over the faded toolbar and takes the tap that brings it back, so no button can be pressed unseen.
/// Does nothing on the desktop layout.
/// </summary>
public partial class ToolbarHider : Control
{
	private const float SecondsShown = 4f;
	private const float HiddenAlpha = 0.2f;
	private const float FadeSeconds = 0.2f;

	private readonly Control _toolbar;
	private readonly Func<bool> _inUse;
	private float _secondsLeft = SecondsShown;
	private Tween _fade;

	/// <summary>For the engine, which needs a constructor without arguments.</summary>
	public ToolbarHider() { }

	/// <param name="toolbar">A sibling, which this has to come after to lie over it.</param>
	/// <param name="inUse">True while something the toolbar opened is still up, which keeps the toolbar there to close it.</param>
	public ToolbarHider(Control toolbar, Func<bool> inUse)
	{
		Name = nameof(ToolbarHider);
		_toolbar = toolbar;
		_inUse = inUse;
		// Visible is what says the toolbar is hidden.
		Visible = false;
	}

	public override void _Ready() => PhoneLayout.Changed += Wake;

	public override void _ExitTree() => PhoneLayout.Changed -= Wake;

	public override void _Process(double delta)
	{
		if (!PhoneLayout.IsActive) return;
		if (_inUse())
		{
			if (Visible) Wake();
			_secondsLeft = SecondsShown;
			return;
		}
		if (Visible) return;
		_secondsLeft -= (float)delta;
		if (_secondsLeft > 0f) return;

		Position = _toolbar.Position;
		Size = _toolbar.Size;
		Visible = true;
		FadeTo(HiddenAlpha);
	}

	/// <summary>Any press on the shown toolbar starts its time again.</summary>
	public override void _Input(InputEvent @event)
	{
		if (@event is InputEventMouseButton { Pressed: true } press && _toolbar.GetGlobalRect().HasPoint(press.Position))
			_secondsLeft = SecondsShown;
	}

	/// <summary>On the release, so the same tap cannot reach a button.</summary>
	public override void _GuiInput(InputEvent @event)
	{
		if (@event is not InputEventMouseButton { ButtonIndex: MouseButton.Left } click) return;
		AcceptEvent();
		if (!click.Pressed) Wake();
	}

	private void Wake()
	{
		_secondsLeft = SecondsShown;
		Visible = false;
		FadeTo(1f);
	}

	private void FadeTo(float alpha)
	{
		_fade?.Kill();
		_fade = CreateTween();
		_fade.TweenProperty(_toolbar, "modulate:a", alpha, FadeSeconds);
	}
}
