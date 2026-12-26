using Godot;
using System.Linq;

/// <summary>
/// One unit on the 3D board. It copies its <see cref="UnitScene"/> every frame, animations included, so
/// deploys, moves and removals need no 3D versions of their own.
/// </summary>
public partial class Piece3D : Node3D
{
    public const float FlightHeight = 0.55f;
    private const float DropScale = 4f; // the 2D drop is 40px, too low to read from a tilted camera
    private static readonly StringName Burn = "burn", Sink = "sink", Albedo = "albedo", NoiseOffset = "noise_offset";
    private static readonly Vector3 PickSize = new(1.0f, 0.75f, 0.6f);

    private static readonly Shader PieceShader = GD.Load<Shader>("res://assets/materials/shaders/Piece3D.gdshader");
    private static readonly Shader OutlineShader = GD.Load<Shader>("res://assets/materials/shaders/Piece3DOutline.gdshader");
    private static readonly Color Fittings = new(0.13f, 0.13f, 0.12f);

    public UnitScene Unit { get; private set; }

    private MeshInstance3D _body;
    private ShaderMaterial[] _materials; // one per mesh surface: paint, fittings, trim, outline
    private Color _paint;
    private float _burnt;
    private Sprite3D _marker, _outOfSupply, _protected;
    private Label3D _score;

    public static Piece3D Create(UnitScene unit)
    {
        Piece3D piece = new() { Unit = unit, Name = unit.Name };
        piece._body = new MeshInstance3D { Mesh = PieceMeshes.For(unit.UnitType), RotationDegrees = new Vector3(0, 18, 0) };
        piece._materials = new Shader[] { PieceShader, PieceShader, PieceShader, OutlineShader }.Select(shader => new ShaderMaterial { Shader = shader }).ToArray();
        for (int i = 0; i < piece._materials.Length; i++) piece._body.SetSurfaceOverrideMaterial(i, piece._materials[i]);
        piece._materials[1].SetShaderParameter(Albedo, Fittings);
        piece._body.Layers = Board3D.PieceLayer;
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

        Position = board.ToWorld(Unit.GlobalPosition) + new Vector3(0, Unit.IsAirForce ? FlightHeight * (1 - burnt * burnt) : 0, 0);
        float lift = Mathf.Max(0, -sprite.Position.Y) * DropScale * BoardTerrain.Unit;
        _body.Position = new Vector3(0, lift - sunk * 0.6f, 0);
        _body.Rotation = new Vector3(0, _body.Rotation.Y, -sprite.Rotation * 2f);
        _body.Scale = Vector3.One * (Unit.IsAirForce ? 0.8f : 0.92f);
        SetBurn(burnt);
        SetPaint(Unit.FactionData.FactionColor.Darkened(Unit.OutOfSupplyNode.Visible ? OutOfSupplyDarkness() : 0f));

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

    /// <summary>The slow darkening of OutOfSupply.gdshader, in step for every piece.</summary>
    private static float OutOfSupplyDarkness()
    {
        const float cycle = 6f, dark = 0.35f, fade = 0.15f, darkness = 0.45f;
        float t = Time.GetTicksMsec() / 1000f % cycle / cycle;
        return darkness * Mathf.SmoothStep(0, fade, t) * (1 - Mathf.SmoothStep(dark - fade, dark, t));
    }

    private void SetPaint(Color color)
    {
        if (color == _paint) return;
        _paint = color;
        _materials[0].SetShaderParameter(Albedo, color);
        _materials[2].SetShaderParameter(Albedo, color.Darkened(0.35f));
    }

    /// <summary>Eats the piece away as <paramref name="burnt"/> goes from 0 to 1, each time in a different pattern.</summary>
    private void SetBurn(float burnt)
    {
        if (burnt == _burnt) return;
        Vector3 pattern = new(GD.Randf() * 100, GD.Randf() * 100, GD.Randf() * 100);
        foreach (ShaderMaterial material in _materials)
        {
            if (_burnt == 0) material.SetShaderParameter(NoiseOffset, pattern);
            material.SetShaderParameter(Burn, burnt);
        }
        _burnt = burnt;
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
