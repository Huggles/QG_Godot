using Godot;
using System.Collections.Generic;

/// <summary>
/// Where every played, activated or used card goes once it is finished with: a column at the top right,
/// beside the history strip. A new card joins at the bottom, and each leaves to the right, off the
/// screen, after <see cref="StayMilliseconds"/>. Created by <see cref="TriggerContextDisplay"/>, under its own cards.
/// </summary>
public partial class FinishedCardQueue : Control
{
	private const int StayMilliseconds = 5000;

	/// <summary>As many as fit whole under each other; one more and the oldest leaves early, since cards never overlap.</summary>
	private const int MaxCards = 3;

	/// <summary>Just under the input timer, on either layout.</summary>
	private const float Top = 90f;
	private const float Gap = 8f;
	private const float DesktopWidth = 190f;
	private const float PhoneWidth = 210f;
	/// <summary>The desktop strip is 48 wide; this keeps clear of it.</summary>
	private const float DesktopRightInset = 56f;

	private sealed class Entry
	{
		public CardScene Card;
		public double Remaining;
		public Tween Tween;
	}

	/// <summary>Oldest first, which is also top to bottom.</summary>
	private readonly List<Entry> _entries = new();

	/// <summary>
	/// Seconds until the last card sent off is gone, and until the others have moved up after it. They wait for the
	/// first and a card on its way in waits for the second, or they would cross each other.
	/// </summary>
	private double _leaving, _settling;

	/// <summary>The local column. Null on headless and between games.</summary>
	private static FinishedCardQueue _current;

	private static float CardWidth => PhoneLayout.IsActive ? PhoneWidth : DesktopWidth;
	private static float CardHeight => CardWidth * CardScene.DEFAULT_SIZE.Y / CardScene.DEFAULT_SIZE.X;
	private static float RightInset => PhoneLayout.IsActive ? PhoneLayout.HistoryInset : DesktopRightInset;

	/// <summary>The right inset for anything that has to stand clear of the column.</summary>
	public static float ReservedInset => RightInset + CardWidth + 2 * Gap;

	/// <summary>Whether the column now reaches down to this height, so that what stands there has to move aside.</summary>
	public static bool Reaches(float y) => _current is { _entries.Count: > 0 } queue
		&& Top + queue._entries.Count * (CardHeight + Gap) > y;

	public override void _Ready()
	{
		SetAnchorsPreset(LayoutPreset.FullRect);
		MouseFilter = MouseFilterEnum.Ignore;
		Resized += Arrange;
		_current = this;
	}

	public override void _ExitTree()
	{
		if (_current == this) _current = null;
	}

	/// <summary>Take a finished card over from where it is drawn now. Does nothing while pacing is skipped.</summary>
	public void Add(int cardId, Rect2 from, float alpha = 1f)
	{
		if (GameSettings.ShowHideSeconds <= 0) return;

		CardScene card = CardScene.CardScenePackedPath.Instantiate<CardScene>();
		AddChild(card);
		card.SetAnchorsPreset(LayoutPreset.TopLeft);
		card.PivotOffset = Vector2.Zero;
		card.SetClickable(false);
		card.SetMousePassthrough(true);
		// Kept at the size it comes from and scaled down, so its text never renders upscaled.
		card.Size = from.Size;
		card.GlobalPosition = from.Position;
		card.ShowCard(cardId);
		card.Modulate = new Color(1, 1, 1, alpha);

		if (_entries.Count == MaxCards)
		{
			SlideOff(_entries[0]);
			_entries.RemoveAt(0);
		}
		_entries.Add(new Entry
		{
			Card = card,
			Remaining = double.MaxValue,
		});
		Arrange();
	}

	public override void _Process(double delta)
	{
		_leaving = Mathf.Max(0, _leaving - delta);
		_settling = Mathf.Max(0, _settling - delta);
		bool changed = false;
		for (int i = _entries.Count - 1; i >= 0; i--)
		{
			Entry entry = _entries[i];
			entry.Remaining -= delta;
			if (entry.Remaining > 0) continue;
			_entries.RemoveAt(i);
			SlideOff(entry);
			changed = true;
		}
		if (changed) Arrange();
	}

	/// <summary>Moves every card to its place, one whole card under the other.</summary>
	private void Arrange()
	{
		if (_entries.Count == 0) return;
		Vector2 screen = GetViewportRect().Size;
		float width = CardWidth;
		double seconds = GameSettings.ShowHideSeconds;
		double stay = GameSettings.GetFixedDurationSeconds(StayMilliseconds);
		for (int i = 0; i < _entries.Count; i++)
		{
			Entry entry = _entries[i];
			CardScene card = entry.Card;
			bool comingIn = entry.Remaining > stay;
			double wait = comingIn ? _settling : _leaving;
			// A card comes in to its height first and only then sideways, clear of the corner of the card above it.
			double across = comingIn ? wait + seconds : wait;
			// Its time starts once it is in place.
			if (comingIn) entry.Remaining = across + seconds + stay;

			entry.Tween?.Kill();
			entry.Tween = card.CreateTween().SetParallel()
				.SetTrans(Tween.TransitionType.Cubic).SetEase(Tween.EaseType.InOut);
			entry.Tween.TweenProperty(card, "global_position:y", Top + i * (CardHeight + Gap), seconds).SetDelay(wait);
			entry.Tween.TweenProperty(card, "global_position:x", screen.X - RightInset - width, seconds).SetDelay(across);
			entry.Tween.TweenProperty(card, "scale", Vector2.One * (width / card.Size.X), seconds).SetDelay(wait);
			entry.Tween.TweenProperty(card, "modulate:a", 1f, seconds);
		}
	}

	/// <summary>Out to the right, behind the history strip.</summary>
	private void SlideOff(Entry entry)
	{
		entry.Tween?.Kill();
		_leaving = GameSettings.ShowHideSeconds;
		_settling = _leaving * 2;
		CardScene card = entry.Card;
		Tween tween = card.CreateTween();
		tween.TweenProperty(card, "global_position:x", GetViewportRect().Size.X, GameSettings.ShowHideSeconds)
			.SetTrans(Tween.TransitionType.Cubic).SetEase(Tween.EaseType.In);
		tween.TweenCallback(Callable.From(card.QueueFree));
	}
}
