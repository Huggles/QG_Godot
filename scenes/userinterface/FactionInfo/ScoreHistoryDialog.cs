using Godot;

/// <summary>
/// Score history, opened from the mini menu: a <see cref="ScoreOverview"/> in a modal.
/// Layout lives in ScoreHistoryDialog.tscn, an inherited scene of <see cref="MenuModal"/>'s shell.
/// </summary>
public partial class ScoreHistoryDialog : MenuModal
{
	private static readonly PackedScene Scene =
		GD.Load<PackedScene>("res://scenes/userinterface/FactionInfo/ScoreHistoryDialog.tscn");

	private static ScoreHistoryDialog _open;

	private ScoreOverview Overview => GetNode<ScoreOverview>("%ScoreOverview");
	private Button CloseButton => GetNode<Button>("%CloseButton");

	private Faction _selected;

	/// <summary>Opens the window on <paramref name="faction"/>, or switches the one already open to it.</summary>
	public static void Open(Node parent, Faction faction)
	{
		if (parent == null) return;
		if (IsInstanceValid(_open) && !_open.Resolved)
		{
			_open.Overview.Select(faction);
			return;
		}
		_open = Scene.Instantiate<ScoreHistoryDialog>();
		_open._selected = faction;
		parent.AddChild(_open);
	}

	public override void _Ready()
	{
		base._Ready();
		Guard.Try(ReadyInternal, "ScoreHistoryDialog._Ready");
	}

	private void ReadyInternal()
	{
		CloseButton.Pressed += Cancel;
		Overview.Select(_selected);
	}

	public override void _ExitTree()
	{
		if (_open == this) _open = null;
	}

	protected override void Cancel()
	{
		if (Resolved) return;
		Resolved = true;
		QueueFree();
	}
}
