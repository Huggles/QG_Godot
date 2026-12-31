/// <summary>How much the game draws, against how much power it takes. The numbers are saved in the settings file.</summary>
public enum GraphicalDetail
{
    /// <summary>60 frames a second, no clouds or waves.</summary>
    Low = 0,
    /// <summary>120 frames a second, no clouds or waves.</summary>
    Medium = 1,
    /// <summary>120 frames a second, with a few clouds and waves on the 3D board.</summary>
    High = 2,
}
