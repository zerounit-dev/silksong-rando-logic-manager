using Silksong_Rando_Logic_Manager.Authentication;

namespace Silksong_Rando_Logic_Manager.Services.Publishing;

public sealed record PendingPublishingAttempt(string Commit, long Epoch);
public sealed record AbandonDocumentation(PublishingPage Page, PendingPublishingAttempt Attempt);
public enum PublishingAbandonStatus { None, Completed, UndoIncomplete, CleanupIncomplete }
internal sealed class PublishingStaleAbandon() : Exception(Explanation)
{
    public const string Explanation = "That confirmation no longer names the current pending attempt. Nothing was abandoned. Review the current publishing status before choosing another action.";
}

public sealed partial class DocumentationPublishingService
{
    internal const string AbandonOperation = "Abandon publication";
    private const string AbandonedStage = "Publish attempt abandoned";
    private PublishingAbandonStatus abandonStatus;

    public Task<bool> AbandonAsync(LiveAccess access, AbandonDocumentation command) =>
        StartAuthorizedAsync(access, command.Page,
            new(AbandonOperation, 1, 2, "Checking GitHub for the retained publication commit."),
            _ =>
            {
                BeginTask(new(AbandonOperation, 1, 2, "Checking GitHub for the retained publication commit."));
                var current = journal!;
                if (git.Abandon(current, () =>
                {
                    lock (gate) { phase = current.Phase; PublishIdentity(); }
                    BeginTask(new(AbandonOperation, 2, 2, "Abandoning the attempt and restoring the local checkout."));
                }))
                {
                    BeginTask(new(AbandonOperation, 2, 2, "Finalizing the publication already confirmed on GitHub."));
                    FinalizeConfirmedPublication();
                    return Task.CompletedTask;
                }
                taskTiming!.Measure(PublishingMetric.Cleanup, () => storage.ClearTerminal(current));
                lock (gate) CompleteAbandonment();
                NotifyChanged();
                return Task.CompletedTask;
            }, validate: null, abandonTarget: command.Attempt ?? throw new ArgumentNullException(nameof(command)));

    private void CompleteAbandonment()
    {
        journal = null;
        changes = [];
        validation = [];
        roomReview = null;
        reviewError = null;
        mapPreflight = null;
        mapPreparation = null;
        progress = null;
        publishedUrl = null;
        error = null;
        phase = "Idle";
        stage = AbandonedStage;
        abandonStatus = PublishingAbandonStatus.Completed;
        PublishIdentity();
    }

    // Incomplete or terminal-but-not-retired evidence cannot admit another
    // publisher command. Keep the two cases distinguishable on every page.
    private bool ProjectAbandonBlock()
    {
        switch (journal?.Phase)
        {
            case PublishingJournal.Abandoning:
                abandonStatus = PublishingAbandonStatus.UndoIncomplete;
                stage = "Local undo did not finish";
                return true;
            case PublishingJournal.Abandoned:
                abandonStatus = PublishingAbandonStatus.CleanupIncomplete;
                stage = "Local base restored; staging cleanup did not finish";
                return true;
            default:
                return false;
        }
    }
}
