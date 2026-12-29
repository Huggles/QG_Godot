using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

public partial class CountryScene : Control
{
	public int CountryId { get; set; }
	private CountryState CountryState => CountryState.ForId(CountryId);

	public CountryData StaticCountryData => CountryState.StaticCountryData;
	public StraightState StraightState => CountryState.StraightState;

	/// <summary>
	/// The unit drawn in each slot; index 0 is slot 1. Five, because a space can hold one piece per
	/// faction of a team and the Allies have five once France and China join; the base game never gets
	/// past three, which are the ones the country data positions (UnitTransformData.Position1..3).
	/// </summary>
	private readonly UnitScene[] _unitSlots = new UnitScene[5];

	public Control UnitContainerNode => GetNode<Control>("UnitContainer");
	public TextureRect SupplyStarSprite => GetNode<TextureRect>("SupplyStarSprite");
	public TextureRect HomeMarkerSprite => GetNode<TextureRect>("HomeMarkerSprite");
	public TextureRect StraightSpriteNode => GetNode<TextureRect>("StraightSprite");

	public MarginContainer CountrySpriteTextureRectContainer => GetNode<MarginContainer>("%TextureRectContainer");
	public OpaqueTextureRect CountrySpriteTextureRect => GetNode<OpaqueTextureRect>("%TextureRect");
	public MarginContainer TVCountrySpriteTextureRectContainer => GetNode<MarginContainer>("%TVTextureRectContainer");
	public OpaqueTextureRect TVCountrySpriteTextureRect => GetNode<OpaqueTextureRect>("%TVTextureRect");


	public Label CountryLabel => GetNode<Label>("CountryLabel");
	public VpScoreLabel VpScoreLabel => GetNode<VpScoreLabel>("%VpScoreLabel");
	// On first use: Android runs static initializers while this very scene is still loading its script.
	private static PackedScene _countryScenePacked;
	public static PackedScene CountryScenePacked => _countryScenePacked ??= GD.Load<PackedScene>("res://scenes/World/Country.tscn");
	private static readonly Texture2D SupplyStarTexture = GD.Load<Texture2D>("res://assets/textures/Other/SupplyStar.png");
	private static readonly Texture2D SupplyStarLostTexture = GD.Load<Texture2D>("res://assets/textures/Other/SupplyStarLost.png");

	public Vector2 TextureSize => new Vector2(this.CountryState.StaticCountryData.Texture.GetWidth(), this.CountryState.StaticCountryData.Texture.GetHeight());
	/// <summary>The country's rect in the Countries node's space. Everything it owns sits inside this.</summary>
	public Rect2 Bounds => new Rect2(Position, Size);

	/// <summary>
	/// Middle of the country. A Control's Position is its top-left corner, so anything aiming at "the
	/// country" — the camera, the trigger preview — wants this rather than GlobalPosition.
	/// </summary>
	public Vector2 GlobalCenter => GlobalPosition + (Size / 2f);

	public TargetPresentationMode targetPresentationMode = TargetPresentationMode.Glow;

	public WorldPresentationMode worldPresentationMode
	{
		get {
			return field;
		}
		set {
			field = value;
			// Pass the value through. Calling this argument-less took the parameter default instead, so
			// every assignment — Tactical included — landed on the Normal branch.
			ChangeWorldPresentationMode(value);
		}
	}    

	public enum TargetPresentationMode
	{
		Glow,
		TargetSprite
	}


	public static CountryScene SpawnCountry(int countryId)
	{
		CountryScene countrySceneInstance = CountryScenePacked.Instantiate<CountryScene>();                
		countrySceneInstance.CountryId = countryId;        
		countrySceneInstance.CountryState.Tags.TagAdded += countrySceneInstance.OnTagAdded;
		countrySceneInstance.CountryState.Tags.TagRemoved += countrySceneInstance.OnTagRemoved;
		NodeUtilities.Instance.CountriesNode.AddChild(countrySceneInstance, false);

		countrySceneInstance.CountryLabel.Text = GameTerms.CountryName(countrySceneInstance.StaticCountryData);
		countrySceneInstance.CenterLabel(countrySceneInstance.StaticCountryData.LabelTransformData);

		countrySceneInstance.CountrySpriteTextureRect.Texture = countrySceneInstance.StaticCountryData.Texture;
		countrySceneInstance.TVCountrySpriteTextureRect.Texture = countrySceneInstance.StaticCountryData.Texture;

		// Only the country itself gets a rect. Every child is anchored to it, so they follow along and
		// stay inside these bounds without a single position of their own. The authored position is
		// the top-left corner, so it goes straight in.
		countrySceneInstance.Size = countrySceneInstance.TextureSize;
		countrySceneInstance.Position = countrySceneInstance.StaticCountryData.WorldPositionTopLeft;

		countrySceneInstance.CountrySpriteTextureRectContainer.Visible = false;
		return countrySceneInstance;
	}

