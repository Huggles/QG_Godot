using System.Threading.Tasks;

/// <summary>Sends the announced card from the trigger slot to the finished cards. Queued rather than called, so it runs after a flight still pending.</summary>
public class ClearCardAnnouncementAnimation : ChangeEventAnimation
{
    protected override Task AnimateForTargetFaction()
    {
        TriggerContextDisplay.Current?.ClearAnnouncement();
        return Task.CompletedTask;
    }
}
