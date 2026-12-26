using Godot;

/// <summary>
/// One unit on the 3D board. It copies its <see cref="UnitScene"/> every frame, animations included, so
/// deploys, moves and removals need no 3D versions of their own.
/// </summary>
public partial class Piece3D : Node3D
{
    private const float FlightHeight = 0.55f;
    private const float DropScale = 4f; // the 2D drop is 40px, too low to read from a tilted camera
    private static readonly StringName Burn = "burn", Sink = "sink";
    private static readonly Vector3 PickSize = new(1.0f, 0.75f, 0.6f);

    // The black shell round each piece, so it stands out on ground of its own color.
    private static StandardMaterial3D Outline => new()
    {
        AlbedoColor = Colors.Black,
        ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
        CullMode = BaseMaterial3D.CullModeEnum.Front,
        Grow = true,
        GrowAmount = 0.013f,
    };

    public UnitScene Unit { get; private set; }

    private MeshInstance3D _body;
    private StandardMaterial3D _paint, _trim;
    private Sprite3D _marker, _outOfSupply, _protected;
    private Label3D _score;

    public static Piece3D Create(UnitScene unit)
    {
        Piece3D piece = new() { Unit = unit, Name = unit.Name };
        piece._paint = new StandardMaterial3D { Roughness = 0.55f, Metallic = 0.1f };
        piece._trim = new StandardMaterial3D { Roughness = 0.65f };
        piece._body = new MeshInstance3D { Mesh = PieceMeshes.For(unit.UnitType), RotationDegrees = new Vector3(0, 18, 0) };
        piece._body.SetSurfaceOverrideMaterial(0, piece._paint);
        piece._body.SetSurfaceOverrideMaterial(1, new StandardMaterial3D { AlbedoColor = new Color(0.13f, 0.13f, 0.12f), Roughness = 0.7f });
        piece._body.SetSurfaceOverrideMaterial(2, piece._trim);
        piece._body.SetSurfaceOverrideMaterial(3, Outline);
        piece.AddChild(piece._body);

        piece._marker = Icon(unit.TargetSprite.Texture, 1.15f);
        piece._outOfSupply = Icon(unit.OutOfSupplyNode.Texture, 0.34f);
        piece._protected = Icon(unit.ProtectedNode.Texture, 0.34f);
        piece._score = Board3D.MakeLabel(50, 25);
        foreach (Node3D child in new Node3D[] { piece._marker, piece._outOfSupply, piece._protected, piece._score }) piece.AddChild(child);
        return piece;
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

        Position = board.ToWorld(Unit.GlobalPosition) + new Vector3(0, Unit.IsAirForce ? FlightHeight : 0, 0);
        float lift = Mathf.Max(0, -sprite.Position.Y) * DropScale * BoardTerrain.Unit;
        _body.Position = new Vector3(0, lift - sunk * 0.6f, 0);
        _body.Rotation = new Vector3(0, _body.Rotation.Y, -sprite.Rotation * 2f);
        _body.Scale = Vector3.One * (Unit.IsAirForce ? 0.8f : 0.92f) * Mathf.Max(1 - burnt, 0.01f);
        _paint.AlbedoColor = Unit.FactionData.FactionColor.Lerp(Colors.Black, Mathf.Min(burnt * 1.5f, 0.9f));
        _trim.AlbedoColor = _paint.AlbedoColor.Darkened(0.35f);

        ClickableTextureRect target = Unit.TargetSprite;
        _marker.Visible = target.Visible && target.VisibilityLayer == WorldMirrorViewport.WorldLayer;
        _marker.Modulate = hovered ? ClickableTextureRect.HoverColor : target.Modulate;
        _marker.Position = new Vector3(0, 0.25f, 0);

        float blink = 0.55f + 0.45f * Mathf.Sin(Time.GetTicksMsec() * 0.006f);
        _outOfSupply.Visible = Unit.OutOfSupplyNode.Visible;
        _outOfSupply.Position = new Vector3(0.3f, 0.75f, 0);
        _outOfSupply.Modulate = Colors.White with { A = blink };
        _protected.Visible = Unit.ProtectedNode.Visible;
        _protected.Position = new Vector3(-0.3f, 0.75f, 0);
        board.CopyLabel(Unit.GetNode<Label>("%VpScoreLabel"), _score, this);
    }

    /// <summary>Distance along the ray to this piece, or null when it misses.</summary>
    public float? HitBy(Vector3 origin, Vector3 direction)
    {
        // Slab test against the axis-aligned pick box.
        Vector3 low = GlobalPosition - new Vector3(PickSize.X / 2, 0.02f, PickSize.Z / 2);
        Vector3 a = (low - origin) / direction, b = (low + PickSize - origin) / direction;
        float enter = Mathf.Max(Mathf.Max(Mathf.Min(a.X, b.X), Mathf.Min(a.Y, b.Y)), Mathf.Min(a.Z, b.Z));
        float leave = Mathf.Min(Mathf.Min(Mathf.Max(a.X, b.X), Mathf.Max(a.Y, b.Y)), Mathf.Max(a.Z, b.Z));
        return enter <= leave && leave > 0 ? enter : null;
    }
}
