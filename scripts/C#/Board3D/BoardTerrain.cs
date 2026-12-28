using Godot;
using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// The 3D board's landscape, made from the 2D map: country silhouettes give the coast, and a hand-placed
/// list of ranges the mountains. Everything here is in map pixels (0,0 = the map's top-left corner).
/// </summary>
public class BoardTerrain
{
    /// <summary>World units per map pixel.</summary>
    public const float Unit = 0.01f;

    private const int Cell = 4;       // map pixels per height sample
    private const int MeshStep = 2;   // height samples per mesh quad
    private const int IdScale = 2;    // map pixels per id-map pixel
    private const float GapCells = 3; // land gaps up to twice this wide (the drawn borders) are closed
    private const byte OpaqueAlpha = 25;
    private const float MountainScale = 0.7f;              // low enough to hide nothing behind them
    private const float BorderFlat = 10, BorderSlope = 42; // map pixels from a border: lowest, full mountain
    private const float BorderHeight = 0.5f;               // how much of a mountain is left on the border itself
    private const float RealisticScale = 0.46f; // the realistic look's borders cross at full height: a saddle would hide them behind its rims
    private const float RiseBehindBorder = 0.3f; // steepest climb south of a border; the camera's flattest view of the board is steeper

    public Vector2 MapSize { get; }
    public ImageTexture IdMap { get; private set; }

    /// <summary>Map pixels to the nearest border between two land countries, up to 255, one texel per height sample.</summary>
    public ImageTexture BorderMap { get; private set; }

    /// <summary>What the realistic look draws from, or null when the painted map is shown.</summary>
    public BoardLandscape Landscape { get; }

    private readonly int _width, _depth;
    private readonly float[] _heights;
    private readonly Dictionary<int, Silhouette> _silhouettes = new();

    private sealed record Silhouette(Vector2I Origin, int Width, int Height, byte[] Alpha)
    {
        public bool Covers(int x, int y)
        {
            x -= Origin.X;
            y -= Origin.Y;
            return x >= 0 && y >= 0 && x < Width && y < Height && Alpha[y * Width + x] > OpaqueAlpha;
        }
    }

    public BoardTerrain(IReadOnlyList<CountryScene> countries, Texture2D map, Vector2 mapOrigin, Vector2 mapSize, bool realistic)
    {
        MapSize = mapSize;
        _width = Mathf.CeilToInt(mapSize.X / Cell) + 1;
        _depth = Mathf.CeilToInt(mapSize.Y / Cell) + 1;

        // Seas first, so land drawn over a sea's silhouette wins the id.
        foreach (CountryScene country in countries.OrderBy(c => CountryState.ForId(c.CountryId).IsLand))
            _silhouettes[country.CountryId] = ReadSilhouette(country, mapOrigin);

        byte[] ids = BuildIdMap(out int idWidth, out int idHeight);
        IdMap = ImageTexture.CreateFromImage(Image.CreateFromData(idWidth, idHeight, false, Image.Format.R8, ids));
        float[] coast, border;
        if (realistic)
        {
            bool[] isLandId = new bool[256];
            foreach (int id in _silhouettes.Keys) isLandId[id + 1] = CountryState.ForId(id).IsLand;
            Landscape = new BoardLandscape(ids, idWidth, IdScale, isLandId, ReadRgba(map, out int paintWidth, out _), paintWidth, mapSize);
            coast = Sample(Landscape.CoastAt);
            border = Sample(Landscape.LandBorderAt);
        }
        else
        {
            coast = CoastDistance(LandMask(map, ids, idWidth));
            border = BorderDistance(ids, idWidth, coast);
        }
        BorderMap = ImageTexture.CreateFromImage(Image.CreateFromData(_width, _depth, false, Image.Format.R8, border.Select(d => (byte)Math.Min(d, 255)).ToArray()));
        _heights = BuildHeights(coast, border, FlatSpots(countries, mapOrigin));
    }

    /// <summary>A map-pixel field at each height sample.</summary>
    private float[] Sample(Func<int, int, float> at)
    {
        float[] samples = new float[_width * _depth];
        for (int i = 0; i < samples.Length; i++) samples[i] = at(i % _width * Cell, i / _width * Cell);
        return samples;
    }