	private void ChangeWorldPresentationMode(WorldPresentationMode newMode = WorldPresentationMode.Normal)
	{
		switch (newMode)
		{
			case WorldPresentationMode.Normal:
				ShowWorldPresentationNormal();
				break;
			case WorldPresentationMode.Tactical:
			// Same overlay, different palette — UpdateOccupyingFactionColors reads worldPresentationMode
			// to decide whether it paints factions or sides, so both views set up identically here.
			case WorldPresentationMode.TacticalTeam:
				ShowWorldPresentationTactical();
				break;
		}        
	}

	private void ShowWorldPresentationNormal()
	{
		// Was empty, which was harmless only while nothing ever reached the Tactical branch. Now that the
		// signal does, switching back has to put the overlay away or the stripes stay on screen for good.
		TVCountrySpriteTextureRectContainer.Visible = false;
	}

	private void ShowWorldPresentationTactical()
	{
		// The overlay is only repainted when a unit moves, so a country whose garrison has not changed
		// since the last time tactical mode was off would come back with a stale palette.
		UpdateOccupyingFactionColors();
		TVCountrySpriteTextureRectContainer.Visible = true;
	}

	/// <summary>
	/// CountrySprite's authored scale, captured before anything shrinks it, so the subdued rebuild
	/// style is defined relative to whatever Country.tscn says.
	/// </summary>
	private Vector2 defaultTargetScale;

	/// <summary>
	/// How much smaller a rebuild-in-place target is drawn than an ordinary one. Matches
	/// UnitScene.SubduedTargetScaleFactor so the two markers for the same space shrink together.
	/// </summary>
	private const float SubduedTargetScaleFactor = 0.45f;

	public override void _Ready()
	{
		DebugUtilities.PrintPeer($"{this.StaticCountryData.Label}");
		Name = CountryState.Name;
		//SetUnclickable();
		SetUnclickable();
		
		StraightState.OnReady();

		CountryLabel.Visible = GameSettings.ShowCountryLabels;
		ApplyLabelSize();

		EventBus.Instance.WorldPresentationViewChanged += OnWorldPresentationViewChanged;
		EventBus.Instance.CountryNamesToggled += OnCountryNameToggled;
		EventBus.Instance.MapLabelSizeChanged += ApplyLabelSize;
		EventBus.Instance.GameStateRecalculated += OnGameStateRecalculated;
		OnGameStateRecalculated();

		CountrySpriteTextureRect.MouseEntered += OnMouseEnteredOpaque;
		CountrySpriteTextureRect.MouseExited += OnMouseExitedOpaque;
	}

	public override void _ExitTree()
	{
		CountryState.Tags.TagAdded -= OnTagAdded;
		CountryState.Tags.TagRemoved -= OnTagRemoved;
		EventBus.Instance.WorldPresentationViewChanged -= OnWorldPresentationViewChanged;
		EventBus.Instance.CountryNamesToggled -= OnCountryNameToggled;
		EventBus.Instance.MapLabelSizeChanged -= ApplyLabelSize;
		EventBus.Instance.GameStateRecalculated -= OnGameStateRecalculated;
	}

	/// <summary>The scene's LabelSettings before the Map Label Size setting is applied.</summary>
	private LabelSettings _baseLabelSettings;

	/// <summary>
	/// Sizes the name by the Map Label Size setting. Works on a copy: the scene's LabelSettings resource is
	/// shared with the faction banners, which must not grow with it. Outline and shadow scale along, so
	/// the text keeps the same weight at every size.
	/// </summary>
	private void ApplyLabelSize()
	{
		_baseLabelSettings ??= CountryLabel.LabelSettings;
		if (_baseLabelSettings == null) return;

		float scale = GameSettings.MapLabelScale;
		LabelSettings sized = (LabelSettings)_baseLabelSettings.Duplicate();
		sized.FontSize = Mathf.RoundToInt(_baseLabelSettings.FontSize * scale);
		sized.OutlineSize = Mathf.RoundToInt(_baseLabelSettings.OutlineSize * scale);
		sized.ShadowSize = Mathf.RoundToInt(_baseLabelSettings.ShadowSize * scale);
		sized.ShadowOffset = _baseLabelSettings.ShadowOffset * scale;
		CountryLabel.LabelSettings = sized;
	}

	private void OnCountryNameToggled(bool show)
	{
		CountryLabel.Visible = show;
	}

	/// <summary>
	/// Shows <paramref name="value"/> under the country's name, tinted, whatever the Country Labels setting: the AI value
	/// overlay of a debug build (<see cref="MapValueOverlay"/>). <see cref="ClearValue"/> puts the label back.
	/// </summary>
	public void ShowValue(string value, Color tint)
	{
		CountryLabel.Text = $"{StaticCountryData.Label}\n{value}";
		CountryLabel.SelfModulate = tint;
		CountryLabel.Visible = true;
	}

	public void ClearValue()
	{
		CountryLabel.Text = StaticCountryData.Label;
		CountryLabel.SelfModulate = Colors.White;
		CountryLabel.Visible = GameSettings.ShowCountryLabels;
	}

