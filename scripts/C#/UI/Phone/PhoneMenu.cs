using Godot;
using System.Collections.Generic;

/// <summary>What the menu screens share in the phone layout. The numbers are in STYLE_GUIDE.md, "Phone layout".</summary>
public static class PhoneMenu
{
	/// <summary>How much larger the menu theme's text is.</summary>
	private const float TextScale = 1.6f;

	/// <summary>The space between two rows of an open dropdown, so a finger can pick one.</summary>
	private const int DropdownRowGap = 64;

	private static readonly Dictionary<Theme, Theme> _enlarged = new();

	/// <summary><paramref name="theme"/> with all its text enlarged and roomier dropdowns. Always the same copy for the same theme.</summary>
	public static Theme Enlarged(Theme theme)
	{
		if (_enlarged.TryGetValue(theme, out Theme large)) return large;

		large = (Theme)theme.Duplicate();
		large.DefaultFontSize = Scaled(theme.DefaultFontSize);
		foreach (string type in theme.GetFontSizeTypeList())
			foreach (string name in theme.GetFontSizeList(type))
				large.SetFontSize(name, type, Scaled(theme.GetFontSize(name, type)));
		large.SetConstant("v_separation", "PopupMenu", DropdownRowGap);
		return _enlarged[theme] = large;
	}

	private static int Scaled(int size) => Mathf.RoundToInt(size * TextScale);
}