    /// <summary>Whether a map point is on this country's own silhouette, as 2D picking decides it.</summary>
    public bool Covers(int countryId, Vector2 at) =>
        _silhouettes.TryGetValue(countryId, out Silhouette s) && s.Covers((int)at.X, (int)at.Y);

    /// <summary>Ground height in world units; below 0 is sea bed.</summary>
    public float HeightAt(Vector2 at)
    {
        float x = Mathf.Clamp(at.X / Cell, 0, _width - 1.001f), y = Mathf.Clamp(at.Y / Cell, 0, _depth - 1.001f);
        int ix = (int)x, iy = (int)y;
        float top = Mathf.Lerp(H(ix, iy), H(ix + 1, iy), x - ix);
        float bottom = Mathf.Lerp(H(ix, iy + 1), H(ix + 1, iy + 1), x - ix);
        return Mathf.Lerp(top, bottom, y - iy);
    }

    private float H(int x, int y) => _heights[Math.Clamp(y, 0, _depth - 1) * _width + Math.Clamp(x, 0, _width - 1)];

    private static Silhouette ReadSilhouette(CountryScene country, Vector2 mapOrigin)
    {
        byte[] rgba = ReadRgba(country.StaticCountryData.Texture, out int width, out int height);
        byte[] alpha = new byte[width * height];
        for (int i = 0; i < alpha.Length; i++) alpha[i] = rgba[i * 4 + 3];
        return new Silhouette((Vector2I)(country.GlobalPosition - mapOrigin).Round(), width, height, alpha);
    }

    private static byte[] ReadRgba(Texture2D texture, out int width, out int height)
    {
        using Image image = texture.GetImage();
        if (image.IsCompressed()) image.Decompress();
        image.ClearMipmaps();
        image.Convert(Image.Format.Rgba8);
        width = image.GetWidth();
        height = image.GetHeight();
        return image.GetData();
    }

    private byte[] BuildIdMap(out int width, out int height)
    {
        width = Mathf.CeilToInt(MapSize.X / IdScale);
        height = Mathf.CeilToInt(MapSize.Y / IdScale);
        byte[] ids = new byte[width * height];
        foreach ((int id, Silhouette s) in _silhouettes)
        {
            for (int y = Math.Max(0, s.Origin.Y / IdScale); y < Math.Min(height, (s.Origin.Y + s.Height) / IdScale + 1); y++)
                for (int x = Math.Max(0, s.Origin.X / IdScale); x < Math.Min(width, (s.Origin.X + s.Width) / IdScale + 1); x++)
                    if (s.Covers(x * IdScale, y * IdScale)) ids[y * width + x] = (byte)(id + 1);
        }
        return ids;
    }

    /// <summary>Land countries, plus land-colored map that belongs to no country (Greenland).</summary>
    private bool[] LandMask(Texture2D map, byte[] ids, int idWidth)
    {
        byte[] pixels = ReadRgba(map, out int mapWidth, out int mapHeight);
        bool[] isLandId = new bool[256];
        foreach (int id in _silhouettes.Keys) isLandId[id + 1] = CountryState.ForId(id).IsLand;
        int idHeight = ids.Length / idWidth;
        bool[] mask = new bool[_width * _depth];
        for (int y = 0; y < _depth; y++)
            for (int x = 0; x < _width; x++)
            {
                int px = x * Cell, py = y * Cell;
                int id = ids[Math.Min(py / IdScale, idHeight - 1) * idWidth + Math.Min(px / IdScale, idWidth - 1)];
                bool isLand = isLandId[id];
                if (id == 0)
                {
                    int mx = Math.Min((int)(px * mapWidth / MapSize.X), mapWidth - 1);
                    int my = Math.Min((int)(py * mapHeight / MapSize.Y), mapHeight - 1);
                    int at = (my * mapWidth + mx) * 4;
                    isLand = pixels[at] > pixels[at + 2] + 25;
                }
                mask[y * _width + x] = isLand;
            }
        return mask;
    }