	/// <summary>
	/// Every country listens for itself: the view is a property of the whole map, but each CountryScene
	/// owns its own overlay nodes and duplicated stripe material, so there is nothing central to switch.
	/// Assigning through the property rather than calling ChangeWorldPresentationMode directly keeps
	/// worldPresentationMode readable as "what this country is currently drawing".
	/// </summary>
	private void OnWorldPresentationViewChanged(WorldPresentationMode mode)
	{
		worldPresentationMode = mode;
	}

	/// <summary>
	/// The ONLY listener for the tags that drive this country's target visuals. Tag.Clickable was
	/// once handled here and in the CountryState constructor at the same time, which subscribed the
	/// click handler twice; keep every new visual tag in this one place.
	/// </summary>
	private void OnTagAdded(Tag tag, Faction faction)
	{
		if (tag == Tag.Clickable)
			SetClickable();
		else if (IsGlowStyleTag(tag))
			RefreshTargetGlow();
	}

	private void OnTagRemoved(Tag tag, Faction faction)
	{
		if (tag == Tag.Clickable)
			SetUnclickable();
		else if (IsGlowStyleTag(tag))
			RefreshTargetGlow();
	}

	private static bool IsGlowStyleTag(Tag tag) =>
		tag is Tag.RebuildTarget or Tag.PreviewTarget or Tag.EmptyBattleTarget or Tag.HoldsUnitTarget;

	/// <summary>True while the cursor is on this country's silhouette and it is an offered target.</summary>
	private bool isHovered;

	/// <summary>Only an offered target answers the cursor; a preview or faint glow is not asking for a click.</summary>
	private void OnMouseEnteredOpaque()
	{
		if (!IsOfferedTarget) return;
		isHovered = true;
		RefreshTargetGlow();
	}

	private void OnMouseExitedOpaque()
	{
		isHovered = false;
		RefreshTargetGlow();
	}

	private void OnMouseLeftClickOpaque()
	{
		HoldToTarget.Press(
			() => EventBus.Emit(EventBus.SignalName.CountryClicked, CountryState.Id),
			() => IsInstanceValid(this) && IsOfferedTarget);
	}

	/// <summary>
	/// The TextureRect's glow material, duplicated per country. Country.tscn's ShaderMaterial is a
	/// sub-resource shared by every instance, so recoloring it directly would recolor the whole map.
	/// </summary>
	private ShaderMaterial countryShaderMaterial;

	private ShaderMaterial CountryShaderMaterial
	{
		get
		{
			if (countryShaderMaterial == null)
			{
				countryShaderMaterial = (CountrySpriteTextureRect.Material as ShaderMaterial)?.Duplicate() as ShaderMaterial;
				CountrySpriteTextureRect.Material = countryShaderMaterial;
				if (countryShaderMaterial != null)
				{
					authoredGlowAlpha = countryShaderMaterial.GetShaderParameter("glow_alpha").AsSingle();
					authoredFillAlpha = countryShaderMaterial.GetShaderParameter("fill_alpha").AsSingle();
					authoredPulseSpeed = countryShaderMaterial.GetShaderParameter("pulse_speed").AsSingle();
					authoredPulseMin = countryShaderMaterial.GetShaderParameter("pulse_min").AsSingle();
				}
			}
			return countryShaderMaterial;
		}
	}

	/// <summary>Country.tscn's glow settings: the full target look, which the faint and sparse styles scale down from.</summary>
	private float authoredGlowAlpha, authoredFillAlpha, authoredPulseSpeed, authoredPulseMin;

	/// <summary>
	/// Tints the country silhouette. <paramref name="color"/> is the outline glow; the fill follows it
	/// unless <paramref name="fillColor"/> names its own. Opacity stays with the material's authored
	/// glow_alpha/fill_alpha, so a caller only has to think about hue.
	/// </summary>
	public void SetCountryColor(Color color, Color? fillColor = null)
	{
		ShaderMaterial material = CountryShaderMaterial;
		if (material == null) return;

		material.SetShaderParameter("glow_color", color);
		material.SetShaderParameter("fill_color", fillColor ?? color);
	}


	/// <summary>
	/// The tactical overlay's stripe material, duplicated per country for the same reason as
	/// <see cref="CountryShaderMaterial"/>: StripesMaterial.tres is one shared resource, so writing the
	/// palette straight onto it would give every country on the map the same factions' stripes.
	/// </summary>
	private ShaderMaterial tvCountryShaderMaterial;

	private ShaderMaterial TVCountryShaderMaterial
	{
		get
		{
			if (tvCountryShaderMaterial == null)
			{
				tvCountryShaderMaterial = (TVCountrySpriteTextureRect.Material as ShaderMaterial)?.Duplicate() as ShaderMaterial;
				TVCountrySpriteTextureRect.Material = tvCountryShaderMaterial;
			}
			return tvCountryShaderMaterial;
		}
	}

	/// <summary>
	/// The straight icon's material, duplicated per country for the same reason as
	/// <see cref="CountryShaderMaterial"/>: StraightMaterial.tres is one shared resource, so writing a
	/// team color straight onto it would recolor every straight on the map at once.
	/// </summary>
	private ShaderMaterial straightShaderMaterial;

