using Godot;
using System.Collections.Generic;

/// <summary>What the menu screens share in the phone layout. The numbers are in STYLE_GUIDE.md, "Phone layout".</summary>
public static class PhoneMenu
{
	/// <summary>How much larger the menu theme's text is.</summary>
	private const float TextScale = 1.6f;

	private const int CheckBoxScale = 2;

	/// <summary>The space between two rows of an open dropdown, so a finger can pick one.</summary>
	private const int DropdownRowGap = 64;

	private static readonly Dictionary<Theme, Theme> _enlarged = new();

	/// <summary><paramref name="theme"/> with all its text enlarged, larger checkboxes and roomier dropdowns. Always the same copy for the same theme.</summary>
	public static Theme Enlarged(Theme theme)
	{
		if (_enlarged.TryGetValue(theme, out Theme large)) return large;

		large = (Theme)theme.Duplicate();
		large.DefaultFontSize = Scaled(theme.DefaultFontSize);
		foreach (string type in theme.GetFontSizeTypeList())
			foreach (string name in theme.GetFontSizeList(type))
				large.SetFontSize(name, type, Scaled(theme.GetFontSize(name, type)));
		large.SetConstant("v_separation", "PopupMenu", DropdownRowGap);
		foreach (string icon in theme.GetIconList("CheckBox"))
			large.SetIcon(icon, "CheckBox", Scaled(theme.GetIcon(icon, "CheckBox")));
		return _enlarged[theme] = large;
	}

	/// <summary>A checkbox draws its icon at the texture's own size, so the texture itself has to be larger.</summary>
	private static Texture2D Scaled(Texture2D icon)
	{
		Image image = icon.GetImage();
		if (image.IsCompressed()) image.Decompress();
		image.Resize(image.GetWidth() * CheckBoxScale, image.GetHeight() * CheckBoxScale, Image.Interpolation.Lanczos);
		return ImageTexture.CreateFromImage(image);
	}

	private static int Scaled(int size) => Mathf.RoundToInt(size * TextScale);
}
