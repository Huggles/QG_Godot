using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>
/// A ruleset: any scenario played with different cards and rules. One JSON file in <see cref="RulesetLibrary.Folder"/>,
/// every field optional; applied after the scenario and the expansions. Its text travels whole (StartSession, rejoin,
/// saves) so every peer builds from the same rules. New cards should number from 2000.
/// </summary>
public sealed class RulesetDefinition
{
    [JsonPropertyName("title")]
    public string Title { get; set; }

    [JsonPropertyName("description")]
    public string Description { get; set; }

    /// <summary>A test fixture; only a dev build lists it.</summary>
    [JsonPropertyName("debug")]
    public bool IsDebug { get; set; }

    /// <summary>Card definitions, in the shape of QGData_Cards_V2.json. One with an existing UniqueName replaces that card in place.</summary>
    [JsonPropertyName("cards")]
    public List<CardData> Cards { get; set; } = new();

    /// <summary>Deck changes, in the shape of an expansion's decks.json.</summary>
    [JsonPropertyName("decks")]
    public List<ExpansionContent.DeckAddition> Decks { get; set; } = new();

    /// <summary>RuleSet settings by property name, e.g. <c>{ "OpeningMulligans": 1 }</c>.</summary>
    [JsonPropertyName("rules")]
    public Dictionary<string, JsonElement> Rules { get; set; } = new();

    /// <summary>Mutators added to the scenario's, in its "mutators" shape.</summary>
    [JsonPropertyName("mutators")]
    public List<MutatorScenarioData> Mutators { get; set; } = new();

    /// <summary>An <see cref="IRulesetRules"/> class for rules that need code; runs after <see cref="Rules"/>.</summary>
    [JsonPropertyName("rulesClass")]
    public string RulesClass { get; set; }

    public static RulesetDefinition Parse(string json, string source)
    {
        try
        {
            return JsonSerializer.Deserialize<RulesetDefinition>(json) ?? throw new Exception("the file is empty");
        }
        catch (Exception e) when (e is JsonException or NotSupportedException)
        {
            throw new Exception($"Ruleset {source} is not valid: {e.Message}", e);
        }
    }

    /// <summary>
    /// A card with a known UniqueName replaces it where it stands, so decks, ids and personas keep naming it; it keeps
    /// the old Number and Label unless it gives its own. Any other card is appended, after the expansions' cards.
    /// </summary>
    public void ApplyCards(List<CardData> cards)
    {
        foreach (CardData card in Cards)
        {
            int at = cards.FindIndex(existing => existing.UniqueName == card.UniqueName);
            if (at < 0) { cards.Add(card); continue; }

            card.Number ??= cards[at].Number;
            card.Label ??= cards[at].Label;
            card.Type ??= cards[at].Type;
            cards[at] = card;
        }
    }

    /// <summary>Adds this ruleset to <paramref name="rules"/>; an unknown setting or class throws rather than play a game it did not describe.</summary>
    public void Configure(RuleSet rules)
    {
        foreach ((string name, JsonElement value) in Rules)
        {
            PropertyInfo property = typeof(RuleSet).GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
            if (property == null || property.SetMethod?.IsPublic != true)
                throw new Exception($"Ruleset '{Title}' sets rule '{name}', which is not a RuleSet setting");

            try
            {
                property.SetValue(rules, value.Deserialize(property.PropertyType));
            }
            catch (JsonException e)
            {
                throw new Exception($"Ruleset '{Title}' sets rule '{name}' to {value}, which is not a {property.PropertyType.Name}", e);
            }
        }

        if (string.IsNullOrEmpty(RulesClass)) return;

        Type type = TypeRegistry.Resolve(RulesClass);
        if (type == null || !typeof(IRulesetRules).IsAssignableFrom(type) || type.IsAbstract)
            throw new Exception($"Ruleset '{Title}' names rules class '{RulesClass}', which was not found or does not implement IRulesetRules");

        ((IRulesetRules)Activator.CreateInstance(type)).Configure(rules);
    }
}