	private ShaderMaterial StraightShaderMaterial
	{
		get
		{
			if (straightShaderMaterial == null)
			{
				straightShaderMaterial = (StraightSpriteNode.Material as ShaderMaterial)?.Duplicate() as ShaderMaterial;
				StraightSpriteNode.Material = straightShaderMaterial;
			}
			return straightShaderMaterial;
		}
	}

	/// <summary>
	/// Colors the straight icon. <paramref name="fillColor"/> fills the silhouette; the border keeps the
	/// width and color authored on StraightMaterial.tres unless <paramref name="borderColor"/> names its
	/// own, so the outline stays tunable from the inspector rather than hardcoded per team.
	/// </summary>
	public void SetStraightColor(Color fillColor, Color? borderColor = null)
	{
		ShaderMaterial material = StraightShaderMaterial;
		if (material == null) return;

		StraightColor = fillColor;
		material.SetShaderParameter("fill_color", fillColor);
		if (borderColor.HasValue)
			material.SetShaderParameter("border_color", borderColor.Value);
	}

	/// <summary>
	/// Stripes.gdshader's MAX_COLORS. GLSL arrays are fixed size, so the `colors` uniform is always
	/// written at exactly this length and `color_count` decides how much of it is read. Godot ignores a
	/// shorter array, which is why <see cref="SetStripeColors"/> pads instead of passing what it has.
	/// </summary>
	private const int MaxStripeColors = 3;

	/// <summary>
	/// What the overlay paints for a country nobody occupies. Fully transparent, because the shader ends
	/// on <c>colors[index] * COLOR</c> — a zero-alpha entry multiplies the silhouette away, so unclaimed
	/// space simply is not drawn rather than showing a placeholder tint over half the map.
	/// </summary>
	private static readonly Color UnoccupiedStripeColor = new Color(0.2f, 0.2f, 0.2f, 1);
	private static readonly Color UnoccupiedStripeColorLand = new Color(0.1f, 0.15f, 0.1f, 1);
	private static readonly Color UnoccupiedStripeColorWater = new Color(0.1f, 0.1f, 0.15f, 1);

	/// <summary>
	/// Writes the stripe palette on the tactical overlay: <paramref name="colors"/> padded out to the
	/// shader's fixed array length into `colors`, and how many of those entries to cycle through into
	/// `color_count`. An empty (or null) list paints the country as unoccupied; anything past
	/// <see cref="MaxStripeColors"/> is dropped, which a country capped at three units cannot reach.
	/// </summary>
	public void SetStripeColors(IReadOnlyList<Color> colors)
	{
		ShaderMaterial material = TVCountryShaderMaterial;
		if (material == null) return;

		int count = Math.Min(colors?.Count ?? 0, MaxStripeColors);
		Color[] padded = new Color[count];
		if(count > 0)
		{            
			for (int i = 0; i < count; i++)
				padded[i] = colors[i];
		} else
		{
			padded = new Color[2];
			padded[0] = UnoccupiedStripeColor;
			padded[1] = this.CountryState.IsLand ? UnoccupiedStripeColorLand : UnoccupiedStripeColorWater;
		}        

		// The shader clamps color_count to at least 1, so an empty palette would read colors[0] whatever
		// we asked for. Say 1 out loud and let it land on the transparent entry padding already put there.
		material.SetShaderParameter("colors", padded);
		material.SetShaderParameter("color_count", Math.Max(padded.Length, 1));
	}

	/// <summary>
	/// The distinct factions with a unit standing here, in slot order.
	///
	/// Read off the UnitScene slots rather than <c>CountryState.Units</c> so the overlay always agrees
	/// with the pieces actually drawn on the board: the state dictionary is updated when the change
	/// event applies, while the scene arrives a deploy animation later.
	/// </summary>
	public List<Faction> OccupyingUnitFactions()
	{
		List<Faction> factions = new List<Faction>();
		foreach (UnitScene unitScene in _unitSlots)
		{
			if (unitScene == null) continue;
			// Two armies of the same faction are one stripe, not two — the overlay answers "who is here",
			// and a doubled band would only read as a wider stripe anyway.
			if (!factions.Contains(unitScene.Faction)) factions.Add(unitScene.Faction);
		}
		return factions;
	}

	/// <summary>
	/// Repaints the tactical overlay from whoever is standing here — one stripe per occupant, in the color
	/// the current view asks for. Called by <see cref="AddUnit(UnitScene)"/> and <see cref="RemoveUnit"/>,
	/// the only two places the slots change, and again when the country switches into a tactical mode.
	///
	/// Reads worldPresentationMode on every repaint rather than being told which palette to use, so a unit
	/// arriving while TacticalTeam is on does not repaint the country in faction colors.
	/// </summary>
	public void UpdateOccupyingFactionColors()
	{
		SetStripeColors(OccupyingStripeColors());
	}

