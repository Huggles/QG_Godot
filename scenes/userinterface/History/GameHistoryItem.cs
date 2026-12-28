using System.Collections.Generic;
using Godot;

/// <summary>
/// One entry in the game history strip, drawn as a compact faction badge: the faction's flag, the
/// entry's sequence number, and an icon for what happened. The detail — the summary text and the card
/// that triggered it — lives in <see cref="HistoryDetailPopup"/>, which this item opens on hover.
///
/// Badges rather than text rows so the strip can stay on screen permanently. The old rows were 200px
/// wide and had to fade themselves out after five seconds to give the board back, which meant the
/// history could not be read on demand at all.
/// </summary>
public partial class GameHistoryItem : Control
{
	private TextureRect Flag => GetNode<TextureRect>("%Flag");
	private Panel Tint => GetNode<Panel>("%Tint");
	private TextureRect Icon => GetNode<TextureRect>("%Icon");
	private Label Number => GetNode<Label>("%Number");

	/// <summary>Faction colour wash over the flag, low enough that the flag still reads through it.</summary>
	private const float TintAlpha = 0.35f;

	/// <summary>
	/// Fixed, not a GameSettings duration: DurationMedium is 2s on Slow speed, and a badge that takes
	/// two seconds to appear is not feedback.
	/// </summary>
	private const double AppearSeconds = 0.15;

	private GameHistoryEntry entry;
	private Tween appearTween;

	public static GameHistoryItem Create(GameHistoryEntry entry)
	{
		GameHistoryItem item = AssetRepository.GameHistoryItemScenePackaged.Instantiate<GameHistoryItem>();
		item.entry = entry;
		item.Paint();
		return item;
	}

	private void Paint()
	{
		// StaticGameData rather than FactionState.ForEnum: ForEnum dereferences MultiplayerSession and
		// returns null for a faction that is not in the current state. Same reasoning as
		// FactionDisplay.Label.
		FactionData data = StaticGameData.FactionDataMap.GetValueOrDefault(entry.Faction);

		// Always white on the scene's black outline, not FactionColorText: Japan's text colour is black,
		// which on a black outline read as a blob.
		Number.Text = entry.Sequence.ToString();

		// Faction.NONE and Faction.ALL have no row in FactionData.FactionFlags, so FlagTexture (a raw
		// indexer) would throw KeyNotFoundException. Not a corner case: ChangeRoundChangeEvent is
		// NONE, and so is anything else the turn structure does rather than a player.
		bool hasFactionFlag = data != null && FactionData.FactionFlags.ContainsKey(entry.Faction);

		// An override flag — the composite all-factions NextRoundFlag — replaces the faction flag and
		// takes the badge over completely: no icon on top and no colour wash, because the flag is the
		// picture and either would only muddy it.
		Texture2D overrideFlag = LoadTexture(entry.FlagPath);
		bool hasOverrideFlag = overrideFlag != null;

		Flag.Texture = hasOverrideFlag ? overrideFlag : (hasFactionFlag ? data.FlagTexture : null);
		Flag.Visible = Flag.Texture != null;

		Icon.Texture = hasOverrideFlag ? null : LoadTexture(entry.IconPath);

		Tint.SelfModulate =
			hasOverrideFlag ? Colors.Transparent
			: hasFactionFlag ? new Color(data.FactionColor, TintAlpha)
			: new Color(Colors.Gray, 0.85f);
	}

	/// <summary>
	/// GD.Load rather than a preloaded table: ResourceLoader caches, so the repeat cost is a dictionary
	/// hit, and keeping the load here means a headless run — which never builds a badge — never touches
	/// a texture.
	/// </summary>
	private static Texture2D LoadTexture(string path)
		=> string.IsNullOrEmpty(path) ? null : GD.Load<Texture2D>(path);

	/// <summary>The size game_history_item.tscn is drawn at.</summary>
	public static readonly Vector2 DefaultSize = new(40f, 30f);

	private LabelSettings authoredNumber;

	/// <summary>Resizes the badge, its number and the icon's inset together. The flag is cropped rather than squashed when the shape differs.</summary>
	public void FitTo(Vector2 size)
	{
		if (CustomMinimumSize == size) return;
		float scale = size.Y / DefaultSize.Y;
		CustomMinimumSize = size;

		Flag.StretchMode = size == DefaultSize ? TextureRect.StretchModeEnum.Scale : TextureRect.StretchModeEnum.KeepAspectCovered;
		Icon.OffsetLeft = 10f * scale;
		Icon.OffsetTop = 4f * scale;
		Icon.OffsetRight = -3f * scale;
		Icon.OffsetBottom = -4f * scale;

		// A copy: every badge shares the scene's LabelSettings.
		authoredNumber ??= Number.LabelSettings;
		LabelSettings number = (LabelSettings)authoredNumber.Duplicate();
		number.FontSize = Mathf.RoundToInt(authoredNumber.FontSize * scale);
		number.OutlineSize = Mathf.RoundToInt(authoredNumber.OutlineSize * scale);
		Number.LabelSettings = number;
		Number.OffsetRight = 14f * scale;
	}

	public override void _Ready()
	{
		base._Ready();

		MouseEntered += OnMouseEntered;
		MouseExited += OnMouseExited;

		Modulate = new Color(1, 1, 1, 0);
		appearTween = CreateTween();
		appearTween.TweenProperty(this, "modulate:a", 1.0, AppearSeconds);
	}

	public override void _ExitTree()
	{
		base._ExitTree();
		appearTween?.Kill();
		// Trimmed out of the window, or the whole UI torn down, while this badge owned the popup.
		// IsInstanceValid because a static handle to a freed Godot object throws on access rather
		// than reading as null.
		if (GodotObject.IsInstanceValid(HistoryDetailPopup.Current))
		{
			HistoryDetailPopup.Current.HideFor(this);
		}
	}

	private void OnMouseEntered()
	{
		if (PhoneLayout.IsActive) return;
		if (GodotObject.IsInstanceValid(HistoryDetailPopup.Current))
		{
			HistoryDetailPopup.Current.ShowFor(this, entry);
		}
	}

	/// <summary>A finger does not hover: on the phone a tap opens the detail, and the popup closes itself on the next tap.</summary>
	public override void _GuiInput(InputEvent e)
	{
		if (!PhoneLayout.IsActive || e is not InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: true }) return;
		if (GodotObject.IsInstanceValid(HistoryDetailPopup.Current)) HistoryDetailPopup.Current.ShowFor(this, entry);
		AcceptEvent();
	}

	private void OnMouseExited()
	{
		if (PhoneLayout.IsActive) return;
		if (GodotObject.IsInstanceValid(HistoryDetailPopup.Current))
		{
			HistoryDetailPopup.Current.HideFor(this);
		}
	}
}
