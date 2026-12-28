using PullPing.App;

namespace PullPing.Tests;

public sealed class DraftPictures
{
    [Fact]
    public async Task ReviewTriageReplyAndSummary()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            var store = Fixtures.SampleStore(at: TestSupport.T0);
            var review = Review(store);
            Save("draft-review", store, review);
            Save("draft-triage", store, Draft(store, "I_5", BackgroundAction.Triage) with
            {
                Summary = "A bug report; suggested labels: bug, needs-repro.",
                Body = "Thanks for the report, @dave. Which version are you on, and does it happen with an empty list only?",
            });
            Save("draft-reply", store, Draft(store, "D_1", BackgroundAction.Triage) with
            {
                NotCloned = true,
                Summary = "Asks how to sync an individual folder.",
                Body = "Add the folder under Include, then turn Sync All off.",
            });
            Save("draft-summary", store, review with
            {
                Action = BackgroundAction.Summarize,
                Body = "",
                Summary = "Bumps the build tools to 2.4.\nStill open: the lockfile.\nNeeds you: a review.",
            });
        });
    }

    [Fact]
    public async Task ChangedRefusedAndPosting()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            var store = Fixtures.SampleStore(at: TestSupport.T0);
            var review = Review(store);
            Save("draft-posting", store, review, posting: true);

            var pr = store.Tracked.Prs[review.PrID];
            store.SetTracked(state => state.Prs = state.Prs.SetItem(pr.Id, pr with { HeadOID = "9e8d7c6" }));
            Save("draft-changed-pull-request", store, review with
            {
                NotCloned = true,
                DiffCut = new(399_870, 1_234_567),
                DiscussionCut = new(199_990, 250_000),
            });

            store.SetTracked(state => state.Prs = state.Prs.SetItem(pr.Id, pr));
            store.Accounts = [Fixtures.Personal, Fixtures.Work with { AuthKind = AuthKind.Oauth, ClientID = GitHubOAuth.ReadOnlyClientID }];
            Save("draft-refusal", store, review);
        });
    }

    [Fact]
    public async Task FirstPostQuestion()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            var draft = Review(Fixtures.SampleStore(at: TestSupport.T0));
            WpfHost.Save("draft-first-post-question",
                () => DraftView.FirstPostQuestion(draft, enterPosts: false, () => { }, () => { }), DraftView.QuestionWidth, 0);
        });
    }

    [Fact]
    public async Task HebrewAndLongText()
    {
        if (!OperatingSystem.IsWindows()) return;
        await WpfHost.Run(() =>
        {
            var store = Fixtures.SampleStore(at: TestSupport.T0);
            var review = Review(store);
            Save("draft-hebrew", store, review with
            {
                Title = "עדכון כלי הבנייה לגרסה 2.4",
                Body = "העדכון כולל גרסה חדשה של כלי הבנייה.\n\nאנא עדכנו גם את הקובץ package-lock.json ובדקו שהגרסאות תואמות.",
            });

            var lines = Enumerable.Range(1, 130).Select(n =>
                $"{n}. Check that local builds and CI use the same tool version. See https://github.com/octo-org/gadgets for context.");
            Save("draft-long-text", store, review with
            {
                Title = string.Concat(Enumerable.Repeat("Check the build tools and update the lockfile before cutting the next release. ", 8)),
                Body = string.Join('\n', lines),
            }, width: DraftWindow.LeastWidth, height: DraftWindow.LeastHeight);
        });
    }

    private static BackgroundDraft Review(Store store) => Draft(store, "PR_3", BackgroundAction.Review) with
    {
        Head = "3f2a91c4d5e6f708192a3b4c5d6e7f8091a2b3c4",
        Verdict = BackgroundDraft.Verdicts.RequestChanges,
        Body = """
            Bumps the build tools to 2.4 and updates the CI image.

            **Findings**
            - Medium: `package-lock.json` still pins 2.3.1, so local builds and CI disagree.
            - Low: the changelog entry is missing.

            **Inline comments**
            - `.github/workflows/ci.yml:14`: Use the same version as the lockfile.
            """,
    };

    private static BackgroundDraft Draft(Store store, string prID, BackgroundAction action)
    {
        var pr = store.Tracked.Prs[prID];
        const string run = "0f3c1234-5678-4abc-8def-0123456789ab";
        return new(run, action, pr.Id, pr.Repo, pr.Number, pr.Url, pr.Title, pr.AccountID, store.AccountOf(pr.AccountID)!.Login,
            pr.HeadOID, AgentKind.Claude, run, "", false, store.Now.AddMinutes(-4), "", BackgroundDraft.Verdicts.None, "");
    }

    private static void Save(string name, Store store, BackgroundDraft draft, bool posting = false,
        int width = DraftWindow.StartWidth, int height = DraftWindow.StartHeight) =>
        WpfHost.Save(name, () => new DraftView(store, draft, posting), width, height);
}