	/// <summary>
	/// One color per occupant for the current view: the faction's own color in Tactical, its side's color
	/// in TacticalTeam. Teams are de-duplicated the same way factions are in
	/// <see cref="OccupyingUnitFactions"/> — Germany and Italy sharing a country is one Axis stripe, not
	/// two identical red ones. Normal never reaches here, since the overlay it draws is hidden.
	/// </summary>
	private List<Color> OccupyingStripeColors()
	{
		List<Faction> factions = OccupyingUnitFactions();

		if (worldPresentationMode == WorldPresentationMode.TacticalTeam)
		{
			return factions
				.Select(StaticGameData.FactionTeamForFaction)
				.Distinct()
				.Select(StaticGameData.FactionTeamColor)
				.ToList();
		}

		return factions
			.Select(faction => StaticGameData.FactionDataMap[faction].FactionColor)
			.ToList();
	}

	public UnitScene AddUnit(int unitId)
	{
		UnitScene unitScene = UnitState.ForId(unitId).UnitScene;
		if(unitScene == null) throw new Exception($"CountryScene.AddUnit: No UnitScene found for unitId {unitId}.");
		AddUnit(unitScene);
		return unitScene;
	}

	public void AddUnit(UnitScene unitScene)
	{
		if (unitScene.IsAirForce)
		{
			AddAirForce(unitScene);
			return;
		}

		int position = SetUnitOnAvailablePosition(unitScene);
		if (position <= 0) return;

		// Ahead of every early return below: the slot is booked by this point, so the overlay must
		// reflect the new occupant even on the rebuild-in-place path that skips the re-parenting.
		UpdateOccupyingFactionColors();

		// Undoes the Hide() from RemoveUnit. Ahead of the already-parented early return below, because
		// a rebuild-in-place unit is on the board either way and must be drawn.
		unitScene.Show();

		// A "build that army again" redeploys the piece already standing here, so DeployUnitAnimation
		// calls this for a scene that never left. Re-parenting it to the node it is already under would
		// only churn child order; SetUnitOnAvailablePosition has already returned the slot it holds, so
		// the tween still plays on the right unit and the slot is not double-booked.
		if (unitScene.GetParent() == UnitContainerNode) return;

		unitScene.GetParent().RemoveChild(unitScene);
		UnitContainerNode.AddChild(unitScene);

		UnitTransformData transformData = StaticCountryData.UnitTransformData;
		if (transformData == null) return;

		// Slot offsets are measured from the middle of the country. UnitContainer used to be a Node2D
		// sitting on that middle; as a Control its origin is the country's top-left corner, so the
		// half-size has to be added back or every unit is drawn a corner away from its slot.
		unitScene.Position = (TextureSize / 2f) + SlotOffset(transformData, position);
	}

	/// <summary>
	/// Where slot <paramref name="position"/> sits, from the middle of the country. Slots 1-3 come from
	/// the country data. Slots 4 and 5 continue the row slot 3 sits on, one slot-1-to-slot-2 spacing
	/// either side of it, so they follow each country's own layout without any new data.
	/// </summary>
	private static Vector2 SlotOffset(UnitTransformData data, int position)
	{
		static Vector2 Of(TransformData t) => new(t.XPosition, t.YPosition);

		Vector2 spacing = Of(data.Position1) - Of(data.Position2);
		return position switch
		{
			1 => Of(data.Position1),
			2 => Of(data.Position2),
			3 => Of(data.Position3),
			4 => Of(data.Position3) + spacing,
			_ => Of(data.Position3) - spacing,
		};
	}

	// ── Air Forces ───────────────────────────────────────────────────────────
	//
	// Not in a unit slot: an Air Force stands with its faction's Army or Navy, so it is drawn on that
	// piece's slot, up and to the right of it, and never counts as an occupant (OccupyingUnitFactions).

	/// <summary>Where an Air Force sits relative to the Army or Navy it stands with.</summary>
	private static readonly Vector2 AirForceOffsetFromUnit = new(34f, -34f);

	/// <summary>The Air Force drawn here for each faction.</summary>
	private readonly Dictionary<Faction, UnitScene> _airForces = new();

	private void AddAirForce(UnitScene unitScene)
	{
		_airForces[unitScene.Faction] = unitScene;
		unitScene.Show();

		if (unitScene.GetParent() != UnitContainerNode)
		{
			unitScene.GetParent().RemoveChild(unitScene);
			UnitContainerNode.AddChild(unitScene);
		}

		UnitTransformData transformData = StaticCountryData.UnitTransformData;
		if (transformData == null) return;

		// On its faction's slot when that piece is drawn here, else where slot 3 is: a replay or a fast
		// animation can place the Air Force a moment before its Army.
		int slot = Array.FindIndex(_unitSlots, scene => scene != null && scene.Faction == unitScene.Faction);
		Vector2 groundOffset = SlotOffset(transformData, slot >= 0 ? slot + 1 : 3);
		unitScene.Position = (TextureSize / 2f) + groundOffset + AirForceOffsetFromUnit;
	}

