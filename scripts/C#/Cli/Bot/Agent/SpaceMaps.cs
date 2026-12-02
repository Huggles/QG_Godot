using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

/// <summary>
/// Two fixed maps per faction, built once a game from the map and the decks, and one array read to query.
///
/// The faction's own map: a flood from its capital, worth 1 there and <see cref="Decay"/> less per step out, half again on
/// a supply star (<see cref="StarBonus"/>: a far star is as far as any space), plus <see cref="MentionBonus"/> for each
/// time a card of its deck names the space ("Recruit an Italian Army in the Balkans"). Steps run over land and sea alike:
/// a piece stands on its kind of space, and an Army crosses a sea by its Navies.
///
/// The enemy map: <see cref="MentionBonus"/> for each time a card of an enemy deck names the space as a danger to pieces
/// there (<see cref="Mentions"/>); a card that recruits or scores there counts nothing, as our piece there blocks it. A space's worth to a
/// faction is its own value less the enemy's, the own value scaled by the space's use on the board now (<see cref="Use"/>:
/// how near it is to a star the team does not hold). <c>bot_space_maps=all|none|AXIS|ALLIES</c>, all by default.
/// </summary>
public static class SpaceMaps
{
    /// <summary>
    /// What a space keeps of its value per step from <paramref name="faction"/>'s capital: 0.8 (five steps out keep a third),
    /// 0.85 for the seafaring United Kingdom and Japan, 0.9 for the United States, whose war is four or five steps from home.
    /// <c>bot_space_decay</c> sets one rate for all.
    /// </summary>
    public static double Decay(Faction faction) => CliArgs.GetDouble("bot_space_decay", faction switch
    {
        Faction.UNITED_STATES => 0.9,
        Faction.UNITED_KINGDOM or Faction.JAPAN => 0.85,
        _ => 0.8,
    });

    /// <summary>Added on a supply star (<c>bot_space_star</c>).</summary>
    public static double StarBonus => CliArgs.GetDouble("bot_space_star", 0.5);

    /// <summary>Added for each card that names the space (<c>bot_space_mention</c>), each copy counting.</summary>
    public static double MentionBonus => CliArgs.GetDouble("bot_space_mention", 0.2);

    private static readonly object Gate = new();
    private static object _builtFor;
    private static Dictionary<Faction, double[]> _own = new(), _footing = new(), _enemy = new();

    public static bool Applies(Faction faction) => BotSides.Includes("bot_space_maps", "all", faction);

    /// <summary>The worth to <paramref name="faction"/> of a piece standing in <paramref name="countryId"/>: its own value less the enemy's.</summary>
    public static double Value(Faction faction, int countryId) => Own(faction, countryId) - Enemy(faction, countryId);

    /// <summary>The faction's own map value of a space, plus its persona's agenda pull toward it (<see cref="BotPersonas.Pull"/>).</summary>
    public static double Own(Faction faction, int countryId) => Read(_own, faction, countryId) + BotPersonas.Pull(faction, countryId);

    /// <summary>Steps from <paramref name="start"/> to every space: by Navy to a sea, by Army (a sea crossing costing more) to land.</summary>
    internal static int[] StepsFor(int start)
    {
        List<CountryState> countries = CountryState.AllCountryStates;
        int size = countries.Max(c => c.Id) + 1;
        int[] army = StepsFrom(start, size, SeaStepForArmies), navy = StepsFrom(start, size, 1);
        foreach (CountryState sea in countries.Where(c => c.IsSea)) army[sea.Id] = navy[sea.Id];
        return army;
    }

    public static double Enemy(Faction faction, int countryId) => Read(_enemy, faction, countryId);

    // ── Forward value ────────────────────────────────────────────────────────

    /// <summary>What the use of a space keeps per step from the nearest supply star the team does not hold (<c>bot_space_forward_decay</c>, 0.7).</summary>
    public static double ForwardDecay => CliArgs.GetDouble("bot_space_forward_decay", 0.7);

    public static bool ForwardApplies(Faction faction) => BotSides.Includes("bot_space_forward", "all", faction);

    private static int[] _stars = Array.Empty<int>();
    private static int[][] _armyFromStar = Array.Empty<int[]>(), _navyFromStar = Array.Empty<int[]>();

