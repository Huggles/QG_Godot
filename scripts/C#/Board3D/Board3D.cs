using Godot;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// Draws the board in 3D while <see cref="GameSettings.ShowBoard3D"/> is on. The 2D board keeps running
/// undrawn and stays the source of truth: this node copies its camera, pieces and markers every frame, and
/// passes hover and clicks back to it. Nothing 3D exists while the setting is off.
/// </summary>
public partial class Board3D : Node3D
{
    private const int HolderRow = 4, HolderRows = 6, PaletteRows = HolderRow + HolderRows; // see Board3DShared.gdshaderinc
    private const float FieldOfView = 40f;
    private const float CameraEase = 14f;
    private const float LabelFullSizeZoom = 0.6f;
    private const float CloudTop = 2.2f;                      // CLOUD_BASE + CLOUD_DEPTH in Clouds3D.gdshaderinc
    private const float CloudsFar = 0.36f, CloudsNear = 0.2f;  // opacity zoomed out, and close up where they would hide pieces
    private const float CloudsCover = 0.785f, NoCloudsCover = 10f; // noise level a cloud starts at
    private const float CloudShade = 0.28f;
    private const float CloudsLeave = 4f, CloudsReturn = 1.2f; // fade per second, around a visit
    private static readonly Color NobodyColor = new(0.16f, 0.17f, 0.17f); // the tactical view of unoccupied ground
    private static readonly Vector3 SunAngle = new(-48, -38, 0);
    private const float TopGap = 0.02f, IntroTopGap = 0.10f; // part of the screen left above the frame; the intro covers more with its black bar

    /// <summary>Render layers: ripples are painted on the ground but not on the pieces. The last two each show in one view only.</summary>
    public const uint GroundLayer = 1, PieceLayer = 2, MainViewLayer = 4, FocusViewLayer = 8;
    private const uint AllLayers = 0xFFFFF;
    private const float FocusTilt = 30f; // degrees, steady: the focus view never zooms

    private static Board3D _active;
    /// <summary>The 3D board when it is what the player sees, else null.</summary>
    public static Board3D Active => IsInstanceValid(_active) ? _active : null;

    private Node3D _content;
    private Camera3D _camera;
    private ShaderMaterial _water;
    private ShaderMaterial _clouds;
    private MeshInstance3D _cloudLayer;
    private readonly List<ShaderMaterial> _cloudShaded = new(); // land and water, which show the shadows
    private bool? _cloudsOn;
    private float _cloudFade = 1; // 0 while a visit has the clouds out of the way
    private BoardTerrain _terrain;
    private BoardLook _look; // what is built now
    private Vector2 _mapOrigin;
    private List<CountryView> _countries;
    private readonly Dictionary<UnitScene, Piece3D> _pieces = new();

    private Image _paletteImage;
    private ImageTexture _palette;
    private double _stripesDue;

    private CountryScene _hoveredCountry;
    private Piece3D _hoveredPiece;
    private Vector2 _eye;
    private float _zoom, _frameNorth;
    private float? _visitTiltZoom; // set during a visit: the zoom whose tilt is kept

    /// <summary>What is drawn over a country's ground, each copied from its 2D node.</summary>
    private sealed record CountryView(CountryScene Scene, Label3D Name, Label3D FocusName, Label3D Score, Sprite3D Star, Sprite3D Home, Sprite3D Strait);

    public override void _Ready()
    {
        if (GameContext.IsHeadless) SetProcess(false);
        SetProcessUnhandledInput(false);
    }

    public override void _ExitTree()
    {
        if (_content != null) TearDown();
    }

    public override void _Process(double delta)
    {
        if (_content != null && _look != GameSettings.BoardLook) TearDown(); // built anew right below
        if (GameSettings.ShowBoard3D != (_content != null))
        {
            if (_content != null) TearDown();
            else if (IsBoardReady()) Build();
        }
        if (_content == null) return;

        FollowCamera((float)delta);
        bool effects = GameSettings.Detail == GraphicalDetail.High;
        ShowClouds(effects);
        FadeClouds((float)delta);
        _water.SetShaderParameter("waves", effects);
        UpdateHover();
        MirrorPieces();
        MirrorCountries(delta);
    }

    // ── Coordinates ──────────────────────────────────────────────────────────

    /// <summary>A 2D board point (global) on the 3D ground, or on the water where there is none.</summary>
    public Vector3 ToWorld(Vector2 boardPoint)
    {
        Vector2 at = boardPoint - _mapOrigin;
        return new Vector3(at.X * BoardTerrain.Unit, Mathf.Max(0, _terrain.HeightAt(at)), at.Y * BoardTerrain.Unit);
    }

