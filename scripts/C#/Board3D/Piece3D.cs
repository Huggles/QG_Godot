using Godot;
using System.Linq;

/// <summary>
/// One unit on the 3D board. It copies its <see cref="UnitScene"/> every frame, animations included, so
/// deploys, moves and removals need no 3D versions of their own.
/// </summary>
public partial class Piece3D : Node3D
{
    public const float FlightHeight = 0.55f;
    private const float CoinRadius = 0.5f;
    private const float HaloSize = 1.6f; // times the coin
    private static readonly Color TargetGlow = new(1f, 0.78f, 0.2f);
    private const float CoinBelowPlane = 0.2f;
    private const float BodyReach = 0.3f; // how far from its middle the unit itself takes the mouse
    private const float FactionTint = 0.04f; // how much of its faction color a unit's own paint takes on; the markings and the coin carry the rest
    private static readonly Color UnitPaint = new(0.42f, 0.43f, 0.35f);
    private const float PlaneScale = 0.8f; // in 2D an air force and its target are drawn smaller too
    private const float DropScale = 4f; // the 2D drop is 40px, too low to read from a tilted camera
    private static readonly StringName Burn = "burn", Sink = "sink", Albedo = "albedo", NoiseOffset = "noise_offset",
        CoinPaint = "paint", BorderColor = "border_color", BorderGlow = "border_glow", BorderLayers = "border_layers", HaloColor = "color", HaloStrength = "strength";

    private static readonly Shader PieceShader = GD.Load<Shader>("res://assets/materials/shaders/Piece3D.gdshader");
    private static readonly Shader OutlineShader = GD.Load<Shader>("res://assets/materials/shaders/Piece3DOutline.gdshader");
    private static readonly Shader CoinShader = GD.Load<Shader>("res://assets/materials/shaders/Coin3D.gdshader");
    private static readonly Shader HaloShader = GD.Load<Shader>("res://assets/materials/shaders/CoinHalo3D.gdshader");
    private static readonly Color Fittings = new(0.13f, 0.13f, 0.12f);

    public UnitScene Unit { get; private set; }

    private MeshInstance3D _body;
    private ShaderMaterial[] _materials; // one per mesh surface: paint, fittings, trim, markings, outline
    private Color _paint;
    private float _burnt;
    private MeshInstance3D _coin; // shows the faction, and glows while the unit is a target
    private ShaderMaterial _coinMaterial, _haloMaterial;
    private MeshInstance3D _halo;
    private Sprite3D _outOfSupply, _protected;
    private Label3D _score;

    public static Piece3D Create(UnitScene unit)
    {
        Piece3D piece = new() { Unit = unit, Name = unit.Name };
        piece._body = new MeshInstance3D { Mesh = PieceMeshes.For(unit.UnitType), RotationDegrees = new Vector3(0, 18, 0) };
        piece._materials = new Shader[] { PieceShader, PieceShader, PieceShader, PieceShader, OutlineShader }.Select(shader => new ShaderMaterial { Shader = shader }).ToArray();
        for (int i = 0; i < piece._materials.Length; i++) piece._body.SetSurfaceOverrideMaterial(i, piece._materials[i]);
        piece._materials[1].SetShaderParameter(Albedo, Fittings);
        piece._body.Layers = Board3D.PieceLayer;
        piece.AddChild(piece._body);

        piece.AddCoin();
        piece._outOfSupply = Icon(unit.OutOfSupplyNode.Texture, 0.34f);
        piece._protected = Icon(unit.ProtectedNode.Texture, 0.34f);
        piece._score = Board3D.MakeLabel(50, 25);
        foreach (Node3D child in new Node3D[] { piece._outOfSupply, piece._protected, piece._score }) piece.AddChild(child);
        return piece;
    }

