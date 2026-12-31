using System.Collections.Generic;
using System.Linq;
using Godot;

/// <summary>
/// The hover detail for a pile pill on a faction flag: the discard, status or response cards, drawn
/// as real cards beside the pill. One instance in the Interface layer, the same shape as
/// <see cref="HistoryDetailPopup"/>: it never takes the mouse, so the pill's own enter/exit drive it.
/// </summary>
public partial class PileDetailPopup : Control, LoadableUI
{
	public static PileDetailPopup Current;

	private const float GapFromFlag = 6f;
	private const float ScreenMargin = 10f;
	/// <summary>Must match PileGrid's h/v_separation in the scene.</summary>
	private const float CardGap = 6f;
	/// <summary>The Margin node's margins plus the panel stylebox's.</summary>
	private const float MarginChrome = 16f;
	/// <summary>Height kept free for the title, the footer and the gaps between them.</summary>
	private const float TextReserve = 80f;
	/// <summary>The upper section's title and the gaps around it.</summary>
	private const float UpperTitleReserve = 40f;
	private const float TextWidthAlone = 170f;
	/// <summary>Between the hand (150x210) and the hover preview (250x350), and larger on the phone to be readable; a big pile shrinks them to fit.</summary>
	private static Vector2 FullCardSize => PhoneLayout.IsActive ? new(320, 448) : new(200, 280);

	private PanelContainer DetailPanel => GetNode<PanelContainer>("%PileDetailPanel");
	private Label TitleLabel => GetNode<Label>("%PileTitle");
	private GridContainer Grid => GetNode<GridContainer>("%PileGrid");
	private Label EmptyLabel => GetNode<Label>("%PileEmpty");
	private RichTextLabel FooterLabel => GetNode<RichTextLabel>("%PileFooter");

	/// <summary>Card slots, grown on demand and hidden rather than freed between hovers.</summary>
	private readonly List<CardScene> cards = new();

	/// <summary>The pill the popup belongs to; <see cref="HideFor"/> from any other pill is a no-op.</summary>
	private Control owner;
	/// <summary>The flag the pill sits on: the popup opens just past its right side.</summary>
	private Control flag;

	public override void _Ready()
	{
		if (SessionIdentity.IsLocalAuthority(this))
		{
			Current = this;
			LoadUI();
		}
	}

	public void LoadUI()
	{
		DetailPanel.Visible = false;
		SetProcess(false);
		AddUpperSection();
	}

	// ── Upper section ───────────────────────────────────────────────────

	/// <summary>A second pile above the first: the status cards over the responses on the phone, or in a debug build a faction's hand over its discards.</summary>
	private Label upperTitle;
	private GridContainer upperGrid;
	private readonly List<CardScene> upperCards = new();

	private void AddUpperSection()
	{
		Node box = TitleLabel.GetParent();
		upperTitle = (Label)TitleLabel.Duplicate();
		upperTitle.UniqueNameInOwner = false;
		upperTitle.Name = "UpperTitle";
		upperGrid = new GridContainer { Name = "UpperGrid", MouseFilter = MouseFilterEnum.Ignore, Visible = false };
		upperGrid.AddThemeConstantOverride("h_separation", (int)CardGap);
		upperGrid.AddThemeConstantOverride("v_separation", (int)CardGap);
		upperTitle.Visible = false;
		box.AddChild(upperTitle);
		box.AddChild(upperGrid);
		box.MoveChild(upperTitle, 0);
		box.MoveChild(upperGrid, 1);
	}

	/// <summary>The upper section's card slots, made like the pile's.</summary>
	private CardScene UpperCardAt(int index)
	{
		if (index < upperCards.Count) return upperCards[index];
		CardScene card = CardScene.CardScenePackedPath.Instantiate<CardScene>();
		upperGrid.AddChild(card);
		card.SetClickable(false);
		card.SetActivatable(true);
		card.SetMousePassthrough(true);
		upperCards.Add(card);
		return card;
	}

	/// <summary>Shows <paramref name="ids"/> under their own title, or hides the section when null. <paramref name="revealed"/> turns every card face up.</summary>
	private void ShowUpper(string title, IReadOnlyList<int> ids, bool revealed, Vector2 cardSize, int columns)
	{
		bool show = ids != null;
		upperTitle.Visible = show;
		upperGrid.Visible = show && ids.Count > 0;
		if (!show) return;
		upperTitle.Text = $"{title} ({ids.Count})";
		upperGrid.Columns = columns;
		for (int i = 0; i < ids.Count; i++)
		{
			CardScene slot = UpperCardAt(i);
			slot.CustomMinimumSize = cardSize;
			slot.Size = cardSize;
			slot.Visible = true;
			if (revealed) slot.ShowCardRevealed(ids[i]);
			else slot.ShowCard(ids[i]);
		}
		for (int i = ids.Count; i < upperCards.Count; i++) upperCards[i].Visible = false;
	}

	public override void _ExitTree()
	{
		base._ExitTree();
		if (Current == this) Current = null;
	}