    public Vector2 ToScreen(Vector2 boardPoint) => _camera.UnprojectPosition(ToWorld(boardPoint));

    /// <summary>The 2D board point seen at a point on the screen, taking the board as flat.</summary>
    public Vector2 BoardPointAt(Vector2 screen)
    {
        Vector3 origin = _camera.ProjectRayOrigin(screen), direction = _camera.ProjectRayNormal(screen);
        Vector3 ground = origin + direction * (origin.Y / Mathf.Max(-direction.Y, 0.05f));
        return new Vector2(ground.X, ground.Z) / BoardTerrain.Unit + _mapOrigin;
    }

    /// <summary>Puts an effect over a 2D board point, so many units above the ground there. It goes when the 3D board does.</summary>
    public void Place(Node3D effect, Vector2 boardPoint, float above)
    {
        // Placed before it enters the tree: a burst releases all its particles right then.
        effect.Position = ToWorld(boardPoint) + new Vector3(0, above, 0);
        _content.AddChild(effect);
    }

    // ── Building ─────────────────────────────────────────────────────────────

    private static bool IsBoardReady()
    {
        int spawned = NodeUtilities.Instance.CountriesNode?.GetChildCount() ?? 0;
        return spawned > 0 && spawned == MultiplayerSession.Instance?.GameState?.CountryStates.Count
            && InputManager.Current?.Camera != null && MapNode.Size.X > 0;
    }

    private static TextureRect MapNode => NodeUtilities.Instance.WorldNode.GetNode<TextureRect>("%WorldSprite");

    private void Build()
    {
        ulong started = Time.GetTicksMsec();
        TextureRect map = MapNode;
        List<CountryScene> scenes = NodeUtilities.Instance.CountriesNode.GetChildren().OfType<CountryScene>().ToList();
        _mapOrigin = map.GlobalPosition;
        _look = GameSettings.BoardLook;
        _terrain = new BoardTerrain(scenes, map.Texture, _mapOrigin, map.Size, _look == BoardLook.Realistic);
        _paletteImage = Image.CreateEmpty(scenes.Max(s => s.CountryId) + 2, PaletteRows, false, Image.Format.Rgba8);
        _palette = ImageTexture.CreateFromImage(_paletteImage);

        _content = new Node3D { Name = "Content" };
        AddChild(_content);
        AddSurfaces(map.Texture);
        AddFrame();
        AddLight();
        _camera = new Camera3D { Fov = FieldOfView, Near = 0.1f, Far = 400f, CullMask = AllLayers & ~FocusViewLayer };
        _content.AddChild(_camera);
        _camera.MakeCurrent();
        _countries = scenes.Select(AddCountry).ToList();
        _zoom = 0;
        _visitTiltZoom = null;
        _stripesDue = 0;
        ShowFlatBoard(false);
        _active = this;
        // The phone may pan past the north limit, but the board opens on it.
        Camera2D source = InputManager.Current.Camera;
        source.GlobalPosition = source.GlobalPosition with { Y = Mathf.Max(source.GlobalPosition.Y, NorthLimit(source.Zoom.Y, false)) };
        foreach (CountryScene scene in scenes) scene.MirrorSmoke();
        SetProcessUnhandledInput(true);
        DebugUtilities.PrintPeer($"Board3D built in {Time.GetTicksMsec() - started} ms");
    }

    private void TearDown()
    {
        Hover(null, null);
        SetProcessUnhandledInput(false);
        if (_active == this) _active = null;
        ShowFlatBoard(true);
        _pieces.Clear();
        _content.QueueFree();
        _content = null;
        _countries = null;
        _terrain = null;
        _water = null;
        _clouds = null;
        _cloudLayer = null;
        _cloudShaded.Clear();
        _cloudsOn = null;
        _cloudFade = 1;
    }

    /// <summary>Hides the 2D board from the main window and stops it taking the mouse.</summary>
    private void ShowFlatBoard(bool shown)
    {
        Viewport main = GetViewport();
        main.Msaa3D = shown ? Viewport.Msaa.Disabled : Viewport.Msaa.Msaa4X;
        main.CanvasCullMask = shown
            ? main.CanvasCullMask | WorldMirrorViewport.BoardRootLayer
            : main.CanvasCullMask & ~WorldMirrorViewport.BoardRootLayer;
        Control board = NodeUtilities.Instance.BoardNode;
        if (board == null) return;
        board.VisibilityLayer = shown ? WorldMirrorViewport.WorldLayer : WorldMirrorViewport.BoardRootLayer;
        board.MouseBehaviorRecursive = shown ? Control.MouseBehaviorRecursiveEnum.Inherited : Control.MouseBehaviorRecursiveEnum.Disabled;
    }

