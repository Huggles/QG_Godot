using Godot;
using System.Collections.Generic;

/// <summary>
/// The 3D side of <see cref="BattleFx"/>: turns each 2D effect into its counterpart on the 3D board, so an
/// effect is only ever designed once. Does nothing while the board is flat.
/// </summary>
public static class BattleFx3D
{
    private const float DotPixels = 64f;  // the particle textures' size
    private const float UprightStretch = 1.15f; // rising things look short from a camera this high up
    private const float RippleReach = 1.5f;    // how far above and below its spot a ripple is painted

    private static readonly Dictionary<(Texture2D, bool), StandardMaterial3D> Materials = new();

    /// <summary>Plays the same particles at the same place in 3D, for as long as the 2D ones last.</summary>
    public static void Mirror(CpuParticles2D flat, Vector2 at, float altitude)
    {
        if (Board3D.Active is not Board3D board) return;
        bool everyWay = flat.Spread >= 180f, along = flat.HasMeta(BattleFx.AlongGround);
        float stretch = everyWay ? 1f : UprightStretch;
        float speed = BoardTerrain.Unit * stretch;
        Vector2 box = flat.EmissionShape == CpuParticles2D.EmissionShapeEnum.Rectangle ? flat.EmissionRectExtents * BoardTerrain.Unit : Vector2.Zero;

        MirroredParticles solid = new()
        {
            Source = flat,
            Mesh = new QuadMesh { Size = Vector2.One * DotPixels * BoardTerrain.Unit, Material = MaterialFor(flat.Texture, flat.Material != null) },
            Amount = flat.OneShot ? flat.Amount : flat.Amount * 2, // a stream looks thin spread over 3D space
            Lifetime = flat.Lifetime, OneShot = flat.OneShot, Explosiveness = flat.Explosiveness, Preprocess = flat.Preprocess, SpeedScale = flat.SpeedScale,
            // What flies every way in 2D is a dome here, or half of it would go into the ground.
            Direction = along ? Vector3.Right : Vector3.Up, Spread = along ? 180f : everyWay ? 90f : flat.Spread, Flatness = along ? 1f : 0f,
            Gravity = new Vector3(flat.Gravity.X, -flat.Gravity.Y * stretch, 0) * BoardTerrain.Unit,
            InitialVelocityMin = flat.InitialVelocityMin * speed, InitialVelocityMax = flat.InitialVelocityMax * speed,
            DampingMin = flat.DampingMin * speed, DampingMax = flat.DampingMax * speed,
            ScaleAmountMin = flat.ScaleAmountMin, ScaleAmountMax = flat.ScaleAmountMax, ScaleAmountCurve = flat.ScaleAmountCurve,
            ColorRamp = flat.ColorRamp,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            ExtraCullMargin = 8f,
        };
        if (box != Vector2.Zero)
        {
            solid.EmissionShape = CpuParticles3D.EmissionShapeEnum.Box;
            solid.EmissionBoxExtents = new Vector3(box.X, box.Y / 2, box.X * 0.35f);
        }
        board.Place(solid, at, altitude + (everyWay && !along && altitude == 0 ? 0.35f : 0.1f) + box.Y / 2); // a blast clears the ground piece it hits
        solid.Emitting = true;
    }

    /// <summary>The expanding ring, painted onto whatever ground or water is under it.</summary>
    public static void Ripple(Texture2D ring, Vector2 at, float fromScale, float toScale, double seconds, Color color)
    {
        if (Board3D.Active is not Board3D board) return;
        Vector3 Size(float scale) => new(scale * DotPixels * BoardTerrain.Unit, RippleReach, scale * DotPixels * BoardTerrain.Unit);
        Decal decal = new() { TextureAlbedo = ring, Modulate = color, Size = Size(fromScale), CullMask = Board3D.GroundLayer, UpperFade = 0.01f, LowerFade = 0.01f };
        board.Place(decal, at, 0);
        Tween tween = decal.CreateTween().SetParallel();
        tween.TweenProperty(decal, "size", Size(toScale), seconds).SetEase(Tween.EaseType.Out).SetTrans(Tween.TransitionType.Cubic);
        tween.TweenProperty(decal, "modulate:a", 0f, seconds).SetEase(Tween.EaseType.In);
        tween.Chain().TweenCallback(Callable.From(decal.QueueFree));
    }

    /// <summary>An explosion lights up the ground and pieces round it for a moment.</summary>
    public static void Flash(Vector2 at, float size, float altitude, double seconds)
    {
        if (Board3D.Active is not Board3D board) return;
        OmniLight3D light = new() { LightColor = new Color(1f, 0.62f, 0.28f), LightEnergy = 2.5f * size, LightSpecular = 0f, OmniRange = 2.6f * size };
        board.Place(light, at, altitude + 0.5f);
        Tween tween = light.CreateTween();
        tween.TweenProperty(light, "light_energy", 0f, seconds).SetEase(Tween.EaseType.Out);
        tween.TweenCallback(Callable.From(light.QueueFree));
    }

    private static StandardMaterial3D MaterialFor(Texture2D texture, bool additive)
    {
        if (Materials.TryGetValue((texture, additive), out StandardMaterial3D material)) return material;
        return Materials[(texture, additive)] = new StandardMaterial3D
        {
            AlbedoTexture = texture,
            VertexColorUseAsAlbedo = true,
            VertexColorIsSrgb = true,
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            BlendMode = additive ? BaseMaterial3D.BlendModeEnum.Add : BaseMaterial3D.BlendModeEnum.Mix,
            BillboardMode = BaseMaterial3D.BillboardModeEnum.Particles,
            BillboardKeepScale = true,
            ProximityFadeEnabled = true, // no hard line where a puff meets the ground
            ProximityFadeDistance = 0.15f,
            RenderPriority = 2,
        };
    }
}
