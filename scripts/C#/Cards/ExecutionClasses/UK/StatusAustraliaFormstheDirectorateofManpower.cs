using System.Collections.Generic;
using System.Threading.Tasks;
using Godot;

public partial class StatusAustraliaFormstheDirectorateofManpower : StatusCardLogic, ICountryTagModifier
{
    private static readonly List<Country> unlockedCountries = [Country.Australia];

    /// <summary>The space this card opens up for Army builds. It grants no build of its own — it
    /// re-tags Australia so any Army you may build may go there instead.</summary>
    public override TargetSet Targets() => TargetSet.Countries(unlockedCountries);

    public void ApplyTagModifiers(BoardState board, Faction faction)
    {
        CountryState australia = CountryState.ForEnum(unlockedCountries[0]);
        if (board.CanRecruit(faction, australia))
            board.Of(australia).Tags.Add(Tag.Buildable, faction);
    }

    public CountrySet ExtraBuildable(BoardState board, Faction faction)
    {
        CountryState australia = CountryState.ForEnum(unlockedCountries[0]);
        return board.CanRecruit(faction, australia) ? CountrySet.Of(australia.Id) : CountrySet.Empty;
    }
}