    private void AddSurfaces(Texture2D map)
    {
        Texture2D painted = _terrain.Landscape == null ? Mipmapped(map) : null;
        Texture2D waves = new NoiseTexture2D
        {
            Width = 256, Height = 256, Seamless = true, AsNormalMap = true, GenerateMipmaps = true, BumpStrength = 6f,
            Noise = new FastNoiseLite { Frequency = 0.02f, FractalOctaves = 3 },
        };
        Texture2D cloudNoise = new NoiseTexture2D
        {
            Width = 512, Height = 512, Seamless = true, GenerateMipmaps = true,
            Noise = new FastNoiseLite { NoiseType = FastNoiseLite.NoiseTypeEnum.SimplexSmooth, Frequency = 0.008f, FractalOctaves = 5 },
        };
        Vector3 sun = Basis.FromEuler(SunAngle * Mathf.Pi / 180) * Vector3.Forward;
        Vector2 sunShift = new Vector2(sun.X, sun.Z) / -sun.Y;
        ShaderMaterial Surface(bool water)
        {
            ShaderMaterial material = new();
            if (_terrain.Landscape is { } landscape)
            {
                material.Shader = GD.Load<Shader>("res://assets/materials/shaders/Board3DRealistic.gdshader");
                material.SetShaderParameter("id_map", landscape.OwnerMap);
                material.SetShaderParameter("field_map", landscape.FieldMap);
                material.SetShaderParameter("ground_map", landscape.GroundMap);
                material.SetShaderParameter("forest_map", landscape.ForestMap);
            }
            else
            {
                material.Shader = GD.Load<Shader>("res://assets/materials/shaders/Board3DSurface.gdshader");
                material.SetShaderParameter("map_texture", painted);
                material.SetShaderParameter("id_map", _terrain.IdMap);
                material.SetShaderParameter("border_map", _terrain.BorderMap);
                material.SetShaderParameter("is_water", water);
            }
            material.SetShaderParameter("palette", _palette);
            material.SetShaderParameter("wave_normals", waves);
            material.SetShaderParameter("map_size", _terrain.MapSize);
            material.SetShaderParameter("cloud_noise", cloudNoise);
            material.SetShaderParameter("sun_shift", sunShift);
            _cloudShaded.Add(material);
            return material;
        }

        Vector2 size = _terrain.MapSize * BoardTerrain.Unit;
        _content.AddChild(new MeshInstance3D { Name = "Land", Mesh = _terrain.BuildLandMesh(), MaterialOverride = Surface(false) });
        _water = Surface(true);
        _content.AddChild(new MeshInstance3D
        {
            Name = "Water",
            Mesh = new PlaneMesh { Size = size },
            Position = new Vector3(size.X / 2, 0, size.Y / 2),
            MaterialOverride = _water,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
        });

        // Drawn after the icons on the ground, before the names.
        _clouds = new ShaderMaterial { Shader = GD.Load<Shader>("res://assets/materials/shaders/Clouds3D.gdshader"), RenderPriority = 5 };
        _clouds.SetShaderParameter("cloud_noise", cloudNoise);
        _clouds.SetShaderParameter("sun_shift", sunShift);
        _clouds.SetShaderParameter("board_size", size);
        _cloudLayer = new MeshInstance3D
        {
            Name = "Clouds",
            Mesh = new PlaneMesh { Size = size },
            Position = new Vector3(size.X / 2, CloudTop, size.Y / 2),
            MaterialOverride = _clouds,
            Layers = MainViewLayer,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
        };
        _content.AddChild(_cloudLayer);
    }

    /// <summary>Clears the sky while an animation shows a country, so a battle or a new unit is in full view.</summary>
    private void FadeClouds(float delta)
    {
        _cloudFade = Mathf.MoveToward(_cloudFade, IsVisiting ? 0 : 1, (IsVisiting ? CloudsLeave : CloudsReturn) * delta);
        float shown = Mathf.SmoothStep(0, 1, _cloudFade);
        _clouds.SetShaderParameter("opacity", shown * Mathf.Lerp(CloudsFar, CloudsNear, Mathf.SmoothStep(0.4f, 1.2f, _zoom)));
        foreach (ShaderMaterial material in _cloudShaded) material.SetShaderParameter("cloud_shade", CloudShade * shown);
    }

