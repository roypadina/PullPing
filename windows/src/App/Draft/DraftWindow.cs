using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using PadinaDesign;

namespace PullPing.App;

internal sealed class DraftWindow : PDWindow
{
    internal const int StartWidth = 620, StartHeight = 560, LeastWidth = 540, LeastHeight = 420;
    private readonly Store store;
    private readonly string runID;
    private bool closingForGood;

    internal static DraftWindow? Make(Store store, string runID) =>
        store.DraftOf(runID) is { } draft ? new(store, draft) : null;

    private DraftWindow(Store store, BackgroundDraft draft)
        : base(draft.WindowTitle, new DraftView(store, draft), StartWidth, StartHeight)
    {
        (this.store, runID) = (store, draft.RunID);
        (MinWidth, MinHeight) = (LeastWidth, LeastHeight);
        var view = (DraftView)Content;
        view.Posted += CloseForGood;
        PreviewKeyDown += (_, args) => view.HandleKey(args);
        Closed += (_, _) => closingForGood = true;
    }

    // The caller keeps the hidden window by run id. A normal close keeps the editor, including its undo history.
    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || closingForGood || store.DraftOf(runID) is null) return;
        e.Cancel = true;
        Hide();
    }

    // Also used when the app quits or Store removes the draft through another window.
    internal void CloseForGood()
    {
        if (closingForGood) return;
        closingForGood = true;
        Close();
    }
}

internal sealed class DraftView : Grid, IChanges
{
    internal const int QuestionWidth = 420;

    private readonly Store store;
    private readonly BackgroundDraft draft;
    private readonly TextBox? editor;
    private readonly PDButton primary;
    private string body;
    private DraftPost.Event choice;
    private string? error;
    private bool posting;

    private sealed record Byline(string Words);
    private sealed record Moved(bool Changed);
    private sealed record PostState(DraftPost.Event Choice, bool Posting, string? Refusal, string? Message);

    internal event Action? Posted;
    private event Action? Edited;
    event Action? IChanges.Changed
    {
        add { store.Changed += value; Edited += value; }
        remove { store.Changed -= value; Edited -= value; }
    }

    internal DraftView(Store store, BackgroundDraft draft, bool posting = false)
    {
        (this.store, this.draft, this.posting) = (store, draft, posting);
        body = draft.Body;
        choice = draft.Action == BackgroundAction.Review ? draft.InitialEvent(DraftText.Head(store, draft)) : DraftPost.Event.Comment;
        Margin = new Thickness(20);

        Add(Header().Margin(0, 0, 0, 12));
        if (draft.TriageSummary.Length > 0)
            Add(Selectable(draft.TriageSummary, "Summary", PDFont.Meta, PDColor.SecondaryInk, maxLines: 4).Margin(0, 0, 0, 12));

        if (draft.Action == BackgroundAction.Summarize)
        {
            Add(Selectable(draft.SummaryText, "Summary", PDFont.Body, PDColor.Ink), fill: true);
            primary = new PDButton("Copy", Copy, DraftText.CopyTip, PDButtonKind.Filled);
        }
        else
        {
            editor = new TextBox
            {
                Text = body,
                FlowDirection = PD.Direction(body),
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                VerticalContentAlignment = VerticalAlignment.Stretch,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            }.Named(draft.TextName);
            editor.TextChanged += (_, _) =>
            {
                body = editor.Text;
                editor.FlowDirection = PD.Direction(body);
                Edited?.Invoke();
            };
            Add(editor, fill: true);
            primary = new PDButton(DraftText.PostTitle(choice), Post, draft.PostTip(null), PDButtonKind.Filled);
        }

        if (draft.Action == BackgroundAction.Review)
        {
            Add(Choices().Margin(0, 12));
            Add(new Live<Moved>(store, () => new(DraftText.Head(store, draft) != draft.Head), ChangedHead));
        }

        var footer = Footer();
        if (editor is null) Add(footer);
        else
        {
            var message = Selectable("", "", PDFont.Meta, PDColor.RoleInk(PDRole.Fix), maxLines: 3).Margin(0, 12);
            var actions = PD.V(0, message, footer);
            Add(new Live<PostState>(this, ReadPostState, state =>
            {
                var title = DraftText.PostTitle(state.Choice);
                if (AutomationProperties.GetName(primary) != title) primary.Label(title);
                var tip = draft.PostTip(state.Refusal);
                primary.Tip(tip);
                AutomationProperties.SetHelpText(primary, tip);
                primary.IsEnabled = !state.Posting && state.Refusal is null;
                message.Visibility = state.Message is null ? Visibility.Collapsed : Visibility.Visible;
                if (state.Message is { } words && message.Text != words)
                {
                    message.Text = words;
                    message.FlowDirection = PD.Direction(words);
                }
                return actions;
            }));
        }
    }