	/// <summary>
	/// Take an Air Force off this country without returning it to the pool: re-parented to the units node
	/// where it is on screen, so a move can fly it from here. RemoveUnit pools it as well.
	/// </summary>
	public void DetachAirForce(UnitScene unitScene)
	{
		if (!_airForces.TryGetValue(unitScene.Faction, out UnitScene drawn) || drawn != unitScene) return;
		_airForces.Remove(unitScene.Faction);

		Vector2 onScreen = unitScene.GlobalPosition;
		unitScene.GetParent().RemoveChild(unitScene);
		NodeUtilities.Instance.UnitsNode.AddChild(unitScene);
		unitScene.GlobalPosition = onScreen;
	}

	/// <summary>The 1-based slot <paramref name="unitScene"/> holds here, or -1.</summary>
	private int GetUnitPosition(UnitScene unitScene) => Array.IndexOf(_unitSlots, unitScene) is var index && index >= 0 ? index + 1 : -1;

	private int SetUnitOnAvailablePosition(UnitScene unitScene)
	{
		// Already holding a slot here — a rebuild in place. Hand back the slot it has rather than
		// booking it a second one, which would leave the same scene registered twice and leak the
		// first slot when the unit is later removed.
		int existing = GetUnitPosition(unitScene);
		if (existing > 0) return existing;

		int free = Array.IndexOf(_unitSlots, null);
		if (free < 0) return -1;

		_unitSlots[free] = unitScene;
		return free + 1;
	}

	public void RemoveUnit(UnitScene unitScene)
	{
		if (unitScene.IsAirForce)
		{
			DetachAirForce(unitScene);
			unitScene.Position = Vector2.Zero;
			unitScene.ResetToPoolState();
			return;
		}

		int position = GetUnitPosition(unitScene);
		if (position <= 0) return;

		UnitContainerNode.RemoveChild(unitScene);
		NodeUtilities.Instance.UnitsNode.AddChild(unitScene);
		unitScene.Position = Vector2.Zero;

		// Off the board is off the screen: every removed unit is parked on the same spot, so leaving
		// them drawn there stacks the whole pool on one pile. ResetToPoolState hides it and puts the
		// transform back to Unit.tscn's, undoing the removal tween. AddUnit shows it again.
		unitScene.ResetToPoolState();

		_unitSlots[position - 1] = null;

		// After the slot is cleared, not before: the departing faction must be gone from the palette.
		UpdateOccupyingFactionColors();
	}

	// ── Battle smoke ─────────────────────────────────────────────────────────

	private CpuParticles2D _smoke;

	/// <summary>Marks the last battle here, at a global point, in place of any smoke from before.</summary>
	public void ShowSmoke(Vector2 at, float size, bool settled = false)
	{
		ClearSmoke();
		_smoke = BattleFx.BattlefieldSmoke(at, size, CountryState.IsSea, settled);
	}

	public void ClearSmoke()
	{
		BattleFx.Disperse(_smoke);
		_smoke = null;
	}

	/// <summary>Puts smoke that was already here on a 3D board that has just been built.</summary>
	public void MirrorSmoke()
	{
		if (IsInstanceValid(_smoke)) BattleFx3D.Mirror(_smoke, _smoke.GlobalPosition, 0f);
	}

	/// <summary>The first unit slot: where a unit lost in a replayed battle is taken to have stood, as none are drawn then.</summary>
	public Vector2 FirstSlotGlobal => StaticCountryData.UnitTransformData is { } data ? GlobalCenter + SlotOffset(data, 1) : GlobalCenter;

	/// <summary>True while this country is an actually-offered selection target.</summary>
	private bool IsOfferedTarget => CountryState.Tags.Has(Tag.Clickable, Faction.ALL);

	/// <summary>True while the player is hovering a card that could affect this country.</summary>
	private bool IsPreviewTarget => CountryState.Tags.Has(Tag.PreviewTarget, Faction.ALL);

	/// <summary>Sparse is Faint showing only one pulse in <see cref="SparsePulseEvery"/>.</summary>
	private enum GlowStyle { Hidden, Full, Faint, Sparse }

	/// <summary>
	/// A previewed country, or one holding a unit target, pulses up to FaintGlowScale of the full glow and
	/// down to FaintPulseMin of that: a wider swing than the full glow's, averaging about a fifth of it.
	/// </summary>
	private const float FaintGlowScale = 0.4f;
	private const float FaintPulseMin = 0.15f;

	/// <summary>An empty battle target: the faint glow, in step with the others, but dark for two pulses of every three.</summary>
	private const int SparsePulseEvery = 3;

	/// <summary>Hovering an empty battle target lights it orange at this share of the full glow, not the green of a real target.</summary>
	private const float SparseHoverGlowScale = 0.7f;

	/// <summary>Only an offered target gets the full glow; a card preview stays faint. An empty battle target is sparse.</summary>
	private GlowStyle CurrentGlowStyle()
	{
		if (targetPresentationMode != TargetPresentationMode.Glow) return GlowStyle.Hidden;
		bool emptyBattle = CountryState.Tags.Has(Tag.EmptyBattleTarget, Faction.ALL);
		if (IsOfferedTarget) return emptyBattle ? GlowStyle.Sparse : GlowStyle.Full;
		if (IsPreviewTarget) return emptyBattle ? GlowStyle.Sparse : GlowStyle.Faint;
		return CountryState.Tags.Has(Tag.HoldsUnitTarget, Faction.ALL) ? GlowStyle.Faint : GlowStyle.Hidden;
	}