    /// <summary>Shows or hides the clouds, and their shadows.</summary>
    private void ShowClouds(bool on)
    {
        if (on == _cloudsOn) return;
        _cloudsOn = on;
        _cloudLayer.Visible = on;
        float cover = on ? CloudsCover : NoCloudsCover;
        foreach (ShaderMaterial material in _cloudShaded.Append(_clouds)) material.SetShaderParameter("cloud_cover", cover);
    }

    /// <summary>The 2D board's painted frame as a raised rim, laid out like its nine-patch, standing on a dark table.</summary>
    private void AddFrame()
    {
        const float top = 0.27f, foot = -0.5f, slant = 0.25f;
        NinePatchRect art = NodeUtilities.Instance.BoardFrameNode.GetNode<NinePatchRect>("NinePatchRect");
        Vector2 texture = art.Texture.GetSize();
        Rect2 outer = NodeUtilities.Instance.BoardFrameBounds.Value;
        outer.Position -= _mapOrigin;
        _frameNorth = outer.Position.Y + _mapOrigin.Y;
        List<(float At, float From, float To)> across = Slices(outer.Size.X, texture.X, art.PatchMarginLeft, art.PatchMarginRight);
        List<(float At, float From, float To)> down = Slices(outer.Size.Y, texture.Y, art.PatchMarginTop, art.PatchMarginBottom);

        SurfaceTool face = new(), sides = new();
        face.Begin(Mesh.PrimitiveType.Triangles);
        for (int row = 0; row < down.Count - 1; row++)
            for (int column = 0; column < across.Count - 1; column++)
            {
                bool middle = row > 0 && row < down.Count - 2 && column > 0 && column < across.Count - 2;
                if (middle) continue;
                Vector3 Corner(int i) => Lift(outer.Position + new Vector2(across[column + i % 2].At, down[row + i / 2].At), top);
                Vector2 Paint(int i) => new Vector2(i % 2 == 0 ? across[column].From : across[column].To, i / 2 == 0 ? down[row].From : down[row].To) / texture;
                foreach (int i in new[] { 0, 1, 2, 1, 3, 2 })
                {
                    face.SetNormal(Vector3.Up);
                    face.SetUV(Paint(i));
                    face.AddVertex(Corner(i));
                }
            }

        sides.Begin(Mesh.PrimitiveType.Triangles);
        AddWall(sides, outer, top, outer.Grow(slant / BoardTerrain.Unit), foot);
        Rect2 inner = new(Vector2.Zero, _terrain.MapSize);
        AddWall(sides, inner, foot, inner, top);

        StandardMaterial3D painted = new()
        {
            AlbedoTexture = Mipmapped(art.Texture),
            TextureFilter = BaseMaterial3D.TextureFilterEnum.LinearWithMipmapsAnisotropic,
            Transparency = BaseMaterial3D.TransparencyEnum.AlphaScissor,
            AlphaScissorThreshold = 0.4f,
            Roughness = 0.8f,
        };
        StandardMaterial3D metal = new() { AlbedoColor = new Color(0.10f, 0.085f, 0.055f), Roughness = 0.8f, CullMode = BaseMaterial3D.CullModeEnum.Disabled };
        StandardMaterial3D table = new() { AlbedoColor = new Color(0.012f, 0.011f, 0.010f), Roughness = 1f, MetallicSpecular = 0.1f };
        _content.AddChild(new MeshInstance3D { Name = "Frame", Mesh = face.Commit(), MaterialOverride = painted });
        _content.AddChild(new MeshInstance3D { Name = "FrameSides", Mesh = sides.Commit(), MaterialOverride = metal });
        Vector2 center = _terrain.MapSize / 2 * BoardTerrain.Unit;
        _content.AddChild(new MeshInstance3D { Name = "Table", Mesh = new PlaneMesh { Size = new Vector2(400, 400) }, Position = new Vector3(center.X, foot, center.Y), MaterialOverride = table });
    }

    /// <summary>Where a nine-patch cuts one axis (map pixels), and the texture pixels each cut starts and ends on; the middle repeats whole.</summary>
    private static List<(float At, float From, float To)> Slices(float length, float texture, float near, float far)
    {
        float span = length - near - far, tile = texture - near - far;
        int count = Mathf.Max(1, Mathf.RoundToInt(span / tile));
        List<(float, float, float)> cuts = new() { (0, 0, near) };
        for (int i = 0; i < count; i++) cuts.Add((near + span * i / count, near, texture - far));
        cuts.Add((length - far, texture - far, texture));
        cuts.Add((length, 0, 0));
        return cuts;
    }

