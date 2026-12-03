using Godot;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// Every faction row's running total on one chart, a flag button per faction to pick whose line is
/// highlighted, and that faction's breakdown by round. Shared by <see cref="ScoreHistoryDialog"/> and the victory screen.
/// </summary>
public partial class ScoreOverview : VBoxContainer
{
	[Export] public float ChartHeight = 240f;
	[Export] public float BreakdownHeight = 220f;

	private ScoreChart Chart => GetNode<ScoreChart>("%Chart");
	private HBoxContainer FactionButtons => GetNode<HBoxContainer>("%FactionButtons");
	private RichTextLabel Breakdown => GetNode<RichTextLabel>("%Breakdown");

	private Faction _selected = Faction.NONE;
	private readonly ButtonGroup _group = new();

	public override void _Ready()
	{
		Chart.CustomMinimumSize = Chart.CustomMinimumSize with { Y = ChartHeight };
		GetNode<Control>("%Scroll").CustomMinimumSize = new Vector2(0, BreakdownHeight);
		foreach (Faction faction in StaticGameData.PlayableFactions)
			FactionButtons.AddChild(MakeFactionButton(faction));
		if (_selected != Faction.NONE) Select(_selected);
	}

	/// <summary>Highlights <paramref name="faction"/>'s line and shows its breakdown; safe to call before the node is ready.</summary>
	public void Select(Faction faction)
	{
		_selected = faction;
		if (!IsNodeReady()) return;
		foreach (Button button in FactionButtons.GetChildren().OfType<Button>())
		{
			bool on = (Faction)(int)button.GetMeta("faction") == faction;
			button.SetPressedNoSignal(on);
			button.GetNode<Panel>("Rim").Visible = on;
		}
		Chart.Show(faction);
		Breakdown.Text = BreakdownText(faction);
	}

	/// <summary>A flag-backed toggle showing the row's total; pressing it highlights that faction.</summary>
	private Button MakeFactionButton(Faction faction)
	{
		FactionData data = StaticGameData.FactionDataMap[faction];
		Button button = new()
		{
			ToggleMode = true,
			ButtonGroup = _group,
			FocusMode = FocusModeEnum.None,
			CustomMinimumSize = new Vector2(104, 62),
			SizeFlagsHorizontal = SizeFlags.ExpandFill,
			Text = VPHistory.CombinedScore(faction).ToString(),
			TooltipText = GameTerms.FactionName(faction),
			ButtonPressed = faction == _selected,
		};
		button.SetMeta("faction", (int)faction);
		button.AddThemeFontSizeOverride("font_size", 28);
		button.AddThemeColorOverride("font_color", Colors.White);
		button.AddThemeColorOverride("font_hover_color", Colors.White);
		button.AddThemeColorOverride("font_pressed_color", Colors.White);
		button.AddThemeColorOverride("font_outline_color", Colors.Black);
		button.AddThemeConstantOverride("outline_size", 6);

		// The flag is the button face, dimmed unless selected; the selected one also gets a brass rim.
		foreach ((string state, float dim) in new[] { ("normal", 0.5f), ("hover", 0.8f), ("pressed", 1f), ("hover_pressed", 1f) })
			button.AddThemeStyleboxOverride(state, new StyleBoxTexture { Texture = data.FlagTexture, ModulateColor = new Color(dim, dim, dim) });
		button.AddThemeStyleboxOverride("focus", new StyleBoxEmpty());

		StyleBoxFlat rimStyle = new() { BgColor = Colors.Transparent, BorderColor = new Color(0.851f, 0.678f, 0.361f) };
		rimStyle.SetBorderWidthAll(3);
		Panel rim = new() { Name = "Rim", MouseFilter = MouseFilterEnum.Ignore, Visible = faction == _selected };
		rim.AddThemeStyleboxOverride("panel", rimStyle);
		rim.SetAnchorsPreset(LayoutPreset.FullRect);
		button.AddChild(rim);

		button.Toggled += on => { if (on) Select(faction); };
		return button;
	}

	/// <summary>The faction's points round by round, newest first, its minor factions' lines tagged with their name.</summary>
	private static string BreakdownText(Faction faction)
	{
		List<string> lines = new() { string.Format(TranslationServer.Translate("HUD_SCORE_FACTION_HEADER"), GameTerms.FactionName(faction), VPHistory.CombinedScore(faction)) };

		var rounds = VPHistory.Summaries(faction).GroupBy(s => s.Round).OrderByDescending(g => g.Key).ToList();
		if (rounds.Count == 0)
			lines.Add(TranslationServer.Translate("HUD_SCORE_NO_POINTS"));

		foreach (IGrouping<int, VPTurnSummary> round in rounds)
		{
			lines.Add("\n" + string.Format(TranslationServer.Translate("HUD_SCORE_ROUND_LINE"), round.Key, round.Sum(s => s.TotalScore).ToString("+#;-#;0")));
			foreach (VPTurnSummary summary in round)
			{
				string whose = summary.Faction == faction ? string.Empty : $" ({GameTerms.FactionName(summary.Faction)})";
				foreach (VPEntry entry in summary.victoryPointEntries)
					lines.Add($"   {entry.Description}{whose}");
			}
		}

		int start = VPHistory.StartingPoints(faction);
		if (start != 0) lines.Add("\n" + string.Format(TranslationServer.Translate("HUD_SCORE_START_LINE"), start));
		return string.Join("\n", lines);
	}
}
