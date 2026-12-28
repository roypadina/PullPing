namespace PullPing;

/// <summary>`UpdateRules.Choices` as Settings shows them: one checkbox per group. Pure.</summary>
internal enum UpdateGroup { Discussions, Pulls, Comments, Reviews, Outcomes, Answered, Pushes, Ci, Labels, Draft }

internal static class UpdateGroupText
{
    extension(UpdateGroup group)
    {
        internal ValueList<EventKind> Kinds => group switch
        {
            UpdateGroup.Discussions => [EventKind.DiscussionOpened],
            UpdateGroup.Pulls => [EventKind.PullOpened],
            UpdateGroup.Comments => [EventKind.Comment],
            UpdateGroup.Reviews => [EventKind.ReviewApproved, EventKind.ReviewChangesRequested, EventKind.ReviewCommented],
            UpdateGroup.Outcomes => [EventKind.Merged, EventKind.Closed, EventKind.Reopened],
            UpdateGroup.Answered => [EventKind.Answered],
            UpdateGroup.Pushes => [EventKind.NewCommits],
            UpdateGroup.Ci => [EventKind.CiPassed, EventKind.CiFailed],
            UpdateGroup.Labels => [EventKind.Retitled, EventKind.Labeled],
            UpdateGroup.Draft => [EventKind.ReadyForReview, EventKind.ConvertedToDraft, EventKind.ReviewDismissed],
            _ => throw new ArgumentOutOfRangeException(nameof(group)),
        };

        internal string Title => group switch
        {
            UpdateGroup.Discussions => "New discussions",
            UpdateGroup.Pulls => "New pull requests",
            UpdateGroup.Comments => "Comments",
            UpdateGroup.Reviews => "Reviews",
            UpdateGroup.Outcomes => "Merged, closed, reopened",
            UpdateGroup.Answered => "Answer marked",
            UpdateGroup.Pushes => "Pushes",
            UpdateGroup.Ci => "CI results",
            UpdateGroup.Labels => "Labels and titles",
            UpdateGroup.Draft => "Draft and ready changes",
            _ => throw new ArgumentOutOfRangeException(nameof(group)),
        };
    }
}