    /// <summary>Map pixels to the coast, positive on land. Growing then shrinking the land closes the drawn borders.</summary>
    private float[] CoastDistance(bool[] land)
    {
        float[] toLand = DistanceTo(land);
        bool[] outsideGrown = toLand.Select(d => d > GapCells).ToArray();
        float[] inside = DistanceTo(outsideGrown);
        float[] result = new float[land.Length];
        for (int i = 0; i < result.Length; i++)
        {
            float signed = outsideGrown[i] ? -toLand[i] : inside[i] - GapCells - 0.5f;
            result[i] = signed * Cell;
        }
        return result;
    }

    /// <summary>Map pixels to the nearest land border: where the countries, grown over the drawn lines between them, meet.</summary>
    private float[] BorderDistance(byte[] ids, int idWidth, float[] coast)
    {
        const int reach = 8; // cells, wider than half of any drawn line
        int idHeight = ids.Length / idWidth;
        int[] owner = new int[coast.Length];
        for (int i = 0; i < owner.Length; i++)
        {
            int id = ids[Math.Min(i / _width * Cell / IdScale, idHeight - 1) * idWidth + Math.Min(i % _width * Cell / IdScale, idWidth - 1)];
            owner[i] = id > 0 && CountryState.ForId(id - 1).IsLand ? id : 0;
        }
        for (int step = 0; step < reach; step++)
        {
            int[] grown = (int[])owner.Clone();
            for (int i = _width; i < owner.Length - _width; i++)
                if (owner[i] == 0 && coast[i] > 0)
                    grown[i] = new[] { owner[i - 1], owner[i + 1], owner[i - _width], owner[i + _width] }.Max();
            owner = grown;
        }
        bool[] border = new bool[owner.Length];
        for (int i = 0; i < owner.Length - _width; i++)
            border[i] = owner[i] > 0 && new[] { owner[i + 1], owner[i + _width] }.Any(other => other > 0 && other != owner[i]);
        return DistanceTo(border).Select(d => d * Cell).ToArray();
    }

    /// <summary>Two-pass chamfer distance, in cells, to the nearest true cell.</summary>
    private float[] DistanceTo(bool[] target)
    {
        const float diagonal = 1.4142f;
        float[] d = new float[target.Length];
        for (int i = 0; i < d.Length; i++) d[i] = target[i] ? 0 : 1e6f;
        for (int y = 0; y < _depth; y++)
            for (int x = 0; x < _width; x++)
            {
                int i = y * _width + x;
                if (x > 0) d[i] = Math.Min(d[i], d[i - 1] + 1);
                if (y == 0) continue;
                d[i] = Math.Min(d[i], d[i - _width] + 1);
                if (x > 0) d[i] = Math.Min(d[i], d[i - _width - 1] + diagonal);
                if (x < _width - 1) d[i] = Math.Min(d[i], d[i - _width + 1] + diagonal);
            }
        for (int y = _depth - 1; y >= 0; y--)
            for (int x = _width - 1; x >= 0; x--)
            {
                int i = y * _width + x;
                if (x < _width - 1) d[i] = Math.Min(d[i], d[i + 1] + 1);
                if (y == _depth - 1) continue;
                d[i] = Math.Min(d[i], d[i + _width] + 1);
                if (x < _width - 1) d[i] = Math.Min(d[i], d[i + _width + 1] + diagonal);
                if (x > 0) d[i] = Math.Min(d[i], d[i + _width - 1] + diagonal);
            }
        return d;
    }

    // ── Relief ───────────────────────────────────────────────────────────────

    private sealed record Ridge(float Height, float Width, params Vector2[] Points);

    private static Vector2 P(float x, float y) => new(x, y);