    private static Vector3 Lift(Vector2 map, float y) => new(map.X * BoardTerrain.Unit, y, map.Y * BoardTerrain.Unit);

    private static void AddWall(SurfaceTool mesh, Rect2 a, float aY, Rect2 b, float bY)
    {
        static Vector2[] Corners(Rect2 r) => new[] { r.Position, new Vector2(r.End.X, r.Position.Y), r.End, new Vector2(r.Position.X, r.End.Y) };
        Vector2[] from = Corners(a), to = Corners(b);
        for (int i = 0; i < 4; i++)
        {
            int j = (i + 1) % 4;
            Vector3[] quad = { Lift(from[i], aY), Lift(from[j], aY), Lift(to[j], bY), Lift(to[i], bY) };
            mesh.SetNormal((quad[3] - quad[0]).Cross(quad[1] - quad[0]).Normalized());
            foreach (int k in new[] { 0, 1, 2, 0, 2, 3 }) mesh.AddVertex(quad[k]);
        }
    }

    private readonly Dictionary<Texture2D, Texture2D> _outlined = new();

    /// <summary>
    /// The 2D strait shader's black border, baked around the white icon: tinting colors the icon and leaves
    /// the border black. Both are thicker than in 2D, as the tilted view squashes them.
    /// </summary>
    private Texture2D Outlined(Texture2D source)
    {
        if (source == null) return null;
        if (_outlined.TryGetValue(source, out Texture2D done)) return done;
        const int Border = 20, Thicken = 5;
        Image icon = source.GetImage();
        if (icon.IsCompressed()) icon.Decompress();
        icon.ClearMipmaps();
        icon.Convert(Image.Format.Rgba8);
        Rect2I all = new(Vector2I.Zero, icon.GetSize());
        Image result = Image.CreateEmpty(all.Size.X + 2 * Border, all.Size.Y + 2 * Border, false, Image.Format.Rgba8);
        foreach ((Color color, int radius) in new[] { (Colors.Black, Border), (Colors.White, Thicken) })
        {
            Image flat = Image.CreateEmpty(all.Size.X, all.Size.Y, false, Image.Format.Rgba8);
            flat.Fill(color);
            for (int ring = radius; ring > 0; ring -= radius / 2)
                for (int i = 0; i < 16; i++)
                    result.BlendRectMask(flat, icon, all, new Vector2I(Border, Border) + (Vector2I)(Vector2.FromAngle(Mathf.Tau * i / 16) * ring).Round());
        }
        result.GenerateMipmaps();
        return _outlined[source] = ImageTexture.CreateFromImage(result);
    }

    /// <summary>The 2D art is imported without mipmaps, which shimmers when seen at a slant.</summary>
    private static Texture2D Mipmapped(Texture2D source)
    {
        Image image = source.GetImage();
        if (image.IsCompressed()) image.Decompress();
        if (!image.HasMipmaps()) image.GenerateMipmaps();
        return ImageTexture.CreateFromImage(image);
    }

    private void AddLight()
    {
        _content.AddChild(new DirectionalLight3D
        {
            RotationDegrees = SunAngle,
            LightColor = new Color(1f, 0.95f, 0.86f),
            LightEnergy = 1.2f,
            ShadowEnabled = true,
            DirectionalShadowMaxDistance = 70f,
        });
        _content.AddChild(new WorldEnvironment
        {
            Environment = new Godot.Environment
            {
                BackgroundMode = Godot.Environment.BGMode.Color,
                BackgroundColor = new Color(0.02f, 0.02f, 0.025f),
                AmbientLightSource = Godot.Environment.AmbientSource.Color,
                AmbientLightColor = new Color(0.75f, 0.82f, 0.95f),
                AmbientLightEnergy = 0.45f,
                TonemapMode = Godot.Environment.ToneMapper.Filmic,
            },
        });
    }

