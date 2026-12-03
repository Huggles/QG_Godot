using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using static FactionMenuVisuals;

/// <summary>
/// Debug-only editor for the AI's personas and agendas (QGData_Personas.json), opened from the main menu's Extras.
/// Factions on the left, the faction's personas or agendas beside them, the picked one's details on the right. Edits go
/// to an edited copy (<see cref="PersonaOverrides"/>) as they are made; the game's defaults are never touched, and one
/// item or everything resets back to them.
/// </summary>
public partial class PersonaEditorScreen : Control
{
    private const string MenuScenePath = "res://scenes/menu/Menu.tscn";

    /// <summary>The persona list's last entry: the Spaces and StartCards every persona of the faction shares.</summary>
    private const string FactionWide = "";

    private const int FlagHeight = 30;
    private const double SaveDelay = 0.6;

    private enum Mode { Personas, Agendas }
    private enum Status { Default, Modified, New, Removed }

    private static readonly Color ColNew = new(0.56f, 0.8f, 0.5f);
    private static readonly Color ColError = new(0.85f, 0.54f, 0.54f);
    private static readonly Regex IdPattern = new("^[A-Za-z0-9_]+$");

    /// <summary>The space-list conditions of a switch rule: label, getter, setter.</summary>
    private static readonly (string Label, Func<AgendaWhen, List<string>> Get, Action<AgendaWhen, List<string>> Set)[] SpaceConditions =
    {
        ("Team holds all of", w => w.Holds, (w, v) => w.Holds = v),
        ("Team holds one of", w => w.HoldsAny, (w, v) => w.HoldsAny = v),
        ("Enemy stands in one of", w => w.EnemyHolds, (w, v) => w.EnemyHolds = v),
        ("Enemy in or next to one of", w => w.EnemyNear, (w, v) => w.EnemyNear = v),
        ("No enemy in or next to", w => w.NoEnemyNear, (w, v) => w.NoEnemyNear = v),
    };

    private Dictionary<string, FactionPersonas> _defaults;
    private Dictionary<string, FactionPersonas> _data;
    private Mode _mode = Mode.Personas;
    private Faction _faction = Faction.GERMANY;
    private string _selected;
    private bool _dirty;
    private double _saveIn;
    private bool _leaving;
    private int _restoreScroll = -1;
    private int _restoreFrames;

    private readonly Dictionary<Mode, Button> _tabs = new();
    private Label _title, _itemHeader, _detailHeader, _status;
    private VBoxContainer _factionList, _itemList, _details;
    private ScrollContainer _detailScroll;
    private Button _newButton, _duplicateButton, _deleteButton, _resetItemButton;
    private MenuPanelButton _backButton, _resetAllButton;

    private List<(string Id, string Label)> _spaces = new();
    private readonly Dictionary<Faction, List<(string Id, string Label)>> _cards = new();
    private readonly Dictionary<string, string> _cardLabels = new();

    public override void _Ready() => Guard.Try(ReadyInternal, "PersonaEditorScreen._Ready");

    private void ReadyInternal()
    {
        _title           = GetNode<Label>("%TitleLabel");
        _itemHeader      = GetNode<Label>("%ItemHeader");
        _detailHeader    = GetNode<Label>("%DetailHeader");
        _status          = GetNode<Label>("%StatusLabel");
        _factionList     = GetNode<VBoxContainer>("%FactionList");
        _itemList        = GetNode<VBoxContainer>("%ItemList");
        _details         = GetNode<VBoxContainer>("%Details");
        _detailScroll    = GetNode<ScrollContainer>("%DetailScroll");
        _newButton       = GetNode<Button>("%NewButton");
        _duplicateButton = GetNode<Button>("%DuplicateButton");
        _deleteButton    = GetNode<Button>("%DeleteButton");
        _resetItemButton = GetNode<Button>("%ResetItemButton");
        _backButton      = GetNode<MenuPanelButton>("%BackButton");
        _resetAllButton  = GetNode<MenuPanelButton>("%ResetAllButton");

        _backButton.ButtonText = "Back";
        _resetAllButton.ButtonText = "Reset all to defaults";
        _backButton.Pressed += OnBackPressed;
        _resetAllButton.Pressed += () => Guard.FireAndForget(ResetAllAsync, "PersonaEditorScreen.ResetAll");
        _newButton.Pressed += OnNew;
        _duplicateButton.Pressed += OnDuplicate;
        _deleteButton.Pressed += () => Guard.FireAndForget(DeleteAsync, "PersonaEditorScreen.Delete");
        _resetItemButton.Pressed += OnResetItem;

        LoadData();
        LoadPickers();
        BuildTabs();
        SetMode(Mode.Personas);
    }

    public override void _Process(double delta)
    {
        if (_dirty && (_saveIn -= delta) <= 0) Save();
        // A rebuilt form lays out over a frame or two; the scroll is put back once it has.
        if (_restoreScroll >= 0)
        {
            _detailScroll.ScrollVertical = _restoreScroll;
            if (--_restoreFrames <= 0) _restoreScroll = -1;
        }
    }

    public override void _ExitTree()
    {
        if (_dirty) Save();
    }

    // ── Data ──────────────────────────────────────────────────────────────────

    /// <summary>The defaults and the edited copy (the defaults again without one), both normalized and with every faction.</summary>
    private void LoadData()
    {
        _defaults = PersonaOverrides.Normalize(PersonaOverrides.Read(PersonaOverrides.DefaultPath));
        _data = null;
        if (PersonaOverrides.Exists)
        {
            try { _data = PersonaOverrides.Normalize(PersonaOverrides.Read(PersonaOverrides.EditedPath)); }
            catch (Exception e) { GD.PushError($"Persona editor: {PersonaOverrides.EditedPath} is not valid ({e.Message}); starting from the defaults"); }
        }
        _data ??= PersonaOverrides.Clone(_defaults);
        foreach (Faction faction in AllPlayableFactions)
        {
            _defaults.TryAdd(faction.ToString(), new FactionPersonas { Agendas = new(), Personas = new() });
            _data.TryAdd(faction.ToString(), new FactionPersonas { Agendas = new(), Personas = new() });
        }
    }