    /// <summary>Peak height in world units, half-width in map pixels, then the crest line, kept inside a country where there is room, so the painted borders stay readable.</summary>
    private static readonly Ridge[] PaintedRanges =
    {
        new(0.75f, 60, P(318, 1130), P(335, 1275), P(395, 1400), P(372, 1555), P(350, 1710), P(350, 1850)),   // Andes
        new(0.60f, 65, P(3850, 390), P(3885, 515), P(3930, 655), P(3985, 780)),                               // Rockies
        new(0.50f, 45, P(45, 810), P(155, 870), P(280, 965)),                                                 // Sierra Madre
        new(0.45f, 40, P(420, 575), P(480, 510)),                                                             // Appalachians
        new(0.50f, 34, P(1192, 650), P(1195, 700)),                                                           // Alps
        new(0.55f, 30, P(1520, 535), P(1575, 500)),                                                           // Carpathians
        new(0.60f, 45, P(1290, 140), P(1350, 62), P(1400, 15)),                                               // Scandinavia
        new(0.55f, 32, P(2090, 30), P(2040, 95), P(2035, 150), P(2075, 190), P(2130, 270)),                   // Urals
        new(0.55f, 32, P(1815, 630), P(1865, 665)),                                                           // Caucasus
        new(0.95f, 70, P(2285, 775), P(2370, 790), P(2425, 930), P(2550, 965)),                               // Himalaya
        new(0.60f, 60, P(2300, 745), P(2375, 650), P(2420, 545)),                                             // Tien Shan
        new(0.60f, 38, P(2450, 505), P(2500, 445), P(2560, 405)),                                             // Altai
        new(0.50f, 32, P(2375, 440), P(2430, 350), P(2470, 325)),                                             // Sayan
        new(0.45f, 50, P(1740, 760), P(1940, 885), P(2065, 915)),                                             // Zagros
        new(0.50f, 40, P(1010, 916), P(1135, 885)),                                                           // Atlas
        new(0.50f, 55, P(1645, 1225), P(1645, 1320)),                                                         // Ethiopia
        new(0.45f, 45, P(1490, 1755), P(1555, 1675)),                                                         // Drakensberg
        new(0.45f, 45, P(3150, 1490), P(3260, 1630), P(3245, 1785)),                                          // Great Dividing
        new(0.45f, 60, P(2950, 200), P(3045, 95), P(3260, 78)),                                               // East Siberia
        new(0.30f, 22, P(3137, 650), P(3150, 590)),                                                           // Japan
    };

    /// <summary>
    /// The realistic look's ranges, where they really are: its borders are drawn on the ground and run over them.
    /// Some follow a border of the map on purpose, as the real one does.
    /// </summary>
    private static readonly Ridge[] RealisticRanges =
    {
        new(0.80f, 60, P(318, 1130), P(335, 1275), P(395, 1400), P(372, 1555), P(350, 1710), P(350, 1850)),   // Andes
        new(0.70f, 60, P(3770, 100), P(3800, 280), P(3860, 390), P(3910, 450), P(3985, 640), P(3990, 780)),   // Rockies
        new(0.55f, 45, P(40, 720), P(90, 810), P(170, 870), P(280, 965)),                                     // Sierra Madre
        new(0.50f, 40, P(370, 620), P(420, 575), P(480, 515)),                                                // Appalachians
        new(0.98f, 32, P(1236, 690), P(1238, 610), P(1320, 570), P(1400, 588)),                               // Alps
        new(0.78f, 32, P(1575, 460), P(1535, 500), P(1487, 530), P(1550, 563), P(1583, 610)),                 // Carpathians
        new(0.75f, 45, P(1290, 140), P(1350, 62), P(1400, 15)),                                               // Scandinavia
        new(0.65f, 34, P(2050, 10), P(1995, 80), P(1972, 160), P(2045, 212), P(2095, 290), P(2125, 375)),     // Urals
        new(0.85f, 32, P(1795, 690), P(1838, 705), P(1862, 735), P(1910, 737)),                               // Caucasus
        new(0.88f, 58, P(2225, 787), P(2300, 780), P(2365, 815), P(2410, 920), P(2480, 965), P(2620, 928)),   // Himalaya
        new(0.75f, 48, P(2225, 780), P(2285, 685), P(2350, 640), P(2372, 560)),                               // Tien Shan
        new(0.70f, 42, P(2405, 525), P(2480, 430), P(2492, 378), P(2560, 352), P(2605, 393)),                 // Altai and Sayan
        new(0.45f, 34, P(2765, 312), P(2830, 302), P(2900, 257)),                                             // Stanovoy
        new(0.60f, 46, P(3000, 20), P(2958, 90), P(2892, 180), P(2908, 245)),                                 // Verkhoyansk
        new(0.40f, 60, P(3045, 95), P(3260, 78)),                                                             // Kolyma
        new(0.42f, 34, P(2840, 535), P(2868, 480), P(2898, 428)),                                             // Greater Khingan
        new(0.50f, 36, P(2600, 645), P(2655, 700), P(2657, 800), P(2637, 890)),                               // Qinling
        new(0.55f, 34, P(2522, 975), P(2517, 1055)),                                                          // Arakan
        new(0.38f, 28, P(2325, 1150), P(2347, 1240)),                                                         // Western Ghats
        new(0.70f, 40, P(1960, 805), P(2010, 778), P(2100, 803), P(2225, 790)),                               // Kopet Dag and Hindu Kush
        new(0.40f, 32, P(2235, 830), P(2195, 895), P(2110, 930)),                                             // Sulaiman
        new(0.60f, 48, P(1740, 760), P(1940, 885), P(2065, 915)),                                             // Zagros
        new(0.45f, 34, P(1610, 780), P(1740, 762)),                                                           // Taurus
        new(0.55f, 40, P(1010, 916), P(1135, 885), P(1225, 882)),                                             // Atlas
        new(0.60f, 50, P(1645, 1225), P(1645, 1330), P(1625, 1440), P(1575, 1540)),                           // Ethiopia and the Rift
        new(0.50f, 45, P(1490, 1755), P(1555, 1675)),                                                         // Drakensberg
        new(0.45f, 45, P(3150, 1490), P(3260, 1630), P(3245, 1785)),                                          // Great Dividing
        new(0.35f, 22, P(3137, 650), P(3150, 590)),                                                           // Japan
    };

