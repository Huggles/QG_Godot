using Godot;

/// <summary>
/// The Gameplay tab of <see cref="SettingsDialog"/>: presentation speed, debug verbosity, whether
/// display-only modals dismiss themselves, how big card modals draw their cards, how big the faction
/// banners are drawn, how big map names and hand cards are drawn, whether the hand-play
/// fan shows the active table cards, and whether empty reaction windows are answered for you (the
/// default of each faction's reaction toggle), and whether a card that names its one space places there without asking.
///
/// These three used to be loose <c>PanelContainer</c>s pinned to the top-left of
/// <c>user_interface.tscn</c> — permanent HUD clutter for settings that get changed once and then
/// left alone, and unreachable from the main menu. They live here now, alongside every other
/// setting, and there is exactly one place each is edited.
///
/// Applied live rather than staged behind an Apply button, as in <see cref="AudioSettingsPanel"/>:
/// each is a single cheap write, and none of them can leave the player unable to reach the control
/// that would undo it — which is the whole reason the Video tab stages instead.
/// </summary>
public partial class GameplaySettingsPanel : VBoxContainer
{
    private OptionButton _speed;
    private OptionButton _debugLevel;
    private CheckButton  _autoDismiss;
    private CheckButton  _activeCards;
    private CheckButton  _reactionPrompts;
    private CheckButton  _namedSpace;
    private CheckButton  _pennantsOpen;
    private OptionButton _chatHide;
    private OptionButton _modalCardSize;
    private OptionButton _bannerSize;
    private OptionButton _mapLabelSize;
    private OptionButton _handCardSize;

    public override void _Ready() => Guard.Try(ReadyInternal, "GameplaySettingsPanel._Ready");

    private void ReadyInternal()
    {
        _speed       = GetNode<OptionButton>("%SpeedOption");
        _debugLevel  = GetNode<OptionButton>("%DebugLevelOption");
        _autoDismiss = GetNode<CheckButton>("%AutoDismissToggle");
        _activeCards = GetNode<CheckButton>("%ActiveCardsToggle");
        _reactionPrompts = GetNode<CheckButton>("%ReactionPromptsToggle");
        _namedSpace  = GetNode<CheckButton>("%NamedSpaceToggle");
        _pennantsOpen = GetNode<CheckButton>("%PennantsOpenToggle");
        _chatHide    = GetNode<OptionButton>("%ChatHideOption");
        _modalCardSize = GetNode<OptionButton>("%ModalCardSizeOption");
        _bannerSize  = GetNode<OptionButton>("%BannerSizeOption");
        _mapLabelSize = GetNode<OptionButton>("%MapLabelSizeOption");
        _handCardSize = GetNode<OptionButton>("%HandCardSizeOption");

        // The picker entries are authored in the scene, and their *ids* — not their row order — are
        // the enum values the handlers below read back. Same guard as VideoSettingsPanel applies to
        // %DisplayModeOption, for the same reason: a mismatch silently stores a different value than
        // the one the player picked.
        AssertIdsMatchOrder(_speed, "%SpeedOption");
        AssertIdsMatchOrder(_debugLevel, "%DebugLevelOption");

        GameSettings settings = GameSettings.Instance;
        _speed.Selected            = (int)settings.PresentationSpeed;
        _debugLevel.Selected       = (int)settings.DebugLevel;
        _autoDismiss.ButtonPressed = settings.AutoDismissModal;
        _activeCards.ButtonPressed = settings.ShowActiveCardsInFan;
        _reactionPrompts.ButtonPressed = settings.AskOnlyWhenICanReact;
        _namedSpace.ButtonPressed = settings.AutoPlaceNamedSpace;
        _pennantsOpen.ButtonPressed = settings.FactionPennantsOpen;
        // Ids are the seconds themselves (0, 5, 10), so this one is looked up by id, not by row.
        _chatHide.Selected         = _chatHide.GetItemIndex(settings.ChatHideSeconds);
        // Ids are the percentages themselves, looked up by id like the chat timer.
        _modalCardSize.Selected    = _modalCardSize.GetItemIndex(settings.ModalCardPercent);
        _bannerSize.Selected       = _bannerSize.GetItemIndex(settings.BannerPercent);
        _mapLabelSize.Selected     = _mapLabelSize.GetItemIndex(settings.MapLabelPercent);
        _handCardSize.Selected     = _handCardSize.GetItemIndex(settings.HandCardPercent);

        // Wired after seeding: assigning Selected/ButtonPressed would otherwise write the value
        // straight back out again on open.
        _speed.ItemSelected += index =>
            GameSettings.Instance.SetPresentationSpeed((GameSpeed)_speed.GetItemId((int)index));
        _debugLevel.ItemSelected += index =>
            GameSettings.Instance.SetDebugLevel((DebugVerbosity)_debugLevel.GetItemId((int)index));
        _chatHide.ItemSelected += index =>
            GameSettings.Instance.SetChatHideSeconds(_chatHide.GetItemId((int)index));
        _modalCardSize.ItemSelected += index =>
            GameSettings.Instance.SetModalCardPercent(_modalCardSize.GetItemId((int)index));
        // Resizes the flagpole straight away when changed mid-game.
        _bannerSize.ItemSelected += index =>
        {
            GameSettings.Instance.SetBannerPercent(_bannerSize.GetItemId((int)index));
            FactionsContainer.Current?.ApplyBannerScale();
        };
        // Both re-draw straight away when changed mid-game: every country re-sizes its name, and an open
        // hand prompt is laid out again at the new card size (skipped while browsing, as below).
        _mapLabelSize.ItemSelected += index =>
        {
            GameSettings.Instance.SetMapLabelPercent(_mapLabelSize.GetItemId((int)index));
            EventBus.Instance.EmitSignal(EventBus.SignalName.MapLabelSizeChanged);
        };
        _handCardSize.ItemSelected += index =>
        {
            GameSettings.Instance.SetHandCardPercent(_handCardSize.GetItemId((int)index));
            if (!HandBrowsing.IsActive) InputManager.ShowCurrentCardPrompt();
        };
        _autoDismiss.Toggled += value =>
            GameSettings.Instance.SetAutoDismissModal(value);
        // The starting point of every faction's reaction toggle; a choice already made in a game stands.
        _reactionPrompts.Toggled += value =>
            GameSettings.Instance.SetAskOnlyWhenICanReact(value);
        _namedSpace.Toggled += value =>
            GameSettings.Instance.SetAutoPlaceNamedSpace(value);
        // Changed mid-game, it opens or closes every banner at once; a click still flips any one.
        _pennantsOpen.Toggled += value =>
        {
            GameSettings.Instance.SetFactionPennantsOpen(value);
            FactionsContainer.Current?.SetAllOpen(value);
        };
        _activeCards.Toggled += value =>
        {
            GameSettings.Instance.SetShowActiveCardsInFan(value);
            // The fan is drawn behind this dialog, so a prompt already open has to be re-drawn or the
            // toggle looks dead until the next one. Skipped while browsing another faction's hand —
            // re-drawing there would take the display off the browse without ending it.
            if (!HandBrowsing.IsActive) InputManager.ShowCurrentCardPrompt();
        };
    }

    private static void AssertIdsMatchOrder(OptionButton option, string optionName)
    {
        for (int i = 0; i < option.ItemCount; i++)
        {
            if (option.GetItemId(i) == i) continue;
            GD.PushError($"GameplaySettingsPanel: {optionName} item ids do not match their enum values.");
            return;
        }
    }
}