    private CountryView AddCountry(CountryScene scene)
    {
        Label3D NameOn(uint layer)
        {
            Label3D name = MakeLabel(30, 15);
            name.Width = scene.Size.X * 2;
            name.AutowrapMode = TextServer.AutowrapMode.Word;
            name.Layers = layer;
            return name;
        }
        CountryView view = new(scene, NameOn(MainViewLayer), NameOn(FocusViewLayer), MakeLabel(50, 25), new Sprite3D(), new Sprite3D(), new Sprite3D());
        foreach (Node3D node in new Node3D[] { view.Name, view.FocusName, view.Score, view.Star, view.Home, view.Strait }) _content.AddChild(node);
        foreach (Sprite3D sprite in new[] { view.Star, view.Home, view.Strait })
        {
            sprite.Axis = Vector3.Axis.Y; // lies on the ground
            sprite.TextureFilter = BaseMaterial3D.TextureFilterEnum.LinearWithMipmapsAnisotropic;
            sprite.RenderPriority = 1;
        }
        return view;
    }

    /// <summary>A label facing the camera, drawn over everything, at twice the resolution for sharpness.</summary>
    public static Label3D MakeLabel(int fontSize, int outline) => new()
    {
        FontSize = fontSize * 2,
        OutlineSize = outline * 2,
        PixelSize = BoardTerrain.Unit / 2,
        Billboard = BaseMaterial3D.BillboardModeEnum.Enabled,
        NoDepthTest = true,
        Layers = PieceLayer,
        RenderPriority = 10,
        OutlineRenderPriority = 9,
        Visible = false,
    };

    // ── Mirroring the 2D board ───────────────────────────────────────────────

    /// <summary>
    /// While an animation shows a country, the view follows the 2D camera without lag, keeps its tilt and
    /// ignores <see cref="NorthLimit"/>. Otherwise it still moves when the unit drops, as if following it.
    /// </summary>
    public void BeginVisit() => _visitTiltZoom ??= InputManager.Current?.Camera?.Zoom.X;

    public bool IsVisiting => _visitTiltZoom != null;

    public void EndVisit() => _visitTiltZoom = null;

    /// <summary>Looks at the 2D camera's point from as far off as shows the same width of board, leaning in as it zooms.</summary>
    private void FollowCamera(float delta)
    {
        InputManager input = InputManager.Current;
        Camera2D source = input?.Camera;
        if (source == null) return;

        float ease = _zoom <= 0 || IsVisiting ? 1 : 1 - Mathf.Exp(-CameraEase * delta);
        _zoom = _zoom <= 0 ? source.Zoom.X : Mathf.Lerp(_zoom, source.Zoom.X, ease);
        _eye = _eye.Lerp(input.ClampToBoard(source.GlobalPosition), ease);

        Vector2 at = (_eye + source.Offset - _mapOrigin) * BoardTerrain.Unit;
        (float distance, float tilt) = Framing(_zoom);
        Vector3 target = new(at.X, 0, at.Y);
        _camera.LookAtFromPosition(target + new Vector3(0, Mathf.Cos(tilt), Mathf.Sin(tilt)) * distance, target, Vector3.Forward);
    }

    private (float Distance, float Tilt) Framing(float zoom)
    {
        float visibleHeight = GetViewport().GetVisibleRect().Size.Y / zoom * BoardTerrain.Unit;
        float distance = visibleHeight / 2 / Mathf.Tan(Mathf.DegToRad(FieldOfView / 2));
        return (distance, Mathf.DegToRad(Mathf.Lerp(24, 46, Mathf.SmoothStep(0.3f, 1.3f, _visitTiltZoom ?? zoom))));
    }

    /// <summary>A camera for the focus view, which shows the same 3D world as the main window.</summary>
    public static Camera3D MakeFocusCamera() => new() { Fov = FieldOfView, Near = 0.1f, Far = 400f, CullMask = AllLayers & ~MainViewLayer };

    /// <summary>Aims it at a 2D board point, as far off as shows this much board (map pixels) from top to bottom.</summary>
    public void AimFocusCamera(Camera3D camera, Vector2 boardPoint, float boardHeight)
    {
        float distance = boardHeight * BoardTerrain.Unit / 2 / Mathf.Tan(Mathf.DegToRad(FieldOfView / 2)), tilt = Mathf.DegToRad(FocusTilt);
        Vector3 target = Lift(boardPoint - _mapOrigin, 0);
        camera.LookAtFromPosition(target + new Vector3(0, Mathf.Cos(tilt), Mathf.Sin(tilt)) * distance, target, Vector3.Forward);
    }

    /// <summary>How far north (global Y) the 2D camera may look before the tilted view shows empty table beyond the frame.</summary>
    public float NorthLimit(float zoom, bool intro)
    {
        (float distance, float tilt) = Framing(zoom);
        float topRay = Mathf.Atan(Mathf.Tan(Mathf.DegToRad(FieldOfView / 2)) * (1 - 2 * (intro ? IntroTopGap : TopGap)));
        return _frameNorth + distance * (Mathf.Cos(tilt) * Mathf.Tan(tilt + topRay) - Mathf.Sin(tilt)) / BoardTerrain.Unit;
    }

