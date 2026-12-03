using Godot;
using System.Collections.Generic;

/// <summary>
/// Autoload: the ~ key slides a console down over the top third of the screen, showing <see cref="ConsoleLog"/>.
/// Closed, it is hidden and takes no input except the ~ key itself. Debug mode only (<see cref="GameContext.IsDebugMode"/>):
/// freed outside it, and in headless and CLI runs.
/// </summary>
public partial class DebugConsole : CanvasLayer
{
    private const float SlideSeconds = 0.18f;
    private const int MaxParagraphs = ConsoleLog.Capacity;

    private static readonly Color Background = new(0.04f, 0.05f, 0.06f, 0.86f);
    private static readonly Color TextColor = new(0.80f, 0.84f, 0.80f);
    private static readonly Color TimeColor = new(0.45f, 0.50f, 0.50f);
    private static readonly Dictionary<string, Color> TagColors = new()
    {
        ["AI PICK"] = new(0.55f, 0.95f, 0.55f),
        ["AI CHOICE"] = new(0.55f, 0.85f, 0.95f),
        ["AGENDA"] = new(0.98f, 0.82f, 0.40f),
        ["AI persona"] = new(0.98f, 0.82f, 0.40f),
        ["PICK"] = new(0.85f, 0.70f, 0.98f),
        ["DANGER"] = new(0.95f, 0.55f, 0.45f),
    };

    private PanelContainer _panel;
    private RichTextLabel _text;
    private Label _header;
    private Tween _tween;
    private bool _open;
    private bool _hasLines;
    private long _nextSeq;
    private readonly List<ConsoleLog.Line> _pending = new();

    public override void _Ready()
    {
        if (GameContext.IsHeadless || !GameContext.IsDebugMode) { QueueFree(); return; }
        Layer = 120;
        ProcessMode = ProcessModeEnum.Always;
        ConsoleLog.Enabled = true;
        BuildUi();
        GetViewport().SizeChanged += Resize;
        Resize();
    }

    private void BuildUi()
    {
        var font = new SystemFont { FontNames = new[] { "Cascadia Mono", "Consolas", "Lucida Console", "Courier New", "monospace" } };
        _panel = new PanelContainer { Visible = false, MouseFilter = Control.MouseFilterEnum.Stop };
        var style = new StyleBoxFlat { BgColor = Background, BorderColor = new Color(0.35f, 0.75f, 0.45f, 0.7f), BorderWidthBottom = 2 };
        style.SetContentMarginAll(8);
        _panel.AddThemeStyleboxOverride("panel", style);
        AddChild(_panel);

        var column = new VBoxContainer();
        _panel.AddChild(column);
        _header = new Label { Text = "Debug log   ~ closes, mouse wheel scrolls back" };
        _header.AddThemeFontOverride("font", font);
        _header.AddThemeFontSizeOverride("font_size", 12);
        _header.AddThemeColorOverride("font_color", TimeColor);
        column.AddChild(_header);

        _text = new RichTextLabel
        {
            BbcodeEnabled = false, ScrollFollowing = true, SelectionEnabled = true, FocusMode = Control.FocusModeEnum.None,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill, AutowrapMode = TextServer.AutowrapMode.WordSmart,
        };
        _text.AddThemeFontOverride("normal_font", font);
        _text.AddThemeFontSizeOverride("normal_font_size", 14);
        _text.AddThemeColorOverride("default_color", TextColor);
        column.AddChild(_text);
    }

    /// <summary>Full width, a third of the height; parked just above the screen while closed.</summary>
    private void Resize()
    {
        Vector2 size = GetViewport().GetVisibleRect().Size;
        _panel.Size = new Vector2(size.X, Mathf.Round(size.Y / 3f));
        if (_tween == null || !_tween.IsRunning()) _panel.Position = new Vector2(0, _open ? 0 : -_panel.Size.Y);
    }

    public override void _UnhandledKeyInput(InputEvent @event)
    {
        if (@event is not InputEventKey { Pressed: true, Echo: false } key) return;
        if (key.Keycode != Key.Quoteleft && key.PhysicalKeycode != Key.Quoteleft) return;
        GetViewport().SetInputAsHandled();
        Toggle();
    }

    private void Toggle()
    {
        _open = !_open;
        _tween?.Kill();
        if (_open) { Drain(); _panel.Visible = true; }
        _tween = CreateTween().SetTrans(Tween.TransitionType.Cubic).SetEase(_open ? Tween.EaseType.Out : Tween.EaseType.In);
        _tween.TweenProperty(_panel, "position:y", _open ? 0f : -_panel.Size.Y, SlideSeconds);
        if (!_open) _tween.TweenCallback(Callable.From(() => _panel.Visible = false));
    }

    public override void _Process(double delta)
    {
        if (_panel.Visible) Drain();
    }

    /// <summary>Append the lines logged since the last drain, trimming the oldest past the cap.</summary>
    private void Drain()
    {
        _pending.Clear();
        _nextSeq = ConsoleLog.ReadSince(_nextSeq, _pending);
        foreach (ConsoleLog.Line line in _pending) Append(line);
        while (_text.GetParagraphCount() > MaxParagraphs) _text.RemoveParagraph(0);
    }

    private void Append(ConsoleLog.Line line)
    {
        string[] rows = line.Text.Split('\n');
        Color color = ColorFor(rows[0]);
        for (int i = 0; i < rows.Length; i++)
        {
            if (_hasLines) _text.Newline();
            _hasLines = true;
            _text.PushColor(TimeColor);
            _text.AddText(i == 0 ? line.Time.ToString("HH:mm:ss ") : "         ");
            _text.Pop();
            _text.PushColor(i == 0 ? color : TextColor);
            _text.AddText(i == 0 && line.Channel != "AI" ? $"[{line.Channel}] {rows[0]}" : rows[i]);
            _text.Pop();
        }
    }

    private static Color ColorFor(string text)
    {
        foreach ((string tag, Color color) in TagColors)
            if (text.StartsWith(tag)) return color;
        return TextColor;
    }
}