    /// <summary>Which supply stars (by index into the star list) <paramref name="team"/> holds on <paramref name="board"/>: read once per valuation.</summary>
    public static bool[] HeldStars(FactionTeam team, BoardState board)
    {
        Build();
        bool[] held = new bool[_stars.Length];
        for (int i = 0; i < _stars.Length; i++)
            foreach (Faction occupant in board.UnitsIn(CountryState.ForId(_stars[i])).Keys)
                if (StaticGameData.FactionTeamForFaction(occupant) == team) { held[i] = true; break; }
        return held;
    }

    /// <summary>
    /// What a piece in <paramref name="countryId"/> is for, 0 to 1: 1 on a star its team holds (income to earn and defend),
    /// else <see cref="ForwardDecay"/> per step to the nearest star it does not hold, along its own routes. A space behind
    /// the team's own coast that leads nowhere (Canada for the United States) is of little use, however close to home.
    /// </summary>
    public static double Use(int countryId, bool[] held) => Use(countryId, held, footing: false);

    /// <summary><see cref="Use"/>; with <paramref name="footing"/>, a held star counts as a step on the way to the next one.</summary>
    private static double Use(int countryId, bool[] held, bool footing)
    {
        Build();
        bool sea = CountryState.ForId(countryId)?.IsSea ?? false;
        int nearest = int.MaxValue;
        for (int i = 0; i < _stars.Length; i++)
        {
            if (held[i])
            {
                if (_stars[i] == countryId && !footing) return 1;
                continue;
            }
            nearest = Math.Min(nearest, (sea ? _navyFromStar : _armyFromStar)[i][countryId]);
        }
        return nearest == int.MaxValue ? 1 : Math.Pow(ForwardDecay, nearest);
    }

    /// <summary>
    /// A piece's worth with its use: its own map value times what it is for, less what enemy cards aim at it. The agenda's pull
    /// counts in full on a space it names (a target is worth reaching, star or not), and by its use on the way there.
    /// </summary>
    public static double Worth(Faction faction, int countryId, bool[] held) =>
        WorthOf(Read(_own, faction, countryId), BotPersonas.Pull(faction, countryId), BotPersonas.IsTarget(faction, countryId), Use(countryId, held), Enemy(faction, countryId));

    private static double WorthOf(double own, double pull, bool target, double use, double enemy) => own * use + (target ? pull : pull * use) - enemy;

    /// <summary>Whether a piece in a space a teammate earlier in turn order holds counts as a footing (<c>bot_space_shared=all|none|AXIS|ALLIES</c>, all by default).</summary>
    public static bool SharedApplies(Faction faction) => BotSides.Includes("bot_space_shared", "all", faction);

    /// <summary>
    /// The worth of a piece where a teammate already stands: a footing for the faction's own builds and battles (each needs a
    /// piece of its own beside them), not a second holding. So no star factor, and its use is the way to the next star.
    /// </summary>
    public static double FootingWorth(Faction faction, int countryId, bool[] held) =>
        WorthOf(Read(_footing, faction, countryId), BotPersonas.Pull(faction, countryId), BotPersonas.IsTarget(faction, countryId), Use(countryId, held, footing: true), Enemy(faction, countryId));

    private static double Read(Dictionary<Faction, double[]> map, Faction faction, int countryId)
    {
        Build();
        return map.TryGetValue(faction, out double[] values) && countryId >= 0 && countryId < values.Length ? values[countryId] : 0;
    }