    private void MirrorPieces()
    {
        foreach (UnitState state in MultiplayerSession.Instance.GameState.UnitStates)
        {
            UnitScene unit = state.UnitScene;
            if (!IsInstanceValid(unit)) continue;
            if (!_pieces.TryGetValue(unit, out Piece3D piece))
            {
                if (!unit.Visible) continue;
                _pieces[unit] = piece = Piece3D.Create(unit);
                _content.AddChild(piece);
            }
            piece.Mirror(this, piece == _hoveredPiece);
        }
    }

    private void MirrorCountries(double delta)
    {
        _stripesDue -= delta;
        bool stripes = _stripesDue <= 0;
        if (stripes) _stripesDue = 0.2;
        bool changed = stripes && PaintHolders();
        foreach (CountryView view in _countries)
        {
            CountryScene scene = view.Scene;
            int column = scene.CountryId + 1;
            changed |= Paint(column, 0, scene.BoardGlow);
            if (stripes) changed |= PaintStripes(column, scene);

            CopyLabel(scene.CountryLabel, view.Name);
            CopyLabel(scene.CountryLabel, view.FocusName);
            view.FocusName.PixelSize = BoardTerrain.Unit / 2; // the main view's zoom means nothing there
            CopyLabel(scene.VpScoreLabel, view.Score);
            CopySprite(scene.SupplyStarSprite, view.Star, Colors.White);
            CopySprite(scene.HomeMarkerSprite, view.Home, Colors.White);
            CopySprite(scene.StraightSpriteNode, view.Strait, scene.StraightColor, Outlined(scene.StraightSpriteNode.Texture));
        }
        // Islets and lakes no country owns go dark with the rest. In the painted map that is the ink, which stays.
        if (stripes && _terrain.Landscape != null)
            changed |= Paint(0, 1, _countries.Any(view => view.Scene.BoardStripes != null) ? NobodyColor : Colors.Transparent);
        if (changed) _palette.Update(_paletteImage);
    }

    /// <summary>
    /// The color of every faction with a unit in a country, after the faction it is home to, wherever a card has moved
    /// that home; only the latter with <see cref="GameSettings.ShowOccupiedColors"/> off. Home spaces are opaque, which the shader shows stronger. The painted map has its own colors.
    /// </summary>
    private bool PaintHolders()
    {
        const float occupied = 0.5f;
        Dictionary<int, Faction> homes = new();
        foreach (Faction faction in StaticGameData.PlayableFactions)
            if (BoardState.Live.HomeSpaceOf(faction) is { } home) homes[home.Id] = faction;
        bool changed = false;
        foreach (CountryView view in _countries)
        {
            List<Faction> holders = GameSettings.ShowOccupiedColors ? view.Scene.OccupyingUnitFactions() : new();
            bool isHome = homes.TryGetValue(view.Scene.CountryId, out Faction owner);
            if (isHome)
            {
                holders.Remove(owner);
                holders.Insert(0, owner);
            }
            for (int i = 0; i < HolderRows; i++)
                changed |= Paint(view.Scene.CountryId + 1, HolderRow + i, i < holders.Count
                    ? StaticGameData.FactionDataMap[holders[i]].FactionColor with { A = isHome ? 1 : occupied }
                    : Colors.Transparent);
        }
        return changed;
    }

    private bool PaintStripes(int column, CountryScene scene)
    {
        List<Color> stripes = scene.BoardStripes;
        // Nobody here still shows as tactical: a plain dark ground.
        if (stripes is { Count: 0 }) stripes.Add(NobodyColor);
        bool changed = false;
        for (int row = 1; row < HolderRow; row++)
            changed |= Paint(column, row, row <= (stripes?.Count ?? 0) ? stripes[row - 1] with { A = 1 } : Colors.Transparent);
        return changed;
    }

    private bool Paint(int column, int row, Color color)
    {
        if (_paletteImage.GetPixel(column, row).ToRgba32() == color.ToRgba32()) return false;
        _paletteImage.SetPixel(column, row, color);
        return true;
    }

