using Godot;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

/// <summary>
/// What the realistic 3D board draws its ground from instead of the painted map: exact distances to coasts
/// and borders, who owns each point, and the climate. The painting is only read to find land; it is never shown.
/// </summary>
public class BoardLandscape
{
    private const int LineCells = 5;      // half the widest drawn line, in cells: land this close together is joined
    private const int SmallestIsland = 40; // cells; less is a scratch in the painting
    private const int ClimateCell = 8;    // map pixels per climate texel

    /// <summary>Country id + 1 per cell, without the gaps the drawn borders leave in the id map.</summary>
    public ImageTexture OwnerMap { get; }

    /// <summary>Map pixels to the coast (positive on land), to the nearest land border and to the nearest sea border.</summary>
    public ImageTexture FieldMap { get; }

    /// <summary>Open ground color, with how sandy it is in alpha.</summary>
    public ImageTexture GroundMap { get; }

    /// <summary>Tree color, with how much of the ground they cover in alpha.</summary>
    public ImageTexture ForestMap { get; }

    private readonly int _width, _height, _cell;
    private readonly float[] _coast, _landBorder;

    /// <param name="ids">Country id + 1 per cell, 0 where no silhouette reaches.</param>
    /// <param name="isLandId">By id + 1.</param>
    /// <param name="paint">The painted map as RGBA bytes.</param>
    public BoardLandscape(byte[] ids, int width, int cell, bool[] isLandId, byte[] paint, int paintWidth, Vector2 mapSize)
    {
        _width = width;
        _height = ids.Length / width;
        _cell = cell;

        bool[] land = FindLand(ids, isLandId, paint, paintWidth);
        byte[] owners = null;
        float[] seaBorder = null, landBorder = null, coast = null;
        Image ground = null, forest = null;
        Parallel.Invoke(
            () => coast = CoastDistance(land),
            () => (ground, forest) = PaintClimate(mapSize),
            () =>
            {
                byte[] landOwner = null, seaOwner = null;
                Parallel.Invoke(
                    () => landOwner = NearestOwner(i => land[i] && isLandId[ids[i]] ? ids[i] : (byte)0, 20),
                    () => seaOwner = NearestOwner(i => !land[i] && !isLandId[ids[i]] ? ids[i] : (byte)0, 60));
                owners = new byte[land.Length];
                for (int i = 0; i < land.Length; i++) owners[i] = land[i] ? landOwner[i] : seaOwner[i];
                Parallel.Invoke(
                    () => landBorder = BorderDistance(owners, land, true),
                    () => seaBorder = BorderDistance(owners, land, false));
            });
        _coast = coast;
        _landBorder = landBorder;

        Half[] field = new Half[land.Length * 4];
        Parallel.For(0, _height, y =>
        {
            for (int i = y * _width; i < (y + 1) * _width; i++)
            {
                field[i * 4] = (Half)coast[i];
                field[i * 4 + 1] = (Half)Math.Min(landBorder[i], 1000);
                field[i * 4 + 2] = (Half)Math.Min(seaBorder[i], 1000);
            }
        });
        byte[] bytes = new byte[field.Length * 2];
        Buffer.BlockCopy(Array.ConvertAll(field, BitConverter.HalfToInt16Bits), 0, bytes, 0, bytes.Length);
        FieldMap = ImageTexture.CreateFromImage(Image.CreateFromData(_width, _height, false, Image.Format.Rgbah, bytes));
        OwnerMap = ImageTexture.CreateFromImage(Image.CreateFromData(_width, _height, false, Image.Format.R8, owners));
        GroundMap = ImageTexture.CreateFromImage(ground);
        ForestMap = ImageTexture.CreateFromImage(forest);
    }

    /// <summary>Map pixels to the coast at a map point, positive on land.</summary>
    public float CoastAt(int x, int y) => _coast[Index(x, y)];

    public float LandBorderAt(int x, int y) => _landBorder[Index(x, y)];

    private int Index(int x, int y) => Math.Min(y / _cell, _height - 1) * _width + Math.Min(x / _cell, _width - 1);