    /// <summary>Where pieces stand and stars lie: mountains give way there so nothing is buried in a slope.</summary>
    private static List<Vector2> FlatSpots(IEnumerable<CountryScene> countries, Vector2 mapOrigin)
    {
        List<Vector2> spots = new();
        foreach (CountryScene country in countries)
        {
            CountryData data = country.StaticCountryData;
            Vector2 center = country.GlobalCenter - mapOrigin;
            if (data.SupplyStarTransformData != null) spots.Add(center + data.SupplyStarTransformData.Position2D);
            if (data.UnitTransformData == null) continue;
            foreach (TransformData slot in new[] { data.UnitTransformData.Position1, data.UnitTransformData.Position2, data.UnitTransformData.Position3 })
                if (slot != null) spots.Add(center + slot.Position2D);
        }
        return spots;
    }

    private float[] BuildHeights(float[] coast, float[] border, List<Vector2> flatSpots)
    {
        using FastNoiseLite rough = new() { Seed = 7, Frequency = 0.012f, FractalType = FastNoiseLite.FractalTypeEnum.Ridged, FractalOctaves = 4 };
        using FastNoiseLite rolling = new() { Seed = 3, Frequency = 0.006f, FractalOctaves = 3 };
        bool[] flat = new bool[coast.Length];
        foreach (Vector2 spot in flatSpots)
            flat[Math.Clamp((int)spot.Y / Cell, 0, _depth - 1) * _width + Math.Clamp((int)spot.X / Cell, 0, _width - 1)] = true;
        float[] toFlat = DistanceTo(flat);
        Ridge[] ranges = Landscape == null ? PaintedRanges : RealisticRanges;
        float scale = Landscape == null ? MountainScale : RealisticScale;
        float[] heights = new float[coast.Length];
        for (int y = 0; y < _depth; y++)
        {
            // Falloff is 0 beyond 2.5 widths, so most rows only meet a few ranges.
            Ridge[] near = ranges.Where(range => range.Points.Min(p => p.Y) - range.Width * 2.5f < y * Cell
                                                 && range.Points.Max(p => p.Y) + range.Width * 2.5f > y * Cell).ToArray();
            for (int x = 0; x < _width; x++)
            {
                int i = y * _width + x;
                float shore = coast[i];
                if (shore <= 0)
                {
                    heights[i] = Mathf.Max(shore * 0.012f, -0.3f);
                    continue;
                }

                Vector2 at = new(x * Cell, y * Cell);
                float inland = Mathf.SmoothStep(0, 45, shore);
                float relief = 0.05f + 0.05f * rolling.GetNoise2Dv(at);
                float mountain = near.Length == 0 ? 0 : near.Max(range => range.Height * Falloff(range, at));
                float away = Mathf.SmoothStep(BorderFlat, BorderSlope, border[i]);
                mountain *= scale * (Landscape == null ? Mathf.Lerp(BorderHeight, 1f, away) : 1f); // painted borders cross over a low saddle
                float crags = Landscape == null ? 0.45f : Mathf.Lerp(0.2f, 0.45f, away);            // drawn ones over a smoother crest
                if (mountain > 0.01f) relief += mountain * (0.55f + crags * rough.GetNoise2Dv(at));
                relief *= Mathf.Lerp(0.12f, 1f, Mathf.SmoothStep(50, 88, toFlat[i] * Cell));
                float edge = Mathf.Min(Mathf.Min(at.X, MapSize.X - at.X), Mathf.Min(at.Y, MapSize.Y - at.Y));
                relief *= Mathf.Lerp(0.15f, 1f, Mathf.SmoothStep(0, 110, edge)); // stays below the frame
                heights[i] = 0.13f * (1 - Mathf.Exp(-shore / 7f)) + relief * inland;
            }
        }
        if (Landscape != null) KeepBordersInView(heights, border);
        return heights;
    }

