using System.Threading.Tasks;

/// <summary>Pops a played, activated or used card in beside the history strip, then settles it into the trigger slot until it is finished with.</summary>
public class ShowCardAnnouncementAnimation : ChangeEventAnimation
{
    private readonly int _cardId;
    private readonly string _title;
    private readonly bool _finished;

    /// <param name="finished">Go straight on to the finished cards instead of resting in the trigger slot.</param>
    public ShowCardAnnouncementAnimation(int cardId, string title, bool finished = false)
    {
        _cardId = cardId;
        _title = title;
        _finished = finished;
    }

    protected override Task AnimateForTargetFaction()
        => TriggerContextDisplay.Current?.AnnounceCard(_cardId, _title, _finished) ?? Task.CompletedTask;
}
