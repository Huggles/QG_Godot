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
/// The enemy map: <see cref="MentionBonus"/> for each time a card of an enemy deck names the space. A space's worth to a
/// faction is its own value less the enemy's. <c>bot_space_maps=all|none|AXIS|ALLIES</c>, all by default.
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
    private static Dictionary<Faction, double[]> _own = new(), _enemy = new();

    public static bool Applies(Faction faction) => BotSides.Includes("bot_space_maps", "all", faction);

    /// <summary>The worth to <paramref name="faction"/> of a piece standing in <paramref name="countryId"/>: its own value less the enemy's.</summary>
    public static double Value(Faction faction, int countryId) => Own(faction, countryId) - Enemy(faction, countryId);

    public static double Own(Faction faction, int countryId) => Read(_own, faction, countryId);

    public static double Enemy(Faction faction, int countryId) => Read(_enemy, faction, countryId);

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
            Dictionary<Faction, double[]> mentions = Mentions(countries, size);
            Dictionary<Faction, double[]> own = new(), enemy = new();

            foreach (Faction faction in StaticGameData.PlayableFactions)
            {
                if (FactionState.ForEnum(faction)?.FactionData.HomeSpaceCountryState is not { } home) continue;
                int[] armySteps = StepsFrom(home.Id, size, SeaStepForArmies), navySteps = StepsFrom(home.Id, size, 1);
                double[] values = new double[size];
                foreach (CountryState country in countries)
                {
                    int steps = country.IsSea ? navySteps[country.Id] : armySteps[country.Id];
                    values[country.Id] = (steps < int.MaxValue ? Math.Pow(Decay(faction), steps) : 0) * (country.IsSupply ? 1 + StarBonus : 1)
                                         + MentionBonus * (mentions.GetValueOrDefault(faction)?[country.Id] ?? 0);
                }
                own[faction] = values;
            }
            foreach (Faction faction in own.Keys)
            {
                FactionTeam team = StaticGameData.FactionTeamForFaction(faction);
                double[] danger = new double[size];
                foreach ((Faction other, double[] named) in mentions)
                    if (StaticGameData.FactionTeamForFaction(other) != team)
                        for (int id = 0; id < size; id++) danger[id] += MentionBonus * named[id];
                enemy[faction] = danger;
            }
            _own = own;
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
    /// How often each faction's cards name each space, every copy counting. A name followed by a verb ("The United Kingdom
    /// may build") is the faction acting, not the space.
    /// </summary>
    private static Dictionary<Faction, double[]> Mentions(List<CountryState> countries, int size)
    {
        Dictionary<Faction, double[]> mentions = new();
        List<(int Id, Regex Name)> names = countries
            .Select(c => (c.Id, new Regex($@"\b{Regex.Escape(c.Label)}\b(?!'s|\s+(may|must|can|gains|scores|loses|draws|discards|plays|recruits|builds|is)\b)")))
            .ToList();
        foreach (CardState card in GameSession.Current.GameState.CardStates)
        {
            string text = card.CardData?.Text;
            if (string.IsNullOrEmpty(text)) continue;
            if (!mentions.TryGetValue(card.Faction, out double[] counts)) mentions[card.Faction] = counts = new double[size];
            foreach ((int id, Regex name) in names)
                if (name.IsMatch(text)) counts[id]++;
        }
        return mentions;
    }
}