    private void Add(UIElement element, bool fill = false)
    {
        SetRow(element, RowDefinitions.Count);
        RowDefinitions.Add(new RowDefinition { Height = fill ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
        Children.Add(element);
    }

    private FrameworkElement Header()
    {
        var heading = PD.Said(draft.Heading[..^draft.Title.Length], PDFont.Headline, lines: 2).Heading(1);
        var title = PD.Said(draft.Title, PDFont.Headline);
        var titleRun = new Span { FlowDirection = title.FlowDirection };
        while (title.Inlines.FirstInline is { } inline)
        {
            title.Inlines.Remove(inline);
            titleRun.Inlines.Add(inline);
        }
        heading.Inlines.Add(titleRun);
        heading.Named(draft.Heading);
        var fullHeading = PD.Said(draft.Heading, PDFont.Body, wrap: true);
        fullHeading.MaxWidth = QuestionWidth;
        heading.ToolTip = fullHeading;
        var byline = new Live<Byline>(store, () => new(draft.Byline(store.Now)),
            line => PD.Text(line.Words, PDFont.Meta, PDColor.SecondaryInk, wrap: true));
        return PD.V(3, [heading, byline, .. draft.Notes.Select(note => note.Warning
            ? Warning(note.Text) : PD.Text(note.Text, PDFont.Meta, PDColor.SecondaryInk, wrap: true))]);
    }

    private FrameworkElement Choices()
    {
        var buttons = RawValue.All<DraftPost.Event>().Select(e =>
        {
            var button = new RadioButton { Content = PD.Text(e.Title, PDFont.Body), IsChecked = choice == e, IsTabStop = choice == e }.Named(e.Title);
            button.Checked += (_, _) =>
            {
                button.IsTabStop = true;
                choice = e;
                Edited?.Invoke();
            };
            button.Unchecked += (_, _) => button.IsTabStop = false;
            return button;
        }).ToArray();
        var radios = new PDFlow(8, buttons);
        KeyboardNavigation.SetTabNavigation(radios, KeyboardNavigationMode.Once);
        radios.PreviewKeyDown += (_, e) =>
        {
            if (Keyboard.Modifiers != ModifierKeys.None || e.Key is not (Key.Left or Key.Right or Key.Up or Key.Down)) return;
            var index = Array.FindIndex(buttons, button => button.IsKeyboardFocusWithin);
            if (index < 0) return;
            var step = e.Key is Key.Left or Key.Up ? -1 : 1;
            var next = buttons[(index + step + buttons.Length) % buttons.Length];
            next.IsChecked = true;
            next.Focus();
            e.Handled = true;
        };
        var caption = $"Post as @{draft.Login}:";
        return new PDFlow(8, PD.Said(caption, PDFont.Body).Tip(caption), radios.Named(caption));
    }

    private FrameworkElement ChangedHead(Moved state) => state.Changed
        ? PD.Fill(Warning(DraftText.Changed), right: new PDButton(DraftText.RunAgain,
            () => store.StartBackground(BackgroundAction.Review, draft.PrID, null), DraftText.RunAgainTip, small: true).Margin(8, 0))
            .Margin(0, 12)
        : new Border { Visibility = Visibility.Collapsed };

    private static FrameworkElement Warning(string words)
    {
        var ink = PDColor.RoleInk(PDRole.Turn);
        return PD.Fill(PD.Text(words, PDFont.Meta, ink, wrap: true),
            left: AppIcons.Icon(PDGlyph.Warning, PDFont.Meta.Size, ink).Margin(0, 0, 6));
    }

    private FrameworkElement Footer()
    {
        var buttons = new PDFlow(8,
            new PDButton("Discard…", Discard, DraftText.DiscardTip),
            new PDButton("Open Session", () => store.OpenBackgroundSession(draft.RunID), DraftText.SessionTip),
            new PDButton("Open on GitHub", () => { if (draft.Url.Scheme == "https") store.Windows.Open(draft.Url); }, DraftText.OpenTip));
        var row = new Grid
        {
            ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } },
            Children = { buttons, primary.Margin(8, 0) },
        };
        SetColumn(primary, 1);
        return row.Margin(0, 12);
    }