    // ── Land and sea ─────────────────────────────────────────────────────────

    /// <summary>
    /// The painting where its color is clear, as it has bays and islands the silhouettes simplify; the
    /// silhouettes elsewhere. The ink between two countries is neither, and is closed over.
    /// </summary>
    private bool[] FindLand(byte[] ids, bool[] isLandId, byte[] paint, int paintWidth)
    {
        int paintHeight = paint.Length / 4 / paintWidth;
        bool[] land = new bool[ids.Length], blue = new bool[ids.Length];
        Parallel.For(0, _height, y =>
        {
            for (int x = 0; x < _width; x++)
            {
                int i = y * _width + x;
                int at = (Math.Min(y * paintHeight / _height, paintHeight - 1) * paintWidth + Math.Min(x * paintWidth / _width, paintWidth - 1)) * 4;
                int warmth = paint[at] - paint[at + 2];
                blue[i] = warmth < -25;
                bool atEdge = Math.Min(Math.Min(x, _width - x), Math.Min(y, _height - y)) * _cell < 160; // where the painting is worn
                land[i] = !blue[i] && (isLandId[ids[i]] || (warmth > 25 && (ids[i] == 0 || !atEdge)));
            }
        });
        float[] toLand = Distance(land);
        bool[] outside = Array.ConvertAll(toLand, d => d > LineCells);
        float[] inside = Distance(outside);
        for (int i = 0; i < land.Length; i++) land[i] |= !blue[i] && inside[i] > LineCells;
        DropSpecks(land, true);
        DropSpecks(land, false);
        return land;
    }

    /// <summary>Flips patches of land (or of water) too small to be meant.</summary>
    private void DropSpecks(bool[] land, bool value)
    {
        bool[] seen = new bool[land.Length];
        List<int> patch = new();
        for (int start = 0; start < land.Length; start++)
        {
            if (seen[start] || land[start] != value) continue;
            patch.Clear();
            patch.Add(start);
            seen[start] = true;
            for (int next = 0; next < patch.Count; next++)
            {
                int i = patch[next], x = i % _width;
                if (x > 0) Visit(i - 1);
                if (x < _width - 1) Visit(i + 1);
                if (i >= _width) Visit(i - _width);
                if (i < land.Length - _width) Visit(i + _width);
            }
            if (patch.Count < SmallestIsland)
                foreach (int i in patch) land[i] = !value;
        }

        void Visit(int i)
        {
            if (seen[i] || land[i] != value) return;
            seen[i] = true;
            patch.Add(i);
        }
    }

    private float[] CoastDistance(bool[] land)
    {
        float[] toLand = null, toSea = null;
        Parallel.Invoke(() => toLand = Distance(land), () => toSea = Distance(Array.ConvertAll(land, l => !l)));
        float[] signed = new float[land.Length];
        for (int i = 0; i < signed.Length; i++) signed[i] = (land[i] ? toSea[i] - 0.5f : 0.5f - toLand[i]) * _cell;
        return Smooth(Smooth(signed));
    }

    private float[] BorderDistance(byte[] owners, bool[] land, bool onLand)
    {
        bool[] border = new bool[owners.Length];
        for (int i = 0; i < owners.Length - _width - 1; i++)
        {
            if (land[i] != onLand || owners[i] == 0) continue;
            border[i] = Differs(i, i + 1) || Differs(i, i + _width);
        }
        float[] distance = Distance(border);
        for (int i = 0; i < distance.Length; i++) distance[i] *= _cell;
        return Smooth(distance);

        bool Differs(int i, int j) => land[j] == onLand && owners[j] != 0 && owners[j] != owners[i];
    }

    /// <summary>Evens out the steps of the cells: a 3x3 average.</summary>
    private float[] Smooth(float[] from)
    {
        float[] to = (float[])from.Clone();
        Parallel.For(1, _height - 1, y =>
        {
            for (int i = y * _width + 1; i < (y + 1) * _width - 1; i++)
                to[i] = (from[i - _width - 1] + from[i - _width] + from[i - _width + 1] + from[i - 1] + from[i] + from[i + 1]
                    + from[i + _width - 1] + from[i + _width] + from[i + _width + 1]) / 9;
        });
        return to;
    }

