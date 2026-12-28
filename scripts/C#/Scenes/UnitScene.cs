using Godot;
using System;
using System.Threading.Tasks;

public partial class UnitScene : Node2D
{   
	public int UnitId { get; set; }
	public UnitState UnitState => UnitState.ForId(UnitId);
	public Sprite2D UnitSpriteNode => GetNode<Sprite2D>("UnitSprite2D");
	public ClickableTextureRect TargetSprite => GetNode<ClickableTextureRect>("TargetSprite");
	public TextureRect OutOfSupplyNode => GetNode<TextureRect>("OutOfSupplyIcon");
	public TextureRect ProtectedNode => GetNode<TextureRect>("ProtectedIcon");
	public static float DefaultSpriteScale = 0.2f;    
	[Signal] public delegate void UnitClickedEventHandler();
	[Signal] public delegate void UnitDoubleClickedEventHandler();

	// Properties
	public bool IsArmy => UnitType == UnitType.ARMY;
	public bool IsNavy => UnitType == UnitType.NAVY;
	public bool IsAirForce => UnitType == UnitType.AIR_FORCE;

	/// <summary>An Air Force is drawn smaller than the Army or Navy it stands with, so the pair reads as one stack.</summary>
	public const float AirForceScale = 0.7f;

	/// <summary>This piece's scale when at rest, which ResetToPoolState returns it to.</summary>
	private Vector2 RestScale => IsAirForce ? new Vector2(AirForceScale, AirForceScale) : Vector2.One;

	public UnitType UnitType => UnitState.Type;
	public Faction Faction => UnitState.Faction;
	public FactionData FactionData => StaticGameData.FactionDataMap[Faction];
	public CountryState CountryState => UnitState.CountryState;

	// Factory
	public static UnitScene SpawnUnit(int unitId)
	{
		UnitScene unitSceneInstance = AssetRepository.UnitScenePacked.Instantiate<UnitScene>();
		unitSceneInstance.UnitId = unitId;

		var factionData = StaticGameData.FactionDataMap[unitSceneInstance.Faction];
		unitSceneInstance.Name = $"{factionData.UniqueName}_{unitSceneInstance.UnitType}_{unitId}";
		
		// Subscribe to tag events for visual updates
		unitSceneInstance.UnitState.Tags.TagAdded += unitSceneInstance.OnTagAdded;
		unitSceneInstance.UnitState.Tags.TagRemoved += unitSceneInstance.OnTagRemoved;
		unitSceneInstance.UnitState.UnitScene = unitSceneInstance; // set reference for easy access in animations
		NodeUtilities.Instance.UnitsNode.AddChild(unitSceneInstance, true);

		return unitSceneInstance;
	}

	public override void _Ready()
	{
		SetSprite();
		SetUnclickable();
		if (UnitState.CountryId >= 0 && !UnitState.InSupply)
		{
			ShowOutOfSupply();
		}
		else
		{
			HideOutOfSupply();
		}
		ProtectedNode.Visible = UnitState.ImmuneForTurn;
		
		TargetSprite.MouseLeftClickOnOpaque += OnMouseLeftClickOpaque;

		// Units are all spawned up front and only later deployed, so a fresh scene is a pool unit
		// sitting on the same off-board spot a removed one is parked on — same rule, same treatment.
		if (!UnitState.IsDeployedToCountry) ResetToPoolState();
	}
	/// <summary>
	/// Read off the tag at click time rather than cached: the same marker is drawn for previews and
	/// the focus view, which must not answer a unit selection.
	/// </summary>
	private void OnMouseLeftClickOpaque()
	{
		if (IsOfferedTarget)
			HoldToTarget.Press(
				() => EventBus.Emit(EventBus.SignalName.UnitClicked, UnitState.Id),
				() => IsInstanceValid(this) && IsOfferedTarget);
	}

	private void SetSprite()
	{
		UnitSpriteNode.Texture = UnitType switch
		{
			UnitType.ARMY      => AssetRepository.ArmySprite,
			UnitType.AIR_FORCE => AssetRepository.AirForceSprite,
			_                  => AssetRepository.NavySprite,
		};
		UnitSpriteNode.Modulate = FactionData.FactionColor;
		Scale = RestScale;
	}

	public void SetClickable()
	{
		UpdateMarkerVisibilityLayer();
		TargetSprite.ShowSprite();
		TargetSprite.SetClickable();
	}

	/// <summary>True while this unit is an actually-offered selection target.</summary>
	private bool IsOfferedTarget => UnitState.Tags.Has(Tag.Clickable, Faction.ALL);

	/// <summary>True while the player is hovering a card that could affect this unit.</summary>
	private bool IsPreviewTarget => UnitState.Tags.Has(Tag.PreviewTarget, Faction.ALL);

	/// <summary>True while the focus viewport is pointed at the country this unit stands in.</summary>
	private bool IsFocusTarget => UnitState.Tags.Has(Tag.FocusTarget, Faction.ALL);

	/// <summary>
	/// Which viewports draw the marker. The main board wins wherever it has a reason of its own — an
	/// offered target or a card hover preview — so a unit that is both that and a focus target stays
	/// visible on the board instead of disappearing into the focus view.
	/// </summary>
	private void UpdateMarkerVisibilityLayer()
	{
		TargetSprite.VisibilityLayer = IsOfferedTarget || IsPreviewTarget
			? WorldMirrorViewport.WorldLayer
			: WorldMirrorViewport.FocusOnlyLayer;
	}