    /// <summary><paramref name="on"/> is the node the label hangs off, when that is not the board itself.</summary>
    public void CopyLabel(Label from, Label3D to, Node3D on = null)
    {
        to.Visible = from.Visible;
        if (!from.Visible) return;
        to.Text = from.Tr(from.Text);
        to.Modulate = from.Modulate * from.SelfModulate;
        // Close up the text stops growing with the board, or names cover the pieces.
        to.PixelSize = BoardTerrain.Unit / 2 * Mathf.Min(1, LabelFullSizeZoom / _zoom);
        to.OutlineModulate = Colors.Black with { A = to.Modulate.A };
        to.GlobalPosition = ToWorld(from.GetGlobalTransform() * (from.Size / 2)) + new Vector3(0, on == null ? 0.12f : 0.6f, 0);
    }

    private void CopySprite(TextureRect from, Sprite3D to, Color tint, Texture2D shown = null)
    {
        to.Visible = from.Visible && from.Texture != null;
        if (!to.Visible) return;
        Transform2D placed = from.GetGlobalTransform();
        Vector2 texture = from.Texture.GetSize();
        to.Texture = shown ?? from.Texture;
        to.PixelSize = Mathf.Min(from.Size.X / texture.X, from.Size.Y / texture.Y) * placed.Scale.X * BoardTerrain.Unit;
        to.Rotation = new Vector3(0, -placed.Rotation, 0);
        to.Modulate = tint;
        Vector3 center = ToWorld(placed * (from.Size / 2));
        // Lies on the highest ground under it, or a slope would swallow part of the icon.
        int steps = shown == null ? 2 : 12; // the wide strait icons can span a ridge
        for (int i = 0; i < (steps + 1) * (steps + 1); i++)
            center.Y = Mathf.Max(center.Y, ToWorld(placed * (from.Size * new Vector2(i % (steps + 1), i / (steps + 1)) / steps)).Y);
        to.Position = center + new Vector3(0, 0.03f, 0);
    }

    // ── Mouse ────────────────────────────────────────────────────────────────

    private void UpdateHover()
    {
        // A control under the cursor means the HUD has the mouse: the 2D board takes none while 3D is on.
        if (GetViewport().GuiGetHoveredControl() != null) Hover(null, null);
        else
        {
            Pick(GetViewport().GetMousePosition(), out Piece3D piece, out CountryScene country);
            Hover(piece, country);
        }
    }

    private void Hover(Piece3D piece, CountryScene country)
    {
        _hoveredPiece = piece;
        if (country == _hoveredCountry) return;
        if (IsInstanceValid(_hoveredCountry)) _hoveredCountry.SetBoardHover(false);
        _hoveredCountry = country;
        country?.SetBoardHover(true);
    }

    public override void _UnhandledInput(InputEvent e)
    {
        if (e is not InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left } click) return;
        Pick(click.Position, out Piece3D piece, out CountryScene country);
        if (piece != null)
            HoldToTarget.Press(
                () => EventBus.Emit(EventBus.SignalName.UnitClicked, piece.Unit.UnitId),
                () => IsInstanceValid(piece) && piece.IsClickable);
        else country?.ClickFromBoard();
    }

    /// <summary>The offered target under the cursor: a piece before a country, land before sea.</summary>
    private void Pick(Vector2 screen, out Piece3D piece, out CountryScene country)
    {
        Vector3 origin = _camera.ProjectRayOrigin(screen), direction = _camera.ProjectRayNormal(screen);
        piece = _pieces.Values.Where(p => p.IsClickable)
            .Select(p => (Piece: p, Distance: p.HitBy(origin, direction)))
            .Where(hit => hit.Distance != null).OrderBy(hit => hit.Distance).FirstOrDefault().Piece;
        country = null;
        if (piece != null || GroundUnder(origin, direction) is not Vector2 at) return;
        country = _countries.Select(view => view.Scene)
            .Where(scene => scene.IsClickable && _terrain.Covers(scene.CountryId, at))
            .OrderByDescending(scene => CountryState.ForId(scene.CountryId).IsLand).FirstOrDefault();
    }

    /// <summary>Walks the ray down through the relief to the first ground or water it meets.</summary>
    private Vector2? GroundUnder(Vector3 origin, Vector3 direction)
    {
        const float highest = 1.2f, step = 0.04f;
        if (direction.Y >= -0.01f) return null;
        Vector3 at = origin + direction * Mathf.Max(0, (highest - origin.Y) / direction.Y);
        while (at.Y > 0 && at.Y > _terrain.HeightAt(new Vector2(at.X, at.Z) / BoardTerrain.Unit)) at += direction * step;
        return new Vector2(at.X, at.Z) / BoardTerrain.Unit;
    }
}
