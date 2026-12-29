using Godot;
using System;

/// <summary>The menus' "Ruleset" row, built in code beside an existing control. Item 0 is the standard game (id null).</summary>
public sealed class RulesetPicker
{
    private readonly OptionButton _option;
    private readonly Label _label;

    /// <summary>The player picked a ruleset, by id, or null for the standard game. Not raised by <see cref="Select"/>.</summary>
    public event Action<string> Changed;

    public RulesetPicker(Control after)
    {
        HBoxContainer row = new() { Name = "RulesetRow" };
        row.AddThemeConstantOverride("separation", 12);

        _label = new Label
        {
            Text = "GAMEOPTS_RULESET_LABEL",
            CustomMinimumSize = new Vector2(130, 0),
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = Control.MouseFilterEnum.Pass,
            TooltipText = "GAMEOPTS_RULESET_TOOLTIP",
        };
        _option = new OptionButton
        {
            Name = "RulesetOption",
            CustomMinimumSize = new Vector2(160, 50),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };

        row.AddChild(_label);
        row.AddChild(_option);
        after.AddSibling(row);

        _option.AddItem(Tr("RULESET_STANDARD"));
        _option.SetItemMetadata(0, string.Empty);
        foreach (RulesetInfo ruleset in RulesetLibrary.Offered())
        {
            _option.AddItem(ruleset.DisplayTitle);
            int index = _option.ItemCount - 1;
            _option.SetItemMetadata(index, ruleset.Id);
            _option.SetItemTooltip(index, ruleset.DisplayDescription);
        }
        _option.Select(0);
        RefreshTooltip();

        _option.ItemSelected += _ =>
        {
            RefreshTooltip();
            Changed?.Invoke(SelectedId);
        };
    }

    /// <summary>The chosen ruleset's id, or null for the standard game.</summary>
    public string SelectedId
    {
        get
        {
            string id = _option.Selected < 0 ? string.Empty : _option.GetItemMetadata(_option.Selected).AsString();
            return string.IsNullOrEmpty(id) ? null : id;
        }
    }

    /// <summary>Shows <paramref name="id"/> without emitting; one not offered here falls back to the standard game.</summary>
    public void Select(string id)
    {
        int index = 0;
        for (int i = 0; i < _option.ItemCount; i++)
            if (string.Equals(_option.GetItemMetadata(i).AsString(), id ?? string.Empty, StringComparison.OrdinalIgnoreCase))
                index = i;
        _option.Select(index);
        RefreshTooltip();
    }

    /// <summary>A save's ruleset, which may match no file here, as the only item, locked. Null is the standard game.</summary>
    public void ShowFixed(string title)
    {
        _option.Clear();
        _option.AddItem(title ?? Tr("RULESET_STANDARD"));
        _option.SetItemMetadata(0, string.Empty);
        _option.Select(0);
        _option.Disabled = true;
        _option.TooltipText = "GAMEOPTS_RULESET_FIXED_TOOLTIP";
    }

    /// <summary>The label's width and the dropdown's height, for a screen that lays its rows out larger.</summary>
    public void SetSize(float labelWidth, float height)
    {
        _label.CustomMinimumSize = new Vector2(labelWidth, 0);
        _option.CustomMinimumSize = new Vector2(160, height);
    }

    public void SetEditable(bool editable) => _option.Disabled = !editable;

    private void RefreshTooltip()
    {
        string description = _option.Selected > 0 ? _option.GetItemTooltip(_option.Selected) : string.Empty;
        _option.TooltipText = string.IsNullOrEmpty(description) ? "GAMEOPTS_RULESET_TOOLTIP" : description;
    }

    private static string Tr(string key) => TranslationServer.Translate(key);
}