    /// <summary>Builds both maps for the game in progress, once: keyed by its game state, so a new game builds afresh.</summary>
    private static void Build()
    {
        object game = GameSession.Current?.GameState;
        if (ReferenceEquals(game, _builtFor) || game == null) return;
        lock (Gate)
        {
            if (ReferenceEquals(game, _builtFor)) return;
            List<CountryState> countries = CountryState.AllCountryStates;
            int size = countries.Max(c => c.Id) + 1;
            Dictionary<Faction, double[]> mentions = Mentions(countries, size, out Dictionary<Faction, double[]> dangers);
            Dictionary<Faction, double[]> own = new(), footing = new(), enemy = new();

            foreach (Faction faction in StaticGameData.PlayableFactions)
            {
                if (FactionState.ForEnum(faction)?.FactionData.HomeSpaceCountryState is not { } home) continue;
                int[] armySteps = StepsFrom(home.Id, size, SeaStepForArmies), navySteps = StepsFrom(home.Id, size, 1);
                double[] values = new double[size], steady = new double[size];
                foreach (CountryState country in countries)
                {
                    int steps = country.IsSea ? navySteps[country.Id] : armySteps[country.Id];
                    double near = steps < int.MaxValue ? Math.Pow(Decay(faction), steps) : 0;
                    double named = MentionBonus * (mentions.GetValueOrDefault(faction)?[country.Id] ?? 0);
                    values[country.Id] = near * (country.IsSupply ? 1 + StarBonus : 1) + named;
                    // A footing where a teammate holds the space: the same, without the star (FootingWorth).
                    steady[country.Id] = near + named;
                }
                own[faction] = values;
                footing[faction] = steady;
            }
            foreach (Faction faction in own.Keys)
            {
                FactionTeam team = StaticGameData.FactionTeamForFaction(faction);
                double[] danger = new double[size];
                foreach ((Faction other, double[] named) in dangers)
                    if (StaticGameData.FactionTeamForFaction(other) != team)
                        for (int id = 0; id < size; id++) danger[id] += MentionBonus * named[id];
                enemy[faction] = danger;
            }
            // Steps from every supply star to every space, by Army and by Navy: the forward value's fixed half.
            int[] stars = countries.Where(c => c.IsSupply).Select(c => c.Id).ToArray();
            _armyFromStar = stars.Select(id => StepsFrom(id, size, SeaStepForArmies)).ToArray();
            _navyFromStar = stars.Select(id => StepsFrom(id, size, 1)).ToArray();
            _stars = stars;
            _own = own;
            _footing = footing;
            _enemy = enemy;
            _builtFor = game;
            if (CliArgs.Get("space_maps_out", "") is { Length: > 0 } path) Dump(path, countries);
        }
    }

    /// <summary>With <c>space_maps_out=path</c>: every faction's own and enemy value per space, highest first, for reading the maps.</summary>
    private static void Dump(string path, List<CountryState> countries)
    {
        System.Text.StringBuilder text = new();
        foreach ((Faction faction, double[] values) in _own)
        {
            text.AppendLine($"== {faction} (own - enemy = value)");
            foreach (CountryState c in countries.OrderByDescending(c => values[c.Id] - _enemy[faction][c.Id]))
                text.AppendLine($"  {c.Label,-24}{(c.IsSea ? "sea " : "land")}  {values[c.Id],5:0.00} - {_enemy[faction][c.Id],4:0.00} = {values[c.Id] - _enemy[faction][c.Id],5:0.00}");
            // Per agenda, a piece's worth at the opening (the team holding only its capitals): (own + pull) × use - enemy.
            FactionTeam team = StaticGameData.FactionTeamForFaction(faction);
            HashSet<int> capitals = StaticGameData.FactionsForTeam(team)
                .Select(f => FactionState.ForEnum(f)?.FactionData.HomeSpaceCountryState?.Id ?? -1).ToHashSet();
            bool[] held = _stars.Select(capitals.Contains).ToArray();
            foreach ((AgendaData agenda, double[] pull, bool[] targets) in BotPersonas.AllPulls(faction))
            {
                double Pulled(CountryState c) => pull != null && c.Id < pull.Length ? pull[c.Id] : 0;
                bool Named(CountryState c) => targets != null && c.Id < targets.Length && targets[c.Id];
                double Worth(CountryState c) => WorthOf(values[c.Id], Pulled(c), Named(c), Use(c.Id, held), _enemy[faction][c.Id]);
                text.AppendLine($"-- {faction} agenda {agenda.Id} own x use + pull (x use unless *named) - enemy = worth at the opening");
                foreach (CountryState c in countries.OrderByDescending(Worth))
                    text.AppendLine($"  {c.Label,-24}{(c.IsSea ? "sea " : "land")}  {values[c.Id],4:0.00} x {Use(c.Id, held),4:0.00} + {Pulled(c),5:0.00}{(Named(c) ? "*" : " ")} - {_enemy[faction][c.Id],4:0.00} = {Worth(c),5:0.00}");
            }
        }
        System.IO.File.WriteAllText(path, text.ToString());
    }

