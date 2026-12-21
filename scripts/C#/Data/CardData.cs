using Godot;
using System;
using System.Collections.Generic;

public partial class CardData : DataObject
{
    public string UniqueName {get; set;}
    public string Number {get; set;}
    public string Label {get; set;}
    public string Text {get; set;}
    /// <summary>The translation key of Text, when not CARD_{UniqueName}_TEXT: a ruleset card that replaces one keeps its name but not its text.</summary>
    public string TextKey {get; set;}
    public string Type {get; set;}
    public string ExecutionClass {get; set;}
    // true = fires every time the trigger is met; false (default) = once per faction turn.
    public bool MultipleActivationsPerTurn { get; set; } = false;

    public CardType CardType
    {
        get
        {
            switch (Type)
            {
                case "BUILD_ARMY": return CardType.BUILD_ARMY;
                case "BUILD_NAVY": return CardType.BUILD_NAVY;
                case "LAND_BATTLE": return CardType.LAND_BATTLE;
                case "SEA_BATTLE": return CardType.SEA_BATTLE;
                case "STATUS": return CardType.STATUS;
                case "RESPONSE": return CardType.RESPONSE;
                case "EVENT": return CardType.EVENT;
                case "EW": return CardType.ECONOMIC_WARFARE;
                case "AIR_POWER": return CardType.AIR_POWER;
                case "BOLSTER": return CardType.BOLSTER;
                default: return CardType.NONE;
            }
        }
    }
}