    private static TextBox Selectable(string text, string name, PDFont font, string ink, int maxLines = int.MaxValue)
    {
        var field = new PDSelectable(text, font, ink)
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxLines = maxLines,
            IsReadOnlyCaretVisible = true,
        };
        if (name.Length > 0) field.Named(name);
        field.SetResourceReference(FocusVisualStyleProperty, "PD.Focus");
        return field;
    }

    private PostState ReadPostState()
    {
        var refusal = DraftText.Refusal(store, draft, body, choice);
        return new(choice, posting, refusal, error ?? refusal);
    }

    private void Copy() => store.Windows.Copy(draft.SummaryText);

    private void Discard()
    {
        if (PDWindow.Ask(Window.GetWindow(this), DraftText.DiscardTitle, draft.DiscardText, "Discard", danger: true))
            store.DiscardDraft(draft.RunID);
    }

    internal void HandleKey(KeyEventArgs e)
    {
        if (e.Handled || e.Key != Key.Enter) return;
        if (editor?.IsKeyboardFocusWithin == true)
        {
            if (Keyboard.Modifiers != ModifierKeys.Control) return;
        }
        else
        {
            if (Keyboard.Modifiers != ModifierKeys.None) return;
            if (!primary.IsKeyboardFocusWithin && Keyboard.FocusedElement is Button) return;
        }

        // ButtonBase can invoke a focused button on Enter even when IsDefault is false.
        e.Handled = true;
        if (e.IsRepeat) return;
        if (editor is null) Copy();
        else if (DraftText.EnterPosts(choice)) Post();
    }

    private async void Post()
    {
        if (posting || DraftText.Refusal(store, draft, body, choice) is not null) return;
        posting = true;
        primary.IsEnabled = false;
        Edited?.Invoke();
        try
        {
            var askedNow = !store.PostConfirmed(draft.Login);
            if (askedNow && !AskFirstPost()) return;
            error = null;
            Edited?.Invoke();
            error = await store.PostDraft(draft, body, choice, askedNow);
            if (error is null) Posted?.Invoke();
        }
        finally
        {
            posting = false;
            primary.IsEnabled = DraftText.Refusal(store, draft, body, choice) is null;
            Edited?.Invoke();
        }
    }

    private bool AskFirstPost()
    {
        PDWindow? dialog = null;
        var question = FirstPostQuestion(draft, DraftText.EnterPosts(choice),
            () => dialog!.DialogResult = true, () => dialog!.DialogResult = false);
        dialog = new PDWindow(PDLook.AppName, question, QuestionWidth)
        {
            Owner = Window.GetWindow(this),
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        return dialog.ShowDialog() == true;
    }

    internal static PDSetupSheet FirstPostQuestion(BackgroundDraft draft, bool enterPosts, Action post, Action cancel)
    {
        var no = new PDButton("Cancel", cancel, "Close and change nothing (Esc)") { IsDefault = !enterPosts, IsCancel = true };
        var yes = new PDButton("Post", post, draft.FirstPostText, PDButtonKind.Filled) { IsDefault = enterPosts };
        var question = new PDSetupSheet(draft.FirstPostTitle, draft.FirstPostText, null, [no, yes]);
        question.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && (e.IsRepeat || !enterPosts && yes.IsKeyboardFocusWithin)) e.Handled = true;
        };
        question.Loaded += (_, _) => { if (Window.GetWindow(question) is not null) (enterPosts ? yes : no).Focus(); };
        return question;
    }
}
