using System.Collections.Generic;

/// <summary>
/// A step mutator whose effect a fork can play: whether it runs on a board, and the events it would
/// apply there given the cards a player would pick. The bot's turn simulator plays it where the live
/// <see cref="StepMutatorRunner"/> runs <see cref="IStepMutator.Run"/>; one the simulator cannot play is skipped.
/// </summary>
public interface IForkableStepMutator : IStepMutator
{
    /// <summary><see cref="IStepMutator.ShouldRun"/> asked of <paramref name="board"/>.</summary>
    bool ShouldRunOn(BoardState board, Faction activeFaction);

    /// <summary>
    /// The events this mutator applies on <paramref name="board"/>, in order, with <paramref name="picked"/>
    /// as the player's choice where it asks one (ignored where it does not). Built, not applied.
    /// </summary>
    List<ChangeEvent> EventsOn(BoardState board, Faction activeFaction, IReadOnlyList<int> picked);
}
