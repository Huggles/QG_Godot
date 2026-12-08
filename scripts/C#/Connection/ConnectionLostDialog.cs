using Godot;
using System.Threading.Tasks;

/// <summary>
/// The two questions a lost connection raises. The host, once a player has been unreachable for 30 s:
/// wait for them, save and quit, or hand their factions to a bot. A client, once the host is gone:
/// quit, its only way on — a client never saves a networked game. The host also gets the first
/// question, worded for it, when a player lets an input request run out its window.
///
/// Layout lives in <c>res://scenes/userinterface/Connection/ConnectionLostDialog.tscn</c>, an inherited
/// scene of <see cref="MenuModal"/>'s shell.
/// </summary>
public partial class ConnectionLostDialog : MenuModal
{
    /// <summary><see cref="Withdrawn"/>: closed from outside because the step asking is being torn down.</summary>
    public enum Choice { Wait, SaveAndQuit, Bot, Quit, Withdrawn }

    private static readonly PackedScene Scene =
        GD.Load<PackedScene>("res://scenes/userinterface/Connection/ConnectionLostDialog.tscn");

    private readonly TaskCompletionSource<Choice> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private string _title;
    private string _message;
    private bool _hostLost;
    private bool _canSave;
    private bool _offerBot = true;
    private string _botText = "HUD_CONN_BTN_BOT";

    /// <summary>
    /// The host's choice. Escape (or the dialog going away) means Wait: doing nothing is never the
    /// destructive answer. <paramref name="dialog"/> lets the caller dismiss it if the player returns.
    /// </summary>
    public static Task<Choice> PromptHostAsync(Node parent, string names, bool canSave, out ConnectionLostDialog dialog)
    {
        dialog = Scene.Instantiate<ConnectionLostDialog>();
        dialog._title = string.Format(TranslationServer.Translate("HUD_CONN_LOST_TITLE"), names);
        dialog._message = TranslationServer.Translate(canSave ? "HUD_CONN_LOST_MESSAGE_CAN_SAVE" : "HUD_CONN_LOST_MESSAGE_NO_SAVE");
        dialog._canSave = canSave;
        parent.AddChild(dialog);
        return dialog._result.Task;
    }

    /// <summary>
    /// The host's choice when <paramref name="names"/> left an input request unanswered. Bot reads
    /// "disconnect" here, since the player is still connected; <paramref name="offerBot"/> is false for
    /// the host's own prompt, which it cannot hand away.
    /// </summary>
    public static Task<Choice> PromptUnansweredAsync(Node parent, string names, bool canSave, bool offerBot,
        out ConnectionLostDialog dialog)
    {
        dialog = Scene.Instantiate<ConnectionLostDialog>();
        dialog._title = string.Format(TranslationServer.Translate("HUD_INPUT_TIMEOUT_TITLE"), names);
        string message = TranslationServer.Translate(offerBot ? "HUD_INPUT_TIMEOUT_MESSAGE_BOT" : "HUD_INPUT_TIMEOUT_MESSAGE_NO_BOT");
        dialog._message = canSave ? message : $"{message} {TranslationServer.Translate("HUD_INPUT_TIMEOUT_NO_SAVE")}";
        dialog._canSave = canSave;
        dialog._offerBot = offerBot;
        dialog._botText = "HUD_CONN_BTN_KICK_BOT";
        parent.AddChild(dialog);
        return dialog._result.Task;
    }

    /// <summary>A client's notice that the host is gone. Completes when Quit is pressed.</summary>
    public static Task<Choice> PromptHostLostAsync(Node parent)
    {
        ConnectionLostDialog dialog = Scene.Instantiate<ConnectionLostDialog>();
        dialog._title = "HUD_CONN_HOST_LOST_TITLE";
        dialog._message = "HUD_CONN_HOST_LOST_MESSAGE";
        dialog._hostLost = true;
        parent.AddChild(dialog);
        return dialog._result.Task;
    }

    public override void _Ready()
    {
        base._Ready();
        Guard.Try(ReadyInternal, "ConnectionLostDialog._Ready");
    }

    public override void _ExitTree() => _result.TrySetResult(_hostLost ? Choice.Quit : Choice.Wait);

    private void ReadyInternal()
    {
        GetNode<Label>("%Title").Text = _title;
        GetNode<Label>("%MessageLabel").Text = _message;

        Button wait = GetNode<Button>("%WaitButton");
        Button save = GetNode<Button>("%SaveQuitButton");
        Button bot = GetNode<Button>("%BotButton");
        Button quit = GetNode<Button>("%QuitButton");

        wait.Visible = save.Visible = !_hostLost;
        bot.Visible = !_hostLost && _offerBot;
        quit.Visible = _hostLost;
        save.Text = _canSave ? "HUD_CONN_BTN_SAVE_QUIT" : "HUD_CONN_BTN_QUIT";
        bot.Text = _botText;

        wait.Pressed += () => Resolve(Choice.Wait);
        save.Pressed += () => Resolve(Choice.SaveAndQuit);
        bot.Pressed += () => Resolve(Choice.Bot);
        quit.Pressed += () => Resolve(Choice.Quit);
    }

    /// <summary>Escape: Wait for the host, nothing for a client (it has to leave).</summary>
    protected override void Cancel()
    {
        if (!_hostLost) Resolve(Choice.Wait);
    }

    /// <summary>Close without a choice, because the question no longer stands (the player came back).</summary>
    public void Dismiss()
    {
        if (Resolved || !IsInstanceValid(this)) return;
        Resolve(Choice.Wait);
    }

    /// <summary>Close because the step asking is being torn down: the caller must not ask again.</summary>
    public void Withdraw()
    {
        if (Resolved || !IsInstanceValid(this)) return;
        Resolve(Choice.Withdrawn);
    }

    private void Resolve(Choice choice)
    {
        if (Resolved) return;
        Resolved = true;
        _result.TrySetResult(choice);
        QueueFree();
    }
}