    private float[] Distance(bool[] target)
    {
        float[] d = new float[target.Length];
        for (int i = 0; i < d.Length; i++) d[i] = target[i] ? 0 : 1e6f;
        Spread(d, null);
        return d;
    }

    /// <summary>The nearest known owner of every cell, or 0 beyond its reach in cells.</summary>
    private byte[] NearestOwner(Func<int, byte> known, int reach)
    {
        byte[] owners = new byte[_width * _height];
        float[] d = new float[owners.Length];
        for (int i = 0; i < d.Length; i++)
        {
            owners[i] = known(i);
            d[i] = owners[i] > 0 ? 0 : 1e6f;
        }
        Spread(d, owners);
        for (int i = 0; i < d.Length; i++)
            if (d[i] > reach) owners[i] = 0;
        return owners;
    }

    /// <summary>Two-pass chamfer distance in cells, carrying each source's owner along when there are any.</summary>
    private void Spread(float[] d, byte[] owners)
    {
        const float diagonal = 1.4142f;
        for (int i = 0; i < d.Length; i++)
        {
            int x = i % _width;
            if (x > 0) Take(i, i - 1, 1);
            if (i < _width) continue;
            Take(i, i - _width, 1);
            if (x > 0) Take(i, i - _width - 1, diagonal);
            if (x < _width - 1) Take(i, i - _width + 1, diagonal);
        }
        for (int i = d.Length - 1; i >= 0; i--)
        {
            int x = i % _width;
            if (x < _width - 1) Take(i, i + 1, 1);
            if (i >= d.Length - _width) continue;
            Take(i, i + _width, 1);
            if (x < _width - 1) Take(i, i + _width + 1, diagonal);
            if (x > 0) Take(i, i + _width - 1, diagonal);
        }

        void Take(int i, int from, float step)
        {
            if (d[from] + step >= d[i]) return;
            d[i] = d[from] + step;
            if (owners != null) owners[i] = owners[from];
        }
    }

    // ── Climate ──────────────────────────────────────────────────────────────

    /// <param name="Reach">How far its places spread, in map pixels, against the others'.</param>
    /// <param name="Places">"x,y" map pixels, separated by spaces.</param>
    private sealed record Climate(string Ground, float Sand, string Trees, float Cover, float Reach, string Places);