	/// <summary>
	/// Open the popup for <paramref name="pill"/>, against the right side of <paramref name="flag"/>.
	/// <paramref name="upper"/> is a second pile, in its own section above the first.
	/// </summary>
	public void ShowFor(Control pill, Control flag, string title, IEnumerable<int> cardIds, string footer = null,
						string upperTitleText = null, IEnumerable<int> upper = null, bool upperRevealed = false)
	{
		owner = pill;
		this.flag = flag;
		// CardFace.ForCard NREs on an id that is not in game state. ShowCard draws a face-down
		// Response as its card back, so an opponent's responses stay hidden.
		List<int> ids = cardIds.Where(id => CardState.ForId(id) != null).ToList();
		List<int> upperIds = upper?.Where(id => CardState.ForId(id) != null).ToList();

		TitleLabel.Text = $"{title} ({ids.Count})";
		// With two piles the counts in their titles say it.
		EmptyLabel.Visible = ids.Count == 0 && (upperIds == null || upperRevealed);
		Grid.Visible = ids.Count > 0;

		// Both sections share one size and column count, so the two grids line up.
		Vector2 cardSize = LayoutGrid(ids.Count, upperIds?.Count ?? 0, flag);
		ShowUpper(upperTitleText, upperIds, upperRevealed, cardSize, Grid.Columns);
		for (int i = 0; i < ids.Count; i++)
		{
			CardScene slot = CardAt(i);
			slot.CustomMinimumSize = cardSize;
			slot.Size = cardSize;
			slot.ShowCard(ids[i]);
		}
		for (int i = ids.Count; i < cards.Count; i++) cards[i].Visible = false;

		float gridWidth = ids.Count + (upperIds?.Count ?? 0) == 0 ? 0f : Grid.Columns * cardSize.X + CardGap * (Grid.Columns - 1);
		FooterLabel.Visible = !string.IsNullOrEmpty(footer);
		FooterLabel.Text = footer ?? "";
		FooterLabel.CustomMinimumSize = new Vector2(Mathf.Max(TextWidthAlone, gridWidth), 0);

		DetailPanel.Visible = true;
		Reposition(flag);
		SetProcess(true);
	}

	/// <summary>Picks the column count that draws the cards of both sections largest in the room right of the flag.</summary>
	private Vector2 LayoutGrid(int count, int upperCount, Control flag)
	{
		int widest = Mathf.Max(count, upperCount);
		Grid.Columns = Mathf.Max(widest, 1);
		if (count + upperCount <= 1) return FullCardSize;

		Rect2 bounds = Bounds;
		float chrome = MarginChrome + (DetailPanel.GetThemeStylebox("panel")?.GetMinimumSize().X ?? 0f);
		float width = bounds.End.X - ScreenMargin - (flag.GetGlobalRect().End.X + GapFromFlag) - chrome;
		float height = bounds.Size.Y - 2 * ScreenMargin - chrome - TextReserve - (upperCount > 0 ? UpperTitleReserve : 0f);

		float bestScale = 0f;
		for (int cols = widest; cols >= 1; cols--)
		{
			int rows = Mathf.CeilToInt(count / (float)cols) + Mathf.CeilToInt(upperCount / (float)cols);
			float scale = Mathf.Min(1f, Mathf.Min(
				(width - CardGap * (cols - 1)) / (cols * FullCardSize.X),
				(height - CardGap * (rows - 1)) / (rows * FullCardSize.Y)));
			if (scale > bestScale)
			{
				bestScale = scale;
				Grid.Columns = cols;
			}
		}
		return (FullCardSize * Mathf.Max(bestScale, 0.1f)).Floor();
	}

	/// <summary>The screen, less the toolbar and the rounded right edge on the phone: the lowest flags are right above the toolbar there.</summary>
	private Rect2 Bounds => GetGlobalRect().GrowIndividual(0, 0, PhoneLayout.IsActive ? -PhoneLayout.SideInset : 0f, -PhoneHud.ToolbarReserve);

	private CardScene CardAt(int index)
	{
		if (index < cards.Count) return cards[index];

		CardScene card = CardScene.CardScenePackedPath.Instantiate<CardScene>();
		Grid.AddChild(card);
		card.SetClickable(false);
		card.SetActivatable(true);      // clears the red "cannot use this" scrim
		card.SetMousePassthrough(true); // the popup must not take the mouse off the pill
		cards.Add(card);
		return card;
	}

	/// <summary>Release the popup, but only if <paramref name="pill"/> still owns it.</summary>
	public void HideFor(Control pill)
	{
		if (owner == pill) Release();
	}

	/// <summary>Catches the hovers that end without a MouseExited, such as a modal opening over a still cursor.</summary>
	public override void _Process(double delta)
	{
		if (owner == null || !IsInstanceValid(owner) || !owner.IsVisibleInTree()
			|| (!PhoneLayout.IsActive && !owner.GetGlobalRect().HasPoint(owner.GetGlobalMousePosition())) || !IsInstanceValid(flag))
		{
			Release();
			return;
		}
		Reposition(flag);
	}

	/// <summary>On the phone a pile opened with a tap stays until the next one, anywhere.</summary>
	public override void _Input(InputEvent e)
	{
		if (owner != null && PhoneLayout.IsActive
			&& e is InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: true }) Release();
	}

	private void Release()
	{
		owner = null;
		SetProcess(false);
		if (DetailPanel != null) DetailPanel.Visible = false;
	}

	/// <summary>Just past the flag's right side, centred on the flag and clamped on screen.</summary>
	private void Reposition(Control flag)
	{
		Vector2 size = DetailPanel.GetCombinedMinimumSize();
		DetailPanel.Size = size;

		Rect2 anchor = flag.GetGlobalRect();
		Rect2 bounds = Bounds;
		float x = Mathf.Min(anchor.End.X + GapFromFlag, bounds.End.X - size.X - ScreenMargin);
		float y = Mathf.Clamp(
			anchor.Position.Y + anchor.Size.Y * 0.5f - size.Y * 0.5f,
			bounds.Position.Y + ScreenMargin,
			Mathf.Max(bounds.Position.Y + ScreenMargin, bounds.End.Y - size.Y - ScreenMargin));
		DetailPanel.GlobalPosition = new Vector2(x, y);
	}
}
