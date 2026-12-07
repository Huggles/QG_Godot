/// <summary>
/// Implemented by status cards that need to inject or override country tags
/// (e.g. Buildable, Recruitable) after the standard GameStateCalculator pass.
/// Called once per faction recalculation, only for cards currently in the status zone.
/// </summary>
public interface ICountryTagModifier : IModifier
{
    Faction Faction { get; }
    void ApplyTagModifiers(BoardState board, Faction faction);

    /// <summary>The spaces this card adds to the faction's Buildable set: what ApplyTagModifiers tags, for the board masks.</summary>
    CountrySet ExtraBuildable(BoardState board, Faction faction) => CountrySet.Empty;

    /// <summary>The spaces this card adds to the faction's Recruitable set, likewise.</summary>
    CountrySet ExtraRecruitable(BoardState board, Faction faction) => CountrySet.Empty;
}