	// ── What Board3D reads and drives ────────────────────────────────────────

	/// <summary>The target glow as drawn now: its color, with the strength in alpha (0 is none).</summary>
	public Color BoardGlow { get; private set; } = Colors.Transparent;

	/// <summary>The tactical stripes on show here, or null in the Normal view.</summary>
	public List<Color> BoardStripes => worldPresentationMode == WorldPresentationMode.Normal ? null : OccupyingStripeColors();

	/// <summary>The strait icon's fill, as last set.</summary>
	public Color StraightColor { get; private set; } = Colors.White;

	public bool IsClickable => IsOfferedTarget;

	/// <summary>The 3D board does its own picking, so it reports the cursor here.</summary>
	public void SetBoardHover(bool hovered)
	{
		if (hovered) OnMouseEnteredOpaque();
		else OnMouseExitedOpaque();
	}

	public void ClickFromBoard() => OnMouseLeftClickOpaque();

	/// <summary>Redraws the overlay from the tags and hover state. Idempotent: hiding the rect can re-enter it via MouseExited.</summary>
	private void RefreshTargetGlow()
	{
		GlowStyle style = CurrentGlowStyle();
		bool shown = style != GlowStyle.Hidden;
		if (!shown) isHovered = false;

		CountrySpriteTextureRect.Visible = shown;
		CountrySpriteTextureRectContainer.Visible = shown;
		// GUI picking walks children last-first, so a faint silhouette would take the clicks meant for its unit markers.
		CountrySpriteTextureRect.MouseFilter = style == GlowStyle.Faint ? MouseFilterEnum.Ignore : MouseFilterEnum.Pass;
		if (!shown)
		{
			BoardGlow = Colors.Transparent;
			return;
		}

		if (isHovered && IsOfferedTarget && style == GlowStyle.Sparse)
			ApplyGlow(Colors.Orange, SparseHoverGlowScale, fill: true, authoredPulseMin);
		else if (isHovered && IsOfferedTarget)
			ApplyGlow(Colors.Green, 1f, fill: true, authoredPulseMin);
		else if (style is GlowStyle.Faint or GlowStyle.Sparse)
			ApplyGlow(Colors.Yellow, FaintGlowScale, fill: false, FaintPulseMin, style == GlowStyle.Sparse ? SparsePulseEvery : 1);
		else
			ApplyGlow(CountryState.Tags.Has(Tag.RebuildTarget, Faction.ALL) ? Colors.Orange : Colors.Yellow, 1f, fill: true, authoredPulseMin);
	}

	/// <summary><paramref name="glowScale"/> scales the authored glow_alpha; the shader shows one pulse in <paramref name="pulseEvery"/>.</summary>
	private void ApplyGlow(Color color, float glowScale, bool fill, float pulseMin, int pulseEvery = 1)
	{
		ShaderMaterial material = CountryShaderMaterial;
		if (material == null) return;

		SetCountryColor(color);
		BoardGlow = color with { A = glowScale };
		material.SetShaderParameter("glow_alpha", authoredGlowAlpha * glowScale);
		material.SetShaderParameter("fill_alpha", fill ? authoredFillAlpha : 0f);
		material.SetShaderParameter("pulse_speed", authoredPulseSpeed);
		material.SetShaderParameter("pulse_min", pulseMin);
		material.SetShaderParameter("pulse_every", pulseEvery);
	}

	public void SetClickable()
	{
		RefreshTargetGlow();
		if (targetPresentationMode != TargetPresentationMode.Glow) return;

		// Detach first: a [Signal] is a plain multicast delegate with no duplicate check.
		CountrySpriteTextureRect.MouseLeftClickOnOpaque -= OnMouseLeftClickOpaque;
		CountrySpriteTextureRect.MouseLeftClickOnOpaque += OnMouseLeftClickOpaque;
	}

	public void SetUnclickable()
	{
		CountrySpriteTextureRect.MouseLeftClickOnOpaque -= OnMouseLeftClickOpaque;
		RefreshTargetGlow();
	}

