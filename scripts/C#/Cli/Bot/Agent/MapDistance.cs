using System.Collections.Generic;

/// <summary>
/// Steps between any two spaces on the map, land and sea alike, ignoring who holds what. Built once per
/// map from the countries' neighbour lists; <see cref="Far"/> when there is no path.
/// </summary>
public static class MapDistance
{
    public const int Far = 1000;

    private static readonly object Gate = new();
    private static volatile List<CountryState> _map;
    private static Dictionary<int, int> _index;
    private static int[,] _steps;

    public static int Between(int fromId, int toId)
    {
        Build();
        Dictionary<int, int> index = _index;
        return index.TryGetValue(fromId, out int a) && index.TryGetValue(toId, out int b) ? _steps[a, b] : Far;
    }

    /// <summary>A breadth-first search from every space; rebuilt when the session's country list changes.</summary>
    private static void Build()
    {
        List<CountryState> map = CountryState.AllCountryStates;
        if (ReferenceEquals(map, _map)) return;
        lock (Gate)
        {
            if (ReferenceEquals(map, _map)) return;
            Dictionary<int, int> index = new();
            for (int i = 0; i < map.Count; i++) index[map[i].Id] = i;
            int[,] steps = new int[map.Count, map.Count];
            Queue<int> queue = new();
            for (int from = 0; from < map.Count; from++)
            {
                for (int to = 0; to < map.Count; to++) steps[from, to] = Far;
                steps[from, from] = 0;
                queue.Enqueue(from);
                while (queue.Count > 0)
                {
                    int at = queue.Dequeue();
                    foreach (int id in map[at].ConnectedCountryIds)
                        if (index.TryGetValue(id, out int next) && steps[from, next] == Far)
                        {
                            steps[from, next] = steps[from, at] + 1;
                            queue.Enqueue(next);
                        }
                }
            }
            _index = index;
            _steps = steps;
            _map = map;
        }
    }
}