	/// <summary>
	/// Show the marker if ANY of the three reasons wants it, and put it in the right viewports.
	///
	/// One resolver rather than each reason showing and hiding for itself. Offered (the selection
	/// handlers), card hover preview (CardTargetPreviewDisplay) and focus view (FocusTargetDisplay) are
	/// raised by parties that know nothing about each other and can overlap in either order, and every
	/// pairwise "don't put away what the other one wants" guard was a bug waiting for the third —
	/// which the focus view now is.
	///
	/// Reads the tags rather than taking a bool: the tag handlers dispatch through CallDeferred, so by
	/// the time this runs the tag state is the authority and a parameter captured earlier could be stale.
	/// </summary>
	private void RefreshTargetMarker()
	{
		UpdateMarkerVisibilityLayer();

		// An offered target owns its own styling (SetClickable); a preview restyle would flatten it.
		if (IsOfferedTarget) return;

		// A unit off the board shows nothing whatever tags are still on it. A focus mark raised in a
		// block window outlives the removal that window was about, and ResetToPoolState comes through
		// here — without this it would bring a pooled unit's marker back with it.
		if (UnitState.IsDeployedToCountry && (IsPreviewTarget || IsFocusTarget))
		{
			TargetSprite.ShowSprite();
			TargetSprite.SetPreviewOnly();
			return;
		}

		TargetSprite.HideSprite();
		TargetSprite.SetUnclickable();
	}

	/// <summary>Draws (or clears) the card hover preview. <see cref="RefreshTargetMarker"/> decides.</summary>
	public void SetPreviewTarget() => RefreshTargetMarker();

	/// <summary>Draws (or clears) the focus-view indicator. <see cref="RefreshTargetMarker"/> decides.</summary>
	public void SetFocusTarget() => RefreshTargetMarker();

	public void SetUnclickable() => RefreshTargetMarker();

	/// <summary>Flickers the unit's faction color to black. Shared by every unit, so they flicker in step.</summary>
	private static readonly Material OutOfSupplyMaterial = GD.Load<Material>("res://assets/materials/OutOfSupplyMaterial.tres");

	/// <summary>Only for a unit on the board: a removal drops its supply tag while it is still burning away.</summary>
	public void ShowOutOfSupply()
	{
		if (!UnitState.IsDeployedToCountry) return;
		OutOfSupplyNode.Show();
		UnitSpriteNode.Material = OutOfSupplyMaterial;
	}

	public void HideOutOfSupply()
	{
		OutOfSupplyNode.Hide();
		UnitSpriteNode.Material = null;
	}

	/// <summary>Floats the VP this unit just earned over it.</summary>
	public Task ShowVpScore(int vp) => GetNode<VpScoreLabel>("%VpScoreLabel").Play(vp);

	/// <summary>
	/// The look of a unit sitting in the pool. CountryScene.RemoveUnit parks a removed unit at a fixed
	/// off-board position, so it must not be drawn there, and its transform is put back to what
	/// Unit.tscn authors: the removal tween ends on a zeroed sprite scale, and the next deploy tween
	/// starts from whatever it finds, so without this the redeployed unit pops out of nothing.
	/// The unit is shown again by CountryScene.AddUnit.
	/// </summary>
	public void ResetToPoolState()
	{
		Hide();
		Rotation = 0f;
		Scale = RestScale;
		UnitSpriteNode.Rotation = 0f;
		UnitSpriteNode.Scale = new Vector2(DefaultSpriteScale, DefaultSpriteScale);
		SetUnclickable();
		HideOutOfSupply();
		ProtectedNode.Hide();
	}

	private void OnTagAdded(Tag tag, Faction faction)
	{
		if (tag == Tag.Clickable)
		{
			Callable.From(SetClickable).CallDeferred();
		}
		else if (tag == Tag.PreviewTarget)
		{
			Callable.From(SetPreviewTarget).CallDeferred();
		}
		else if (tag == Tag.FocusTarget)
		{
			Callable.From(SetFocusTarget).CallDeferred();
		}
		else if (tag == Tag.InSupply || tag == Tag.SuppliedForTurn)
		{
			Callable.From(HideOutOfSupply).CallDeferred();
		}
		else if (tag == Tag.OutOfSupply || tag == Tag.SuppliedForTurn)
		{
			Callable.From(ShowOutOfSupply).CallDeferred();
		}
		else if (tag == Tag.Immune)
		{
			Callable.From(ProtectedNode.Show).CallDeferred();
		}
	}

	private void OnTagRemoved(Tag tag, Faction faction)
	{
		if (tag == Tag.Clickable)
		{
			Callable.From(SetUnclickable).CallDeferred();
		}
		else if (tag == Tag.PreviewTarget)
		{
			Callable.From(SetPreviewTarget).CallDeferred();
		}
		else if (tag == Tag.FocusTarget)
		{
			Callable.From(SetFocusTarget).CallDeferred();
		}
		else if ((tag == Tag.InSupply || tag == Tag.SuppliedForTurn) && !UnitState.InSupply)
		{
			Callable.From(ShowOutOfSupply).CallDeferred();
		}
		else if ((tag == Tag.OutOfSupply || tag == Tag.SuppliedForTurn) && UnitState.InSupply)
		{
			Callable.From(HideOutOfSupply).CallDeferred();
		}
		else if (tag == Tag.Immune)
		{
			Callable.From(ProtectedNode.Hide).CallDeferred();
		}
		
	}

	private void OnClickableSprite3DMouseLeftClickOpaque(ClickableSprite3D sprite)
	{
		EventBus.Emit(EventBus.SignalName.UnitClicked, this.UnitState.Id);
	}
}