	/// <summary>
	/// Places one of the country's overlay sprites the way its data describes it: centred on the
	/// country, shifted by the authored offset, scaled about its own middle. Both the supply star and
	/// the straight icon were Sprite2Ds, which drew centred on their position for free; a Control
	/// draws, scales and rotates from its top-left corner instead.
	///
	/// Written as anchor offsets rather than Position/Size on purpose. The country's own rect is only
	/// set after its children have entered the tree, and it is re-derived whenever the board resizes —
	/// anchored to the middle (preset 8), these follow it. A position assigned once would not.
	///
	/// The sprite's authored rect in Country.tscn is the base size; the data's Scale multiplies it.
	/// Re-running this is a no-op, so callers may place a sprite as often as they restyle it.
	/// </summary>
	public void CenterSprite(TextureRect sprite, TransformData transform)
	{
		if (sprite == null) return;

		Vector2 size = sprite.Size;
		Vector2 offset = transform?.Position2D ?? Vector2.Zero;
		float scale = transform?.Scale ?? 1f;

		// Anchors all at 0.5, so the offsets are measured from the middle of the country: half the
		// sprite either side of the authored offset puts its centre exactly on that point.
		sprite.SetAnchorsPreset(LayoutPreset.Center, false);
		sprite.OffsetLeft = offset.X - (size.X / 2f);
		sprite.OffsetRight = offset.X + (size.X / 2f);
		sprite.OffsetTop = offset.Y - (size.Y / 2f);
		sprite.OffsetBottom = offset.Y + (size.Y / 2f);

		// Scale and rotation pivot on the middle too, or scaling would walk the sprite towards its
		// own top-left corner and rotation would swing it around that corner.
		sprite.PivotOffset = size / 2f;
		sprite.Scale = new Vector2(scale, scale);
	}

	/// <summary>
	/// The label's version of <see cref="CenterSprite"/>. It differs in one way on purpose: the box
	/// keeps the country's own size (anchors preset 15) instead of a fixed one, because that width is
	/// what the label wraps its text to — it is the offset that moves, all four sides by the same
	/// amount. The text is centred in that box, so it lands on the middle of the country plus the
	/// authored offset, which is what the data means: 29 countries sit at (0,0) and the rest nudge
	/// their name off-centre by 50 to 300.
	/// </summary>
	public void CenterLabel(TransformData transform)
	{
		Vector2 offset = transform?.Position2D ?? Vector2.Zero;
		float scale = transform?.Scale ?? 1f;

		CountryLabel.SetAnchorsPreset(LayoutPreset.FullRect, false);
		CountryLabel.OffsetLeft = offset.X;
		CountryLabel.OffsetRight = offset.X;
		CountryLabel.OffsetTop = offset.Y;
		CountryLabel.OffsetBottom = offset.Y;

		CountryLabel.PivotOffset = CountryLabel.Size / 2f;
		CountryLabel.Scale = new Vector2(scale, scale);
	}

	/// <summary>Floats the VP this country just scored over its middle.</summary>
	public Task ShowVpScore(int vp) => VpScoreLabel.Play(vp);

	private void ShowSupplyStar()
	{
		SupplyStarSprite.Visible = true;

		if (StaticCountryData.SupplyStarTransformData != null)
			CenterSprite(SupplyStarSprite, StaticCountryData.SupplyStarTransformData);
	}

	private void HideSupplyStar()
	{
		SupplyStarSprite.Visible = false;
	}

	/// <summary>
	/// The country whose Home space marker <paramref name="countryId"/> shows, or null. The board prints
	/// the base countries' Home spaces, so theirs shows only once a card moves it (Government Evacuates
	/// to Kuibyshev); a minor country's (France, China) is not printed, so it always shows.
	/// </summary>
	public static FactionData HomeMarkerFor(BoardState board, int countryId) =>
		StaticGameData.BoardFactions
			.Select(faction => StaticGameData.FactionDataMap.GetValueOrDefault(faction))
			.FirstOrDefault(data => data != null
				&& board.HomeSpaceOf(data.Faction).Id == countryId
				&& (data.IsMinor || data.HomeSpaceCountryState.Id != countryId)
				&& data.FlagCircleTexture != null);

	/// <summary>Shows <see cref="HomeMarkerFor"/>'s flag circle here, or hides the marker.</summary>
	private void ShowHomeMarker()
	{
		FactionData home = HomeMarkerFor(BoardState.Live, CountryId);
		HomeMarkerSprite.Visible = home != null;
		if (home == null) return;

		HomeMarkerSprite.Texture = home.FlagCircleTexture;
		CenterSprite(HomeMarkerSprite, StaticCountryData.HomeMarkerTransformData);
	}

	/// <summary>Moves the Home space marker and the star with any card that changes them, and back once
	/// the card leaves play.</summary>
	private void OnGameStateRecalculated()
	{
		ShowHomeMarker();
		UpdateSupplyStar();
	}

	/// <summary>
	/// The map's star, or one a status card adds for any country (Siberia under Kuibyshev); crossed out
	/// while a status card denies the space to anyone (Scorched Earth, Moscow under Kuibyshev).
	/// </summary>
	private void UpdateSupplyStar()
	{
		BoardState board = BoardState.Live;
		bool added = board.Modifiers<ISupplySpaceModifier>().Any(m => StaticGameData.BoardFactions.Any(f => m.AddsSupplySpace(CountryId, f)));
		if (!CountryState.IsSupply && !added)
		{
			HideSupplyStar();
			return;
		}
		ShowSupplyStar();
		bool blocked = board.Modifiers<ISupplyBlockModifier>().Any(m =>
			Enum.GetValues<Faction>().Any(f => f != Faction.NONE && f != Faction.ALL && m.BlocksSupply(CountryId, f)));
		SupplyStarSprite.Texture = blocked ? SupplyStarLostTexture : SupplyStarTexture;
	}
}
