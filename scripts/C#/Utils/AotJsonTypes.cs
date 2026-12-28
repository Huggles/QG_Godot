#if GODOT_IOS
using System.Collections.Generic;
using System.Text.Json.Serialization;

/// <summary>
/// Nothing calls this: compiling it is the point. iOS has no JIT, so a generic over a value type
/// (List&lt;Faction&gt;, Dictionary&lt;Faction, int&gt;, an enum's converter) only works if the ahead-of-time
/// compiler saw it. JsonSerializer reaches those through reflection, which the compiler cannot follow. The
/// source generator writes them out for every type reachable from the roots below, and the ordinary
/// JsonSerializer calls then find the code they need.
///
/// Add a line for each new root type passed to JsonSerializer. Members and [JsonDerivedType] subclasses of a
/// listed type are followed automatically. A missing one fails on iOS only, with "missing native code".
/// </summary>
[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(GameMessageDto))]
[JsonSerializable(typeof(List<GameMessageDto>))]
[JsonSerializable(typeof(InputRequest))]
[JsonSerializable(typeof(GameResult))]
[JsonSerializable(typeof(SaveGame))]
[JsonSerializable(typeof(MultiplayerGameStateSnapshot))]
[JsonSerializable(typeof(List<PlayerFactionAssignment>))]
[JsonSerializable(typeof(List<PlayerConnectionRow>))]
[JsonSerializable(typeof(List<CountryData>))]
[JsonSerializable(typeof(List<FactionData>))]
[JsonSerializable(typeof(List<CardData>))]
[JsonSerializable(typeof(List<DeckData>))]
[JsonSerializable(typeof(InitialGameStateData))]
[JsonSerializable(typeof(RulesetDefinition))]
[JsonSerializable(typeof(ExpansionManifest))]
[JsonSerializable(typeof(TutorialScriptData))]
[JsonSerializable(typeof(SfxSettingsFileData))]
[JsonSerializable(typeof(Dictionary<string, FactionPersonas>))]
internal partial class AotJsonTypes : JsonSerializerContext
{
}
#endif