    /// <summary>What entering a sea costs on the Army map: an Army crosses one only by its faction's Navies.</summary>
    private const int SeaStepForArmies = 2;

    /// <summary>
    /// Steps from <paramref name="start"/> to every space over the map's own adjacency, entering a sea costing
    /// <paramref name="seaStep"/> and a land space 1.
    /// </summary>
    private static int[] StepsFrom(int start, int size, int seaStep)
    {
        int[] steps = Enumerable.Repeat(int.MaxValue, size).ToArray();
        PriorityQueue<int, int> open = new();
        steps[start] = 0;
        open.Enqueue(start, 0);
        while (open.TryDequeue(out int at, out int cost))
        {
            if (cost > steps[at]) continue;
            foreach (int next in CountryState.ForId(at).ConnectedCountryIds)
            {
                int through = cost + (CountryState.ForId(next).IsSea ? seaStep : 1);
                if (through >= steps[next]) continue;
                steps[next] = through;
                open.Enqueue(next, through);
            }
        }
        return steps;
    }

    /// <summary>
    /// How often each faction's cards name each space, every copy counting, and in <paramref name="dangers"/> how often as a
    /// danger to pieces there. A name followed by a verb, a piece or another faction ("Germany or Italy must", "a United Kingdom
    /// Army") is the faction, not the space.
    /// </summary>
    private static Dictionary<Faction, double[]> Mentions(List<CountryState> countries, int size, out Dictionary<Faction, double[]> dangers)
    {
        Dictionary<Faction, double[]> mentions = new();
        dangers = new();
        List<(int Id, Regex Name)> names = countries
            // "Italy is" is the faction; "Ukraine is about to be removed" and "Ukraine is not a Supply space" are the space.
            .Select(c => (c.Id, new Regex($@"\b{Regex.Escape(c.Label)}\b(?!'s|\s+(may|must|can|each|uses|gains|scores|loses|draws|discards|plays|recruits|builds|is(?!\s+(about|not\s+a\s+Supply))|Army|Navy|Armies|Navies)\b|\s+(or|and)\s+(the\s+)?[A-Z]\w*(\s+[A-Z]\w*)?\s+(may|must|can|each)\b)")))
            .ToList();
        foreach (CardState card in GameSession.Current.GameState.CardStates)
        {
            string text = card.CardData?.Text;
            if (string.IsNullOrEmpty(text)) continue;
            if (!mentions.TryGetValue(card.Faction, out double[] counts)) mentions[card.Faction] = counts = new double[size];
            if (!dangers.TryGetValue(card.Faction, out double[] danger)) dangers[card.Faction] = danger = new double[size];
            string[] clauses = text.Split('.', ';', ':');
            bool hostile = Hostile.IsMatch(text) || Holds.IsMatch(text);
            foreach ((int id, Regex name) in names)
            {
                if (!name.IsMatch(text)) continue;
                counts[id]++;
                if (hostile && clauses.Any(clause => name.IsMatch(clause) && (Hostile.IsMatch(clause) || Holds.IsMatch(clause) || !Places.IsMatch(clause)))) danger[id]++;
            }
        }
        return mentions;
    }

    /// <summary>
    /// A card that eliminates or battles is a danger where it names a space, unless that clause only puts its own piece there:
    /// "Recruit an Italian Army in the Balkans: then eliminate an Allied Army in Ukraine" threatens Ukraine, not the Balkans,
    /// while "after an Axis Army is built in India ... Eliminate the Army just built" threatens India.
    /// </summary>
    private static readonly Regex Hostile = new(@"\b(eliminate|battle)\b", RegexOptions.IgnoreCase);
    private static readonly Regex Places = new(@"\b(recruit|build)\b", RegexOptions.IgnoreCase);

    /// <summary>A card that holds a space against us (Stalingrad: "do not remove" its Army there) or denies it (Scorched Earth) is a danger there too.</summary>
    private static readonly Regex Holds = new(@"\b(do not remove|not a supply space)\b", RegexOptions.IgnoreCase);
}