    /// <summary>The spaces and each faction's deck cards the pickers offer, read from the data files: no game is loaded on the menu.</summary>
    private void LoadPickers()
    {
        foreach (JsonElement country in ReadArray("res://assets/data/QGData_Countries_V2.json"))
            if (Str(country, "UniqueName") is { } name) _spaces.Add((name, Str(country, "Label") ?? name));
        _spaces = _spaces.OrderBy(s => s.Label, StringComparer.OrdinalIgnoreCase).ToList();

        List<string> folders = ExpansionRegistry.All.Select(e => e.ResFolder + "data/").ToList();
        foreach (string path in folders.Select(f => f + ExpansionContent.CardsFile).Prepend("res://assets/data/QGData_Cards_V2.json"))
        foreach (JsonElement card in ReadArray(path))
            if (Str(card, "UniqueName") is { } name) _cardLabels[name] = Str(card, "Label") ?? name;

        foreach (string path in folders.Select(f => f + ExpansionContent.DecksFile).Prepend("res://assets/data/QGData_Decks.json"))
        foreach (JsonElement deck in ReadArray(path))
        {
            if (!deck.TryGetProperty("FactionIndex", out JsonElement index)) continue;
            Faction faction = (Faction)index.GetInt32();
            List<(string Id, string Label)> own = _cards.TryGetValue(faction, out var list) ? list : _cards[faction] = new();
            foreach (string property in new[] { "Cards", "Add" })
                if (deck.TryGetProperty(property, out JsonElement cards) && cards.ValueKind == JsonValueKind.Array)
                    foreach (JsonElement entry in cards.EnumerateArray())
                        if (Str(entry, "CardName") is { } name && own.All(c => c.Id != name)) own.Add((name, _cardLabels.GetValueOrDefault(name, name)));
        }
        foreach (List<(string Id, string Label)> own in _cards.Values) own.Sort((a, b) => string.Compare(a.Label, b.Label, StringComparison.OrdinalIgnoreCase));
    }

    private static List<JsonElement> ReadArray(string path)
    {
        if (!FileAccess.FileExists(path)) return new();
        try
        {
            using JsonDocument document = JsonDocument.Parse(FileAccess.GetFileAsString(path).TrimStart('﻿'));
            return document.RootElement.ValueKind == JsonValueKind.Array ? document.RootElement.EnumerateArray().Select(e => e.Clone()).ToList() : new();
        }
        catch (Exception e)
        {
            GD.PushWarning($"Persona editor: could not read {path}: {e.Message}");
            return new();
        }
    }

