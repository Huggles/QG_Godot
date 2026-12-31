using Godot;
using System;
using System.Threading.Tasks;

/// <summary>
/// "Pass me to Germany", with one Continue button: see <see cref="HotSeat"/>. Layout lives in
/// <c>res://scenes/userinterface/PassDeviceDialog.tscn</c>, an inherited scene of <see cref="MenuModal"/>'s shell.
/// </summary>
public partial class PassDeviceDialog : MenuModal
{
    private static readonly PackedScene Scene =
        GD.Load<PackedScene>("res://scenes/userinterface/PassDeviceDialog.tscn");

    private readonly TaskCompletionSource<bool> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Faction _faction;
    private IDisposable _registration;
    private Theme _desktopTheme;

    /// <summary>True once Continue is pressed; false when the prompt behind it is withdrawn or the game is left.</summary>
    public static Task<bool> PromptAsync(Node parent, Faction faction)
    {
        PassDeviceDialog dialog = Scene.Instantiate<PassDeviceDialog>();
        dialog._faction = faction;
        parent.AddChild(dialog);
        return dialog._result.Task;
    }

    public override void _Ready()
    {
        base._Ready();
        GetNode<Label>("%Title").Text = string.Format(Tr("HUD_HOT_SEAT_PASS"), GameTerms.FactionName(_faction));
        GetNode<TextureRect>("%Flag").Texture = StaticGameData.FactionDataMap[_faction].FlagTexture;
        GetNode<Button>("%ContinueButton").Pressed += () => Resolve(true);
        _desktopTheme = GetNode<Control>("Root").Theme;
        _registration = PendingLocalInput.Register(() => Resolve(false));
        PhoneLayout.Changed += ApplyLayout;
        ApplyLayout();
    }

    public override void _ExitTree()
    {
        PhoneLayout.Changed -= ApplyLayout;
        _registration?.Dispose();
        _result.TrySetResult(false);
    }

    private void ApplyLayout()
    {
        bool phone = PhoneLayout.IsActive;
        GetNode<Control>("Root").Theme = phone ? PhoneMenu.Enlarged(_desktopTheme) : _desktopTheme;
        GetNode<Label>("%Title").AddThemeFontSizeOverride("font_size", phone ? 72 : 44);
        GetNode<Control>("%Flag").CustomMinimumSize = new Vector2(0, phone ? 180 : 120);
        GetNode<Control>("%ContinueButton").CustomMinimumSize = phone ? new Vector2(520, 120) : new Vector2(300, 60);
        GetNode<Button>("%ContinueButton").AddThemeFontSizeOverride("font_size", phone ? 48 : 24);
    }

    private void Resolve(bool passed)
    {
        if (Resolved) return;
        Resolved = true;
        _result.TrySetResult(passed);
        QueueFree();
    }
}