    private static readonly Climate[] Climates =
    {
        // Temperate
        new("#6d7440", 0, "#33451f", 0.45f, 100, "150,520 330,560 480,470 250,680 1050,330 930,340 1130,520 1170,430 1320,470 1500,400 1600,470 1780,340 1950,330 1480,620 1290,650 "
            + "2970,480 2880,560 2850,700 2780,830 3150,600 3080,780 3440,1840 3330,1960 350,1800 3830,470 3240,1800 480,1600"),
        // Mediterranean and other dry scrub
        new("#8d8252", 0.1f, "#4c5429", 0.28f, 75, "1020,700 1000,820 1380,800 1480,770 1640,760 1080,880 1240,880 1700,850 3830,640 1400,1810 2780,1760 1880,760"),
        // Conifer forest
        new("#5b6440", 0, "#22362a", 0.85f, 120, "120,200 250,330 560,330 660,400 1480,130 1370,200 1700,200 1850,130 2200,180 2500,180 2750,150 2600,330 2950,250 3230,260 3680,120 3850,200 3950,300 3120,420"),
        // Steppe
        new("#8c8c57", 0.1f, "#5a6034", 0.08f, 95, "60,520 30,660 1850,500 2050,480 2150,570 2000,620 2550,470 2750,430 400,1720 1760,560"),
        // Tundra
        new("#7f7b62", 0, "#54593f", 0.12f, 80, "300,60 560,180 905,80 1330,60 1700,40 1950,40 2300,40 2700,40 3050,60 3300,60 3500,40 390,1890"),
        // Ice
        new("#e0e7ee", 0, "#cfd8e0", 0, 80, "640,20 720,30 800,40 470,30"),
        // Desert
        new("#c4a26a", 1, "#8b7a48", 0, 100, "1000,980 1150,960 1300,960 1450,930 1560,960 1550,1030 1800,1000 1900,1120 1780,900 1950,880 2060,900 2050,740 2150,710 2180,930 2400,730 "
            + "3880,780 3930,860 3980,880 40,790 1310,1680 1800,1260 325,1480"),
        // Cold desert and high plateau
        new("#9d8d6e", 0.4f, "#6f6a4a", 0.03f, 85, "2450,830 2560,890 2600,570 2500,620 2680,560"),
        // Red desert
        new("#ab6c42", 0.7f, "#6e6236", 0.08f, 110, "2800,1600 2900,1660 3000,1620 3050,1720 2860,1730"),
        // Savanna
        new("#9c8a4a", 0.1f, "#545b28", 0.32f, 95, "1050,1160 1250,1160 1450,1130 1540,1180 1650,1340 1600,1480 1450,1600 1540,1660 1640,1260 2250,1030 2320,1120 650,1440 760,1340 600,1550 "
            + "470,1060 2950,1510 3130,1500 3200,1620 1680,1660"),
        // Rainforest
        new("#50692f", 0, "#1d3d1a", 0.95f, 90, "1080,1260 1200,1290 1350,1350 1450,1400 1320,1430 450,1200 550,1230 430,1330 600,1300 680,1210 280,980 200,900 380,840 2310,1190 2420,1280 2510,1030 "
            + "2600,1050 2700,1080 2640,1220 2640,1310 2780,1310 2750,1420 2840,1370 2940,1070 2960,1180 3080,1310 3200,1350 1740,1610 2730,960 3560,900"),
    };

    /// <summary>Blends the hand-placed climates by nearness. The shader bends the edges, so no detail is needed here.</summary>
    private static (Image Ground, Image Forest) PaintClimate(Vector2 mapSize)
    {
        int width = Mathf.CeilToInt(mapSize.X / ClimateCell), height = Mathf.CeilToInt(mapSize.Y / ClimateCell);
        var anchors = Climates.SelectMany(climate => climate.Places.Split(' ').Select(place =>
        {
            string[] at = place.Split(',');
            return (X: float.Parse(at[0], CultureInfo.InvariantCulture), Y: float.Parse(at[1], CultureInfo.InvariantCulture), Near: 1 / (climate.Reach * climate.Reach),
                Ground: new Color(climate.Ground) { A = climate.Sand }, Trees: new Color(climate.Trees) { A = climate.Cover });
        })).ToArray();
        byte[] ground = new byte[width * height * 4], forest = new byte[ground.Length];
        Parallel.For(0, height, y =>
        {
            for (int x = 0; x < width; x++)
            {
                Color open = new(0, 0, 0, 0), trees = new(0, 0, 0, 0);
                float total = 0;
                foreach (var anchor in anchors)
                {
                    float dx = x * ClimateCell - anchor.X, dy = y * ClimateCell - anchor.Y;
                    float far = (dx * dx + dy * dy) * anchor.Near + 0.05f, weight = 1 / (far * far * far);
                    open += anchor.Ground * weight;
                    trees += anchor.Trees * weight;
                    total += weight;
                }
                Write(ground, (y * width + x) * 4, open / total);
                Write(forest, (y * width + x) * 4, trees / total);
            }
        });
        return (Image.CreateFromData(width, height, false, Image.Format.Rgba8, ground), Image.CreateFromData(width, height, false, Image.Format.Rgba8, forest));
    }

    private static void Write(byte[] to, int at, Color color)
    {
        to[at] = (byte)color.R8;
        to[at + 1] = (byte)color.G8;
        to[at + 2] = (byte)color.B8;
        to[at + 3] = (byte)color.A8;
    }
}