    private void AddCoin()
    {
        _coinMaterial = new ShaderMaterial { Shader = CoinShader };
        _coin = new MeshInstance3D { Mesh = PieceMeshes.Coin, Layers = Board3D.PieceLayer, MaterialOverride = _coinMaterial };
        _coin.Scale = new Vector3(MarkerRadius, 1, MarkerRadius);
        _coin.RotationDegrees = new Vector3(0.7f, 0, 0.7f); // too little to see; keeps the faces of overlapping coins apart
        AddChild(_coin);

        _haloMaterial = new ShaderMaterial { Shader = HaloShader, RenderPriority = 2 }; // over the icons on the ground
        _halo = new MeshInstance3D
        {
            Mesh = new PlaneMesh { Size = Vector2.One * 2 * HaloSize },
            Position = new Vector3(0, PieceMeshes.CoinHeight * 0.6f, 0),
            MaterialOverride = _haloMaterial,
            Layers = Board3D.PieceLayer,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Visible = false,
        };
        _coin.AddChild(_halo);
    }

    private static Sprite3D Icon(Texture2D texture, float size) => new()
    {
        Texture = texture,
        PixelSize = size / Mathf.Max(texture.GetWidth(), texture.GetHeight()),
        Billboard = BaseMaterial3D.BillboardModeEnum.Enabled,
        NoDepthTest = true,
        RenderPriority = 5,
        Visible = false,
    };

    public bool IsClickable => Visible && Unit.UnitState.Tags.Has(Tag.Clickable, Faction.ALL);

    public void Mirror(Board3D board, bool hovered)
    {
        Visible = Unit.IsVisibleInTree();
        if (!Visible) return;

        Sprite2D sprite = Unit.UnitSpriteNode;
        ShaderMaterial shader = sprite.Material as ShaderMaterial;
        float burnt = shader?.GetShaderParameter(Burn).AsSingle() ?? 0f;
        float sunk = shader?.GetShaderParameter(Sink).AsSingle() ?? 0f;

        Position = board.ToWorld(Unit.GlobalPosition) + new Vector3(0, Unit.IsAirForce ? FlightHeight * (1 - burnt * burnt) : 0, 0);
        float lift = Mathf.Max(0, -sprite.Position.Y) * DropScale * BoardTerrain.Unit;
        float raised = lift - sunk * 0.6f, ground = CoinHeight(board);
        _coin.Position = new Vector3(0, ground + raised, 0);
        _body.Position = new Vector3(0, raised + (Unit.IsAirForce ? 0 : ground + PieceMeshes.CoinHeight), 0);
        MarkTarget(hovered);
        _body.Rotation = new Vector3(0, _body.Rotation.Y, -sprite.Rotation * 2f);
        _body.Scale = Vector3.One * (Unit.IsAirForce ? PlaneScale : 0.92f);
        SetBurn(burnt);
        SetPaint(Unit.OutOfSupplyNode.Visible ? OutOfSupplyDarkness() : 0f);

        float blink = 0.55f + 0.45f * Mathf.Sin(Time.GetTicksMsec() * 0.006f);
        _outOfSupply.Visible = Unit.OutOfSupplyNode.Visible;
        _outOfSupply.Position = new Vector3(0.3f, 0.75f, 0);
        _outOfSupply.Modulate = Colors.White with { A = blink };
        _protected.Visible = Unit.ProtectedNode.Visible;
        _protected.Position = new Vector3(-0.3f, 0.75f, 0);
        board.CopyLabel(Unit.GetNode<Label>("%VpScoreLabel"), _score, this);
    }

    /// <summary>The light round a target's coin, pulsing, and green under the mouse.</summary>
    private void MarkTarget(bool hovered)
    {
        ClickableTextureRect target = Unit.TargetSprite;
        bool marked = target.Visible, focusOnly = target.VisibilityLayer != WorldMirrorViewport.WorldLayer; // a mark for the focus view alone
        if (focusOnly) hovered = false;
        float wave = 0.5f + 0.5f * Mathf.Sin(Time.GetTicksMsec() * 0.004f);
        Color light = hovered ? ClickableTextureRect.HoverColor : TargetGlow;
        float border = !marked ? 0 : hovered ? 1 : 0.5f + 0.5f * wave;
        _coinMaterial.SetShaderParameter(BorderColor, light);
        _coinMaterial.SetShaderParameter(BorderGlow, border);
        _coinMaterial.SetShaderParameter(BorderLayers, focusOnly ? Board3D.FocusViewLayer : Board3D.PieceLayer);
        _halo.Visible = marked;
        _halo.Layers = focusOnly ? Board3D.FocusViewLayer : Board3D.PieceLayer;
        _haloMaterial.SetShaderParameter(HaloColor, light);
        _haloMaterial.SetShaderParameter(HaloStrength, border);
    }