    /// <summary>
    /// The camera looks from the south, so ground south of a border can hide it. From every border the ground
    /// may only rise gently southward; what sticks out above that is cut off.
    /// </summary>
    private void KeepBordersInView(float[] heights, float[] border)
    {
        float[] limit = new float[heights.Length];
        Array.Fill(limit, float.MaxValue);
        for (int y = 0; y < _depth; y++)
            for (int x = 0; x < _width; x++)
            {
                int i = y * _width + x;
                if (y > 0)
                    for (int side = Math.Max(x - 1, 0); side <= Math.Min(x + 1, _width - 1); side++) // sideways too: rays fan out
                        limit[i] = Math.Min(limit[i], limit[i - _width - x + side] + RiseBehindBorder * Cell * Unit);
                heights[i] = Math.Min(heights[i], limit[i]);
                if (border[i] < BorderFlat) limit[i] = Math.Min(limit[i], heights[i]);
            }
    }

    private static float Falloff(Ridge range, Vector2 at)
    {
        float nearest = float.MaxValue;
        for (int i = 1; i < range.Points.Length; i++)
            {
            Vector2 from = range.Points[i - 1], along = range.Points[i] - from;
            float part = Mathf.Clamp((at - from).Dot(along) / along.LengthSquared(), 0, 1);
            nearest = Math.Min(nearest, (from + along * part).DistanceSquaredTo(at));
        }
        float t = nearest / (range.Width * range.Width);
        return t > 6 ? 0 : Mathf.Exp(-t);
    }

    // ── Mesh ─────────────────────────────────────────────────────────────────

    public ArrayMesh BuildLandMesh()
    {
        int columns = (_width - 1) / MeshStep + 1, rows = (_depth - 1) / MeshStep + 1;
        Vector3[] vertices = new Vector3[columns * rows];
        Vector3[] normals = new Vector3[vertices.Length];
        Vector2[] uvs = new Vector2[vertices.Length];
        for (int row = 0; row < rows; row++)
            for (int column = 0; column < columns; column++)
            {
                int i = row * columns + column, x = column * MeshStep, y = row * MeshStep;
                Vector2 at = new(Math.Min(x * Cell, MapSize.X), Math.Min(y * Cell, MapSize.Y));
                vertices[i] = new Vector3(at.X * Unit, H(x, y), at.Y * Unit);
                normals[i] = new Vector3(H(x - 1, y) - H(x + 1, y), 2 * Cell * Unit, H(x, y - 1) - H(x, y + 1)).Normalized();
                uvs[i] = at / MapSize;
            }

        int[] indices = new int[(columns - 1) * (rows - 1) * 6];
        int next = 0;
        for (int row = 0; row < rows - 1; row++)
            for (int column = 0; column < columns - 1; column++)
            {
                int a = row * columns + column, b = a + 1, c = a + columns, d = c + 1;
                foreach (int index in new[] { a, b, c, b, d, c }) indices[next++] = index;
            }

        Godot.Collections.Array arrays = new();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = vertices;
        arrays[(int)Mesh.ArrayType.Normal] = normals;
        arrays[(int)Mesh.ArrayType.TexUV] = uvs;
        arrays[(int)Mesh.ArrayType.Index] = indices;
        ArrayMesh mesh = new();
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
        return mesh;
    }
}