    private static string Str(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private FactionPersonas Own => _data[_faction.ToString()];
    private FactionPersonas Original => _defaults[_faction.ToString()];

    private PersonaData Persona(string id) => Own.Personas.FirstOrDefault(p => p.Id == id);
    private PersonaData DefaultPersona(string id) => Original.Personas.FirstOrDefault(p => p.Id == id);
    private AgendaData Agenda(string id) => Own.Agendas.FirstOrDefault(a => a.Id == id);
    private AgendaData DefaultAgenda(string id) => Original.Agendas.FirstOrDefault(a => a.Id == id);

    private List<string> Ids(FactionPersonas own) =>
        _mode == Mode.Personas ? own.Personas.Select(p => p.Id).ToList() : own.Agendas.Select(a => a.Id).ToList();

    /// <summary>The list's items: the edited ones in their order, then any default the edit removed.</summary>
    private List<string> ItemIds()
    {
        List<string> mine = Ids(Own);
        return mine.Concat(Ids(Original).Where(id => !mine.Contains(id))).ToList();
    }

    private Status StatusOf(string id)
    {
        if (id == FactionWide) return SameFactionWide(Own, Original) ? Status.Default : Status.Modified;
        if (_mode == Mode.Personas)
        {
            PersonaData mine = Persona(id), original = DefaultPersona(id);
            return mine == null ? Status.Removed : original == null ? Status.New
                : PersonaOverrides.Same(mine, original, PersonaOverrides.Normalize) ? Status.Default : Status.Modified;
        }
        AgendaData agenda = Agenda(id), defaultAgenda = DefaultAgenda(id);
        return agenda == null ? Status.Removed : defaultAgenda == null ? Status.New
            : PersonaOverrides.Same(agenda, defaultAgenda, PersonaOverrides.Normalize) ? Status.Default : Status.Modified;
    }

    private static bool SameFactionWide(FactionPersonas a, FactionPersonas b)
    {
        object Shared(FactionPersonas f) => new { Spaces = f.Spaces is { Count: > 0 } ? f.Spaces : null, StartCards = f.StartCards is { Count: > 0 } ? f.StartCards : null };
        return PersonaOverrides.Json(Shared(a)) == PersonaOverrides.Json(Shared(b));
    }

    private bool FactionEdited(Faction faction)
    {
        string key = faction.ToString();
        return PersonaOverrides.Json(PersonaOverrides.Normalize(new Dictionary<string, FactionPersonas> { [key] = PersonaOverrides.Clone(_data[key]) }))
               != PersonaOverrides.Json(new Dictionary<string, FactionPersonas> { [key] = _defaults[key] });
    }

    private string NameOf(string id)
    {
        if (id == FactionWide) return "Every persona";
        string name = _mode == Mode.Personas ? (Persona(id) ?? DefaultPersona(id))?.Name : (Agenda(id) ?? DefaultAgenda(id))?.Name;
        return string.IsNullOrWhiteSpace(name) ? id : name;
    }

    private string DescriptionOf(string id) =>
        id == FactionWide ? "Spaces and start cards every persona of the faction shares"
        : _mode == Mode.Personas ? (Persona(id) ?? DefaultPersona(id))?.Description : (Agenda(id) ?? DefaultAgenda(id))?.Description;

    private List<(string Id, string Label)> AgendaItems() => Own.Agendas.Select(a => (a.Id, string.IsNullOrWhiteSpace(a.Name) ? a.Id : a.Name)).ToList();

    private List<(string Id, string Label)> CardItems() => _cards.GetValueOrDefault(_faction) ?? new();

    // ── Saving ────────────────────────────────────────────────────────────────

    /// <summary>After any edit: the lists' tags follow at once, the form is rebuilt for a structural one, the file a moment later.</summary>
    private void Changed(bool rebuild = false)
    {
        _dirty = true;
        _saveIn = SaveDelay;
        BuildFactionList();
        BuildItemList();
        if (rebuild) BuildDetails(keepScroll: true);
        else RenderDetailHeader();
        SetStatus("Editing…", MenuMuted);
    }

    private void Save()
    {
        _dirty = false;
        try
        {
            PersonaOverrides.Save(PersonaOverrides.Normalize(PersonaOverrides.Clone(_data)), _defaults);
            RenderSavedStatus();
        }
        catch (Exception e)
        {
            GD.PushError($"Persona editor: could not save {PersonaOverrides.EditedPath}: {e.Message}");
            SetStatus($"Could not save: {e.Message}", ColError);
        }
    }

    private void RenderSavedStatus()
    {
        if (PersonaOverrides.Exists) SetStatus("Edited copy saved. AI games in this build play it.", MenuBrass);
        else SetStatus("Game defaults: nothing edited.", MenuMuted);
        _status.TooltipText = ProjectSettings.GlobalizePath(PersonaOverrides.EditedPath);
    }

    private void SetStatus(string text, Color color)
    {
        _status.Text = text;
        _status.AddThemeColorOverride("font_color", color);
    }

    // ── Layout ────────────────────────────────────────────────────────────────

    /// <summary>The Personas / Agendas switch, styled as the menu theme's tabs.</summary>
    private void BuildTabs()
    {
        HBoxContainer box = GetNode<HBoxContainer>("%ModeTabs");
        Font font = box.GetThemeFont("font", "MenuSecondaryButton");
        foreach (Mode mode in Enum.GetValues<Mode>())
        {
            Button tab = new()
            {
                Text = mode.ToString(), ToggleMode = true, FocusMode = FocusModeEnum.None,
                CustomMinimumSize = new Vector2(200, 58), MouseDefaultCursorShape = CursorShape.PointingHand,
            };
            tab.AddThemeStyleboxOverride("normal", box.GetThemeStylebox("tab_unselected", "TabContainer"));
            tab.AddThemeStyleboxOverride("hover", box.GetThemeStylebox("tab_hovered", "TabContainer"));
            tab.AddThemeStyleboxOverride("pressed", box.GetThemeStylebox("tab_selected", "TabContainer"));
            tab.AddThemeStyleboxOverride("hover_pressed", box.GetThemeStylebox("tab_selected", "TabContainer"));
            tab.AddThemeColorOverride("font_color", MenuMuted);
            tab.AddThemeColorOverride("font_pressed_color", MenuBrass);
            tab.AddThemeColorOverride("font_hover_pressed_color", MenuBrass);
            tab.AddThemeFontOverride("font", font);
            tab.AddThemeFontSizeOverride("font_size", 28);
            tab.Pressed += () => SetMode(mode);
            box.AddChild(tab);
            _tabs[mode] = tab;
        }
    }

    private void SetMode(Mode mode)
    {
        _mode = mode;
        foreach ((Mode m, Button tab) in _tabs) tab.SetPressedNoSignal(m == mode);
        _title.Text = mode.ToString();
        _newButton.TooltipText = mode == Mode.Personas ? "A new persona for this faction" : "A new agenda for this faction";
        SelectFirst();
        RenderSavedStatus();
    }

    private void SelectFaction(Faction faction)
    {
        _faction = faction;
        SelectFirst();
    }

    private void SelectFirst() => Select(ItemIds().FirstOrDefault() ?? (_mode == Mode.Personas ? FactionWide : null));

    private void Select(string id)
    {
        _selected = id;
        BuildFactionList();
        BuildItemList();
        BuildDetails();
    }

    private void BuildFactionList()
    {
        Clear(_factionList);
        foreach (bool axis in new[] { true, false })
        {
            _factionList.AddChild(new Label { Text = axis ? "Axis" : "Allies", ThemeTypeVariation = "MenuSection" });
            foreach (Faction faction in AllPlayableFactions.Where(f => AxisSet.Contains(f) == axis))
            {
                Faction f = faction;
                bool edited = FactionEdited(f);
                _factionList.AddChild(Row(FactionNames[f], edited ? "Edited" : null, MenuBrass, f == _faction, false,
                    () => SelectFaction(f), FlagPaths[f], edited ? "Differs from the game defaults" : null));
            }
        }
    }

    private void BuildItemList()
    {
        Clear(_itemList);
        _itemHeader.Text = $"{FactionNames[_faction]} {(_mode == Mode.Personas ? "personas" : "agendas")}";
        foreach (string id in ItemIds())
        {
            string item = id;
            Status status = StatusOf(id);
            _itemList.AddChild(Row(NameOf(id), TagText(status), TagColor(status), id == _selected, status == Status.Removed,
                () => Select(item), null, DescriptionOf(id)));
        }
        if (_mode == Mode.Personas)
        {
            _itemList.AddChild(new HSeparator());
            Status shared = StatusOf(FactionWide);
            _itemList.AddChild(Row(NameOf(FactionWide), TagText(shared), TagColor(shared), _selected == FactionWide, false,
                () => Select(FactionWide), null, DescriptionOf(FactionWide)));
        }

        bool hasItem = _selected is { Length: > 0 } && StatusOf(_selected) != Status.Removed;
        _duplicateButton.Disabled = !hasItem;
        _deleteButton.Disabled = !hasItem;
    }

    private static string TagText(Status status) => status switch
    {
        Status.Modified => "Edited",
        Status.New => "New",
        Status.Removed => "Removed",
        _ => null,
    };

    private static Color TagColor(Status status) => status switch
    {
        Status.New => ColNew,
        Status.Removed => ColError,
        _ => MenuBrass,
    };

    /// <summary>One clickable list row in the skirmish seats' style: brass-framed when selected, dimmed when removed.</summary>
    private static Control Row(string text, string tag, Color tagColor, bool selected, bool dim, Action pressed, string flagPath, string tooltip)
    {
        PanelContainer panel = new() { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        StyleBoxFlat style = new()
        {
            BorderWidthLeft = 1, BorderWidthTop = 1, BorderWidthRight = 1, BorderWidthBottom = 1,
            CornerRadiusTopLeft = 3, CornerRadiusTopRight = 3, CornerRadiusBottomLeft = 3, CornerRadiusBottomRight = 3,
            ContentMarginLeft = 12, ContentMarginRight = 14, ContentMarginTop = 9, ContentMarginBottom = 9,
            BgColor = selected ? new Color(MenuBrass, 0.13f) : new Color(1, 1, 1, 0.025f),
            BorderColor = selected ? new Color(MenuBrass, 0.8f) : new Color(1, 1, 1, 0.08f),
        };
        panel.AddThemeStyleboxOverride("panel", style);

        HBoxContainer row = new() { MouseFilter = MouseFilterEnum.Ignore };
        row.AddThemeConstantOverride("separation", 12);
        if (flagPath != null)
            row.AddChild(new TextureRect
            {
                Texture = GD.Load<Texture2D>(flagPath), CustomMinimumSize = new Vector2(FlagHeight * 1.5f, FlagHeight),
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered, ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                MouseFilter = MouseFilterEnum.Ignore, Modulate = selected ? Colors.White : new Color(0.75f, 0.75f, 0.75f),
            });
        Label name = new()
        {
            Text = text, SizeFlagsHorizontal = SizeFlags.ExpandFill, VerticalAlignment = VerticalAlignment.Center,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis, MouseFilter = MouseFilterEnum.Ignore,
            AutoTranslateMode = AutoTranslateModeEnum.Disabled,
        };
        name.AddThemeColorOverride("font_color", dim ? new Color(MenuMuted, 0.6f) : selected ? MenuText : new Color(MenuText, 0.85f));
        row.AddChild(name);
        if (tag != null)
        {
            Label label = new() { Text = tag, ThemeTypeVariation = "MenuSection", VerticalAlignment = VerticalAlignment.Center, MouseFilter = MouseFilterEnum.Ignore };
            label.AddThemeColorOverride("font_color", tagColor);
            row.AddChild(label);
        }
        panel.AddChild(row);

        // Deferred: the click rebuilds the list this row is in.
        Button click = new() { Flat = true, FocusMode = FocusModeEnum.None, MouseDefaultCursorShape = CursorShape.PointingHand, TooltipText = tooltip ?? "" };
        click.Pressed += () => Callable.From(pressed).CallDeferred();
        click.MouseEntered += () => { if (!selected) style.BorderColor = new Color(1, 1, 1, 0.35f); };
        click.MouseExited += () => { if (!selected) style.BorderColor = new Color(1, 1, 1, 0.08f); };
        panel.AddChild(click);
        return panel;
    }

    private static void Clear(Node container)
    {
        foreach (Node child in container.GetChildren())
        {
            container.RemoveChild(child);
            child.QueueFree();
        }
    }

    // ── Details ───────────────────────────────────────────────────────────────

    private void BuildDetails(bool keepScroll = false)
    {
        int scroll = _detailScroll.ScrollVertical;
        Clear(_details);
        RenderDetailHeader();
        Status status = _selected == null ? Status.Default : StatusOf(_selected);
        _resetItemButton.Disabled = status is not (Status.Modified or Status.Removed);
        _resetItemButton.TooltipText = status == Status.New ? "A new item has no default: delete it instead" : "Throw away this item's edits";

        if (_selected == null) Note(_details, $"{FactionNames[_faction]} has no {_mode.ToString().ToLowerInvariant()}. New makes one.");
        else if (status == Status.Removed) Note(_details, "Removed from the edited copy: the AI no longer plays it. Reset to default brings it back.");
        else if (_selected == FactionWide) BuildFactionWide();
        else if (_mode == Mode.Personas) BuildPersona(Persona(_selected));
        else BuildAgenda(Agenda(_selected));

        if (keepScroll) { _restoreScroll = scroll; _restoreFrames = 3; }
        else _detailScroll.ScrollVertical = 0;
    }

    private void RenderDetailHeader() =>
        _detailHeader.Text = _selected == null ? "Details" : _selected == FactionWide ? $"{FactionNames[_faction]}: every persona" : NameOf(_selected);

    private void BuildPersona(PersonaData persona)
    {
        VBoxContainer identity = Section("Persona", null);
        IdField(identity, () => persona.Id, DefaultPersona(persona.Id) == null, id => Rename(persona, id));
        TextField(Field(identity, "Name"), persona.Name, v => { persona.Name = v; Changed(); });
        TextField(Field(identity, "Description"), persona.Description, v => { persona.Description = v; Changed(); });
        Picker(Field(identity, "Starts on"), AgendaItems(), persona.Start, v => { persona.Start = v; Changed(); }, "(the faction's first)");

        VBoxContainer cards = Section("Start cards",
            "Dealt to an AI seat in its opening hand, after the faction's own. A row of several cards is a chance group: one of them is dealt.");
        StartCardRows(cards, () => persona.StartCards, list => persona.StartCards = list);

        VBoxContainer rules = Section("Switch rules",
            $"Tried in order at each own card play once the agenda has been followed {BotPersonas.MinTurns} own turns; the first that applies and whose conditions all hold moves the persona to its agenda.");
        List<AgendaSwitch> switches = persona.Switch ?? new();
        for (int i = 0; i < switches.Count; i++) RuleBlock(rules, persona, switches[i], i);
        AddButton(rules, "+ Add rule", () =>
        {
            (persona.Switch ??= new()).Add(new AgendaSwitch { To = Own.Agendas.FirstOrDefault()?.Id, When = new AgendaWhen { RoundAtLeast = 5 } });
            Changed(true);
        });
    }

    private void RuleBlock(VBoxContainer parent, PersonaData persona, AgendaSwitch rule, int index)
    {
        PanelContainer panel = new();
        panel.AddThemeStyleboxOverride("panel", MenuRowStyle());
        VBoxContainer box = new();
        box.AddThemeConstantOverride("separation", 8);
        panel.AddChild(box);
        parent.AddChild(panel);

        HBoxContainer head = new();
        head.AddThemeConstantOverride("separation", 8);
        head.AddChild(new Label { Text = $"Rule {index + 1}", ThemeTypeVariation = "MenuSection", SizeFlagsHorizontal = SizeFlags.ExpandFill, VerticalAlignment = VerticalAlignment.Center });
        SmallButton(head, "Up", "Try this rule earlier", index == 0, () => Move(persona.Switch, index, -1));
        SmallButton(head, "Down", "Try this rule later", index == persona.Switch.Count - 1, () => Move(persona.Switch, index, 1));
        SmallButton(head, "Remove", "Remove this rule", false, () => { persona.Switch.RemoveAt(index); Changed(true); });
        box.AddChild(head);

        HFlowContainer from = new() { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        from.AddThemeConstantOverride("h_separation", 22);
        Field(box, "From", "The agendas it applies on; none ticked is any").AddChild(from);
        foreach (AgendaData agenda in Own.Agendas)
        {
            string id = agenda.Id;
            CheckBox check = new() { Text = string.IsNullOrWhiteSpace(agenda.Name) ? id : agenda.Name, ButtonPressed = rule.From?.Contains(id) == true };
            check.Toggled += on =>
            {
                rule.From ??= new();
                if (!on) rule.From.Remove(id);
                else if (!rule.From.Contains(id)) rule.From.Add(id);
                Changed();
            };
            from.AddChild(check);
        }
        foreach (string missing in rule.From?.Where(id => Agenda(id) == null) ?? Enumerable.Empty<string>())
            from.AddChild(new Label { Text = $"{missing} (unknown)", ThemeTypeVariation = "MenuMuted" });

        Picker(Field(box, "Switches to"), AgendaItems(), rule.To, v => { rule.To = v; Changed(); });
        Conditions(box, rule);
    }

    private void Conditions(VBoxContainer box, AgendaSwitch rule)
    {
        AgendaWhen when = rule.When;
        AgendaWhen When() => rule.When ??= new AgendaWhen();
        List<(string Label, Action Add)> unset = new();

        if (when?.RoundAtLeast is { } round)
        {
            HBoxContainer row = Field(box, "From round");
            NumberField(row, round, 1, 40, 1, v => { when.RoundAtLeast = (int)v; Changed(); });
            Spacer(row);
            SmallButton(row, "×", "Remove this condition", false, () => { when.RoundAtLeast = null; Changed(true); });
        }
        else unset.Add(("From round …", () => When().RoundAtLeast = 5));

        foreach ((string label, Func<AgendaWhen, List<string>> get, Action<AgendaWhen, List<string>> set) in SpaceConditions)
        {
            if (when != null && get(when) is { } spaces)
            {
                HBoxContainer row = Field(box, label);
                SpaceList(row, spaces);
                SmallButton(row, "×", "Remove this condition", false, () => { set(when, null); Changed(true); });
            }
            else unset.Add((label + " …", () => set(When(), new List<string> { _spaces.FirstOrDefault().Id })));
        }

        if (when?.CapitalThreatened is { } threatened)
        {
            HBoxContainer row = Field(box, "Capital");
            Picker(row, new() { ("threatened", "threatened: an enemy in or next to it"), ("safe", "safe: no enemy in or next to it") },
                threatened ? "threatened" : "safe", v => { when.CapitalThreatened = v == "threatened"; Changed(); });
            SmallButton(row, "×", "Remove this condition", false, () => { when.CapitalThreatened = null; Changed(true); });
        }
        else unset.Add(("Capital threatened or safe …", () => When().CapitalThreatened = true));

        if (when?.TargetsHeld == true)
        {
            HBoxContainer row = Field(box, "Targets held");
            row.AddChild(new Label { Text = "The team holds every target of weight 1 or more of the agenda it is on", ThemeTypeVariation = "MenuMuted",
                SizeFlagsHorizontal = SizeFlags.ExpandFill, AutowrapMode = TextServer.AutowrapMode.WordSmart });
            SmallButton(row, "×", "Remove this condition", false, () => { when.TargetsHeld = null; Changed(true); });
        }
        else unset.Add(("Agenda's main targets held", () => When().TargetsHeld = true));

        if (unset.Count == SpaceConditions.Length + 3)
            Note(box, "No conditions: it switches as soon as the agenda has had its turns.");
        if (unset.Count == 0) return;

        OptionButton add = new() { CustomMinimumSize = new Vector2(320, 44), SizeFlagsHorizontal = SizeFlags.ShrinkBegin };
        add.AddItem("+ Add condition");
        foreach (var (label, _) in unset) add.AddItem(label);
        add.ItemSelected += i =>
        {
            if (i <= 0) return;
            unset[(int)i - 1].Add();
            Changed(true);
        };
        box.AddChild(add);
    }

    /// <summary>A list of spaces, each its own picker with a remove button, and one to add a space.</summary>
    private void SpaceList(HBoxContainer row, List<string> spaces)
    {
        HFlowContainer flow = new() { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        flow.AddThemeConstantOverride("h_separation", 6);
        flow.AddThemeConstantOverride("v_separation", 6);
        row.AddChild(flow);
        for (int i = 0; i < spaces.Count; i++)
        {
            int index = i;
            OptionButton picker = Picker(flow, _spaces, spaces[i], v => { spaces[index] = v; Changed(); });
            picker.SizeFlagsHorizontal = SizeFlags.ShrinkBegin;
            picker.CustomMinimumSize = new Vector2(230, 44);
            SmallButton(flow, "×", "Remove this space", false, () => { spaces.RemoveAt(index); Changed(true); });
        }
        SmallButton(flow, "+", "Add a space", false, () => { spaces.Add(_spaces.FirstOrDefault(s => !spaces.Contains(s.Id)).Id ?? _spaces[0].Id); Changed(true); });
    }

    private void BuildAgenda(AgendaData agenda)
    {
        VBoxContainer identity = Section("Agenda", null);
        IdField(identity, () => agenda.Id, DefaultAgenda(agenda.Id) == null, id => Rename(agenda, id));
        TextField(Field(identity, "Name"), agenda.Name, v => { agenda.Name = v; Changed(); });
        TextField(Field(identity, "Description"), agenda.Description, v => { agenda.Description = v; Changed(); });
        CheckBox hold = new() { Text = "Pull counts on the targets alone, not spread around them", ButtonPressed = agenda.Hold, ClipText = true, SizeFlagsHorizontal = SizeFlags.ExpandFill };
        hold.Toggled += on => { agenda.Hold = on; Changed(); };
        Field(identity, "Hold").AddChild(hold);

        VBoxContainer targets = Section("Target spaces",
            $"Space value is pulled toward each target by its weight (1 a main target), keeping {BotPersonas.Decay:0.##} of it per step away; a negative weight is a space to avoid.");
        ValueRows(targets, () => agenda.Targets, d => agenda.Targets = d, _spaces, -3, 3, 0.1, 1, "+ Add target space");

        VBoxContainer cards = Section("Card floors",
            $"The VP below which the AI never prices the card while it holds it; a Status or Response also gets {BotPersonas.PlayShare:0.##} of its floor on top when played.");
        ValueRows(cards, () => agenda.Cards, d => agenda.Cards = d, CardItems(), 0, 20, 0.5, 3, "+ Add card");

        VBoxContainer used = Section("Used by", null);
        List<string> users = Own.Personas
            .Where(p => p.Start == agenda.Id || (p.Switch ?? new()).Any(s => s.To == agenda.Id || s.From?.Contains(agenda.Id) == true))
            .Select(p => string.IsNullOrWhiteSpace(p.Name) ? p.Id : p.Name).ToList();
        Note(used, users.Count == 0 ? "No persona starts on it or switches to or from it." : string.Join(", ", users));
    }

    private void BuildFactionWide()
    {
        VBoxContainer spaces = Section("Spaces",
            "Added flat to a space's worth for this faction under every agenda, not spread: a negative value keeps the AI out (the Caspian Sea).");
        ValueRows(spaces, () => Own.Spaces, d => Own.Spaces = d, _spaces, -3, 3, 0.1, 1, "+ Add space");

        VBoxContainer cards = Section("Start cards",
            "Dealt to every AI seat of this faction before its persona's own. A row of several cards is a chance group: one of them is dealt.");
        StartCardRows(cards, () => Own.StartCards, list => Own.StartCards = list);
    }

    /// <summary>Start card entries, one row each: a card, or a chance group of several of which one is dealt.</summary>
    private void StartCardRows(VBoxContainer parent, Func<List<JsonElement>> get, Action<List<JsonElement>> set)
    {
        List<JsonElement> entries = get() ?? new();
        for (int i = 0; i < entries.Count; i++)
        {
            int index = i;
            List<string> group = PersonaOverrides.Cards(entries[i]);
            void Store() { entries[index] = PersonaOverrides.Entry(group); set(entries); }

            HBoxContainer row = new();
            row.AddThemeConstantOverride("separation", 8);
            row.AddChild(new Label { Text = $"{i + 1}.", CustomMinimumSize = new Vector2(34, 0), ThemeTypeVariation = "MenuMuted", VerticalAlignment = VerticalAlignment.Center });
            HFlowContainer flow = new() { SizeFlagsHorizontal = SizeFlags.ExpandFill };
            flow.AddThemeConstantOverride("h_separation", 6);
            flow.AddThemeConstantOverride("v_separation", 6);
            row.AddChild(flow);
            for (int c = 0; c < group.Count; c++)
            {
                int slot = c;
                if (c > 0) flow.AddChild(new Label { Text = "or", ThemeTypeVariation = "MenuMuted", VerticalAlignment = VerticalAlignment.Center });
                OptionButton picker = Picker(flow, CardItems(), group[c], v => { group[slot] = v; Store(); Changed(); });
                picker.SizeFlagsHorizontal = SizeFlags.ShrinkBegin;
                picker.CustomMinimumSize = new Vector2(300, 44);
                if (group.Count > 1)
                    SmallButton(flow, "×", "Take this card out of the chance group", false, () => { group.RemoveAt(slot); Store(); Changed(true); });
            }
            SmallButton(flow, "+ or", "Make it a chance group: one of its cards is dealt", false, () =>
            {
                group.Add(CardItems().FirstOrDefault(c => !group.Contains(c.Id)).Id ?? group[0]);
                Store();
                Changed(true);
            });
            SmallButton(row, "Remove", "Remove this start card", false, () => { entries.RemoveAt(index); set(entries); Changed(true); });
            parent.AddChild(row);
        }
        AddButton(parent, "+ Add start card", () =>
        {
            if (CardItems().FirstOrDefault().Id is not { } card) return;
            entries.Add(PersonaOverrides.Entry(new List<string> { card }));
            set(entries);
            Changed(true);
        });
    }

    /// <summary>A name-to-number table (target weights, card floors, faction spaces), one row per entry in the data's order.</summary>
    private void ValueRows(VBoxContainer parent, Func<Dictionary<string, double>> get, Action<Dictionary<string, double>> set,
        List<(string Id, string Label)> items, double min, double max, double step, double added, string addText)
    {
        List<KeyValuePair<string, double>> pairs = get()?.ToList() ?? new();
        foreach ((string key, double value) in pairs)
        {
            string current = key;
            HBoxContainer row = new();
            row.AddThemeConstantOverride("separation", 12);
            Picker(row, items, key, next =>
            {
                Dictionary<string, double> now = get();
                if (now.ContainsKey(next)) { SetStatus($"{LabelOf(items, next)} is already listed", ColError); BuildDetails(keepScroll: true); return; }
                set(now.ToDictionary(p => p.Key == current ? next : p.Key, p => p.Value));
                Changed(true);
            });
            NumberField(row, value, min, max, step, v => { get()[current] = v; Changed(); });
            SmallButton(row, "Remove", "Remove this row", false, () => { get().Remove(current); Changed(true); });
            parent.AddChild(row);
        }
        AddButton(parent, addText, () =>
        {
            Dictionary<string, double> now = get() ?? new();
            if (items.FirstOrDefault(i => !now.ContainsKey(i.Id)).Id is not { } id) return;
            now[id] = added;
            set(now);
            Changed(true);
        });
    }

    private static string LabelOf(List<(string Id, string Label)> items, string id) => items.FirstOrDefault(i => i.Id == id).Label ?? id;

    // ── Form controls ─────────────────────────────────────────────────────────

    private VBoxContainer Section(string title, string hint)
    {
        VBoxContainer box = new();
        box.AddThemeConstantOverride("separation", 10);
        Label head = new() { Text = title, ThemeTypeVariation = "MenuKicker" };
        box.AddChild(head);
        if (hint != null) Note(box, hint);
        _details.AddChild(box);
        return box;
    }

    private static void Note(Container parent, string text) =>
        parent.AddChild(new Label { Text = text, ThemeTypeVariation = "MenuMuted", AutowrapMode = TextServer.AutowrapMode.WordSmart, AutoTranslateMode = AutoTranslateModeEnum.Disabled });

    private static HBoxContainer Field(Container parent, string label, string tooltip = null)
    {
        HBoxContainer row = new();
        row.AddThemeConstantOverride("separation", 12);
        row.AddChild(new Label
        {
            Text = label, CustomMinimumSize = new Vector2(190, 44), VerticalAlignment = VerticalAlignment.Center,
            SizeFlagsVertical = SizeFlags.ShrinkBegin, ThemeTypeVariation = "MenuMuted", TooltipText = tooltip ?? "",
            MouseFilter = tooltip != null ? MouseFilterEnum.Stop : MouseFilterEnum.Ignore,
        });
        parent.AddChild(row);
        return row;
    }

    private static LineEdit TextField(Container parent, string value, Action<string> changed, bool editable = true)
    {
        LineEdit edit = new()
        {
            Text = value ?? "", Editable = editable, SizeFlagsHorizontal = SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(0, 44),
            AutoTranslateMode = AutoTranslateModeEnum.Disabled,
        };
        if (changed != null) edit.TextChanged += v => changed(v);
        parent.AddChild(edit);
        return edit;
    }

    /// <summary>An id: fixed for one the defaults have, else committed on Enter or leaving the field, if valid.</summary>
    private void IdField(Container parent, Func<string> current, bool editable, Func<string, bool> rename)
    {
        LineEdit edit = TextField(Field(parent, "Id"), current(), null, editable);
        if (!editable)
        {
            edit.TooltipText = "A default's id is fixed (saves and the skirmish screen name it): duplicate it for a new one";
            return;
        }
        void Commit()
        {
            string next = edit.Text.Trim();
            if (next != current() && !rename(next)) edit.Text = current();
        }
        edit.TextSubmitted += _ => Commit();
        edit.FocusExited += Commit;
    }

    private OptionButton Picker(Container parent, List<(string Id, string Label)> items, string selected, Action<string> changed, string none = null)
    {
        OptionButton picker = new()
        {
            CustomMinimumSize = new Vector2(160, 44), SizeFlagsHorizontal = SizeFlags.ExpandFill, FitToLongestItem = false, ClipText = true,
            AutoTranslateMode = AutoTranslateModeEnum.Disabled,
        };
        List<string> ids = new();
        if (none != null) { picker.AddItem(none); ids.Add(null); }
        foreach ((string id, string label) in items) { picker.AddItem(label); ids.Add(id); }
        if (selected != null && !ids.Contains(selected)) { picker.AddItem($"{selected} (unknown)"); ids.Add(selected); }
        picker.Selected = Math.Max(ids.IndexOf(selected), 0);
        picker.TooltipText = selected ?? "";
        picker.ItemSelected += i => { picker.TooltipText = ids[(int)i] ?? ""; changed(ids[(int)i]); };
        parent.AddChild(picker);
        return picker;
    }

    private static void NumberField(Container parent, double value, double min, double max, double step, Action<double> changed)
    {
        SpinBox spin = new()
        {
            MinValue = min, MaxValue = max, Step = step, Value = value, AllowGreater = true, AllowLesser = true,
            CustomMinimumSize = new Vector2(150, 44),
        };
        spin.ValueChanged += v => changed(v);
        parent.AddChild(spin);
    }

    private static void SmallButton(Container parent, string text, string tooltip, bool disabled, Action pressed)
    {
        Button button = new() { Text = text, TooltipText = tooltip, Disabled = disabled, CustomMinimumSize = new Vector2(44, 44), SizeFlagsVertical = SizeFlags.ShrinkBegin };
        button.Pressed += () => Callable.From(pressed).CallDeferred();
        parent.AddChild(button);
    }

    private static void AddButton(Container parent, string text, Action pressed)
    {
        Button button = new() { Text = text, CustomMinimumSize = new Vector2(240, 44), SizeFlagsHorizontal = SizeFlags.ShrinkBegin };
        button.Pressed += () => Callable.From(pressed).CallDeferred();
        parent.AddChild(button);
    }

    private static void Spacer(Container parent) => parent.AddChild(new Control { SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore });

    private static void Move<T>(List<T> list, int index, int by)
    {
        int to = index + by;
        if (to < 0 || to >= list.Count) return;
        (list[index], list[to]) = (list[to], list[index]);
    }

    // ── Item actions ──────────────────────────────────────────────────────────

    private bool ValidId(string id)
    {
        string problem = string.IsNullOrEmpty(id) ? "An id cannot be empty"
            : !IdPattern.IsMatch(id) ? "An id is letters, digits and _ only"
            : Ids(Own).Contains(id) || Ids(Original).Contains(id) ? $"{id} is already taken" : null;
        if (problem != null) SetStatus(problem, ColError);
        return problem == null;
    }

    private string UniqueId(string stem)
    {
        HashSet<string> taken = Ids(Own).Concat(Ids(Original)).ToHashSet();
        string id = stem;
        for (int n = 2; taken.Contains(id); n++) id = stem + n;
        return id;
    }

    private bool Rename(PersonaData persona, string id)
    {
        if (!ValidId(id)) return false;
        persona.Id = id;
        _selected = id;
        Changed(true);
        return true;
    }

    /// <summary>A new agenda's id, and every persona of the faction that names it.</summary>
    private bool Rename(AgendaData agenda, string id)
    {
        if (!ValidId(id)) return false;
        string old = agenda.Id;
        foreach (PersonaData persona in Own.Personas)
        {
            if (persona.Start == old) persona.Start = id;
            foreach (AgendaSwitch rule in persona.Switch ?? new())
            {
                if (rule.To == old) rule.To = id;
                int at = rule.From?.IndexOf(old) ?? -1;
                if (at >= 0) rule.From[at] = id;
            }
        }
        agenda.Id = id;
        _selected = id;
        Changed(true);
        return true;
    }

    private void OnNew()
    {
        if (_mode == Mode.Personas)
        {
            string id = UniqueId("NewPersona");
            Own.Personas.Add(new PersonaData { Id = id, Name = "New persona", Start = Own.Agendas.FirstOrDefault()?.Id });
            _selected = id;
        }
        else
        {
            string id = UniqueId("NewAgenda");
            Own.Agendas.Add(new AgendaData { Id = id, Name = "New agenda" });
            _selected = id;
        }
        Changed(true);
    }

    private void OnDuplicate()
    {
        if (_selected is not { Length: > 0 } source) return;
        if (_mode == Mode.Personas && Persona(source) is { } persona)
        {
            PersonaData copy = PersonaOverrides.Clone(persona);
            copy.Id = UniqueId(persona.Id + "Copy");
            copy.Name = $"{persona.Name} (copy)";
            Own.Personas.Insert(Own.Personas.IndexOf(persona) + 1, copy);
            _selected = copy.Id;
        }
        else if (_mode == Mode.Agendas && Agenda(source) is { } agenda)
        {
            AgendaData copy = PersonaOverrides.Clone(agenda);
            copy.Id = UniqueId(agenda.Id + "Copy");
            copy.Name = $"{agenda.Name} (copy)";
            Own.Agendas.Insert(Own.Agendas.IndexOf(agenda) + 1, copy);
            _selected = copy.Id;
        }
        Changed(true);
    }

    /// <summary>
    /// A default item is removed from the edited copy (listed as Removed until reset); a new one is gone for good, so that asks
    /// first. An agenda a persona still names stays.
    /// </summary>
    private async Task DeleteAsync()
    {
        if (_selected is not { Length: > 0 } id || StatusOf(id) == Status.Removed) return;
        if (_mode == Mode.Agendas)
        {
            List<string> users = Own.Personas.Where(p => p.Start == id || (p.Switch ?? new()).Any(s => s.To == id || s.From?.Contains(id) == true))
                .Select(p => p.Name ?? p.Id).ToList();
            if (users.Count > 0) { SetStatus($"{NameOf(id)} is still used by {string.Join(", ", users)}", ColError); return; }
        }
        if (StatusOf(id) == Status.New
            && !await MenuNotice.ShowConfirmAsync(this, "Delete", $"Delete {NameOf(id)}? It is not a default, so it cannot be reset back.", "Delete"))
            return;
        if (!IsInstanceValid(this)) return;

        if (_mode == Mode.Personas) Own.Personas.Remove(Persona(id));
        else Own.Agendas.Remove(Agenda(id));
        if (!Ids(Original).Contains(id)) _selected = ItemIds().FirstOrDefault() ?? (_mode == Mode.Personas ? FactionWide : null);
        Changed(true);
    }

    /// <summary>The selected item back to its default, in the default's place when it had been removed.</summary>
    private void OnResetItem()
    {
        if (_selected == null) return;
        if (_selected == FactionWide)
        {
            Own.Spaces = PersonaOverrides.Clone(Original.Spaces);
            Own.StartCards = PersonaOverrides.Clone(Original.StartCards);
        }
        else if (_mode == Mode.Personas && DefaultPersona(_selected) is { } persona)
            Restore(Own.Personas, Original.Personas, persona, p => p.Id == _selected);
        else if (_mode == Mode.Agendas && DefaultAgenda(_selected) is { } agenda)
            Restore(Own.Agendas, Original.Agendas, agenda, a => a.Id == _selected);
        Changed(true);
    }

    private static void Restore<T>(List<T> mine, List<T> defaults, T original, Predicate<T> match)
    {
        T copy = PersonaOverrides.Clone(original);
        int at = mine.FindIndex(match);
        if (at >= 0) mine[at] = copy;
        else mine.Insert(Math.Min(defaults.IndexOf(original), mine.Count), copy);
    }

    private async Task ResetAllAsync()
    {
        if (!PersonaOverrides.Exists && !_dirty)
        {
            SetStatus("Already the game defaults.", MenuMuted);
            return;
        }
        bool reset = await MenuNotice.ShowConfirmAsync(this, "Reset all to defaults",
            "Throw away every edited, new and removed persona and agenda of every faction?", "Reset all");
        if (!reset || !IsInstanceValid(this)) return;

        _dirty = false;
        PersonaOverrides.Reset();
        _data = PersonaOverrides.Clone(_defaults);
        SelectFirst();
        RenderSavedStatus();
    }

    private void OnBackPressed()
    {
        if (_leaving) return;
        _leaving = true;
        if (_dirty) Save();
        SceneFlow.ChangeScene(this, MenuScenePath);
    }
}