    /// <summary>Where the coin lies: on the highest ground under it, or a slope would swallow part of it. A plane's hangs just below the plane.</summary>
    private float CoinHeight(Board3D board)
    {
        if (Unit.IsAirForce) return -CoinBelowPlane;
        float height = 0;
        for (int i = 0; i < 8; i++)
        {
            Vector2 rim = Vector2.FromAngle(Mathf.Tau * i / 8) * MarkerRadius / BoardTerrain.Unit;
            height = Mathf.Max(height, board.ToWorld(Unit.GlobalPosition + rim).Y - Position.Y);
        }
        return height;
    }

    /// <summary>The slow darkening of OutOfSupply.gdshader, in step for every piece.</summary>
    private static float OutOfSupplyDarkness()
    {
        const float cycle = 6f, dark = 0.35f, fade = 0.15f, darkness = 0.45f;
        float t = Time.GetTicksMsec() / 1000f % cycle / cycle;
        return darkness * Mathf.SmoothStep(0, fade, t) * (1 - Mathf.SmoothStep(dark - fade, dark, t));
    }

    private void SetPaint(float darkness)
    {
        Color color = Unit.FactionData.FactionColor.Darkened(darkness);
        if (color == _paint) return;
        _paint = color;
        _coinMaterial.SetShaderParameter(CoinPaint, color);
        Color own = UnitPaint.Lerp(Unit.FactionData.FactionColor, FactionTint).Darkened(darkness);
        _materials[0].SetShaderParameter(Albedo, own);
        _materials[2].SetShaderParameter(Albedo, own.Darkened(0.35f));
        _materials[3].SetShaderParameter(Albedo, MarkingColor(Unit.FactionData.FactionColor).Darkened(darkness));
    }

    /// <summary>
    /// A muted, military take on the faction's color, which also stands out from the coin. Gray goes dark, or it would
    /// pass for unit paint; near-white is only lightened.
    /// </summary>
    private static Color MarkingColor(Color faction) => faction.S switch
    {
        < 0.08f => faction.Darkened(0.6f),
        < 0.3f => faction.Lightened(0.22f),
        _ => Color.FromHsv(faction.H, faction.S * 0.74f, Mathf.Lerp(faction.V, 0.46f, 0.65f)),
    };

    /// <summary>Eats the piece away as <paramref name="burnt"/> goes from 0 to 1, each time in a different pattern.</summary>
    private void SetBurn(float burnt)
    {
        if (burnt == _burnt) return;
        Vector3 pattern = new(GD.Randf() * 100, GD.Randf() * 100, GD.Randf() * 100);
        foreach (ShaderMaterial material in _materials.Append(_coinMaterial))
        {
            if (_burnt == 0) material.SetShaderParameter(NoiseOffset, pattern);
            material.SetShaderParameter(Burn, burnt);
        }
        _burnt = burnt;
    }

    private float MarkerRadius => CoinRadius * (Unit.IsAirForce ? PlaneScale : 1f);

    /// <summary>Distance along the ray to this unit or the coin under it, or null when it misses both.</summary>
    public float? HitBy(Vector3 origin, Vector3 direction)
    {
        Vector3 middle = _body.GlobalPosition + new Vector3(0, Unit.IsAirForce ? 0 : 0.2f, 0);
        float along = (middle - origin).Dot(direction);
        if (along > 0 && (origin + direction * along).DistanceTo(middle) <= BodyReach) return along;

        Vector3 face = _coin.GlobalPosition + new Vector3(0, PieceMeshes.CoinHeight, 0);
        if (direction.Y >= -0.01f) return null;
        along = (face.Y - origin.Y) / direction.Y;
        return along > 0 && (origin + direction * along).DistanceTo(face) <= MarkerRadius ? along : null;
    }
}
