using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PadinaDesign;
using PullPing.App.Parts;
using static PullPing.App.SettingViews;

namespace PullPing.App;

internal sealed class AddAccountSheet
{
    internal sealed record Example(AuthKind Method = AuthKind.Pat, bool ReadOnly = false, string? Code = null,
        string? Error = null, Viewer? Viewer = null, bool Verifying = false, ValueList<GitHubClient.Installation>? Installations = null);

    private enum Step { Idle, Starting, Verifying }

    private readonly Store store;
    private readonly Action close;
    private readonly PDSecret password;
    private readonly PDButton verify;
    private readonly PDButton add;
    private readonly FrameworkElement tokenForm;
    private readonly PDGroup deviceForm;
    private readonly RadioGroup<bool> access;
    private readonly TextBlock accessHelp;
    private readonly FrameworkElement deviceStep;
    private readonly PDButton deviceButton;
    private readonly ContentControl displayedCode = ResultSlot();
    private readonly ContentControl deviceProgress = ResultSlot();
    private readonly ContentControl result = ResultSlot();
    private readonly Example? example;
    private CancellationTokenSource? active;
    private AuthKind method;
    private bool readOnly;
    private bool clearing;
    private Step step;
    private string? userCode;
    private Url? approvalPage;
    private Viewer? viewer;
    private string? error;
    private OAuthTokens? credentials;
    private string? clientID;

    private AddAccountSheet(Store store, Action close, Example? example = null)
    {
        this.store = store;
        this.close = close;
        this.example = example;
        method = example?.Method ?? AuthKind.Pat;
        readOnly = example?.ReadOnly ?? false;
        userCode = example?.Code;
        error = example?.Error;
        viewer = example?.Viewer;
        step = example?.Verifying == true ? Step.Verifying : Step.Idle;

        verify = Button("Verify", Verify, AccountText.VerifyTip);
        password = new PDSecret("Token", PasswordChanged, AccountText.TokenHint, width: 270, button: verify);
        password.Box.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None || !verify.IsEnabled) return;
            e.Handled = true;
            Verify();
        };
        tokenForm = new PDGroup("", password, new PDBlock(PD.V(6,
            Help($"{AccountText.ClassicTitle} {AccountText.ClassicHelp}"),
            Help($"{AccountText.FineTitle} {AccountText.FineHelp}"))));

        access = Radios("Access", AccountText.Access, readOnly, value =>
        {
            readOnly = value;
            Reset();
            Paint();
        });
        accessHelp = Help("");
        deviceButton = new PDButton("Sign in with GitHub", DeviceAction, AccountText.SignInTip, PDButtonKind.Tinted)
        {
            HorizontalAlignment = HorizontalAlignment.Left
        };
        deviceStep = new PDBlock(PD.V(8, displayedCode, deviceButton, deviceProgress));
        deviceForm = new PDGroup("", new PDLine("Access", control: access), deviceStep, new PDBlock(accessHelp));
        add = new PDButton("Add", Add, AccountText.AddButtonTip, PDButtonKind.Filled).Default();
        Paint();
    }

    internal static void Open(Store store, Window? owner)
    {
        PDWindow? window = null;
        var sheet = new AddAccountSheet(store, () => window!.Close());
        window = new PDWindow("Add Account", sheet.Make(), 520, 675, resizes: false)
        {
            Owner = owner, ShowInTaskbar = owner is null,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner
        };
        window.Closed += (_, _) => sheet.Reset();
        window.Loaded += (_, _) => sheet.password.Box.Focus();
        window.ShowDialog();
    }

    internal static FrameworkElement Picture(Store store, Example example) =>
        new AddAccountSheet(store, () => { }, example).Make();

    private FrameworkElement Make()
    {
        var methodChoice = GitHubOAuth.IsAvailable
            ? new PDGroup("Sign-in method", new PDBlock(Radios("Sign-in method", AccountText.Methods, method, choice =>
            {
                method = choice;
                Reset();
                Paint();
            })))
            : null;
        var body = PD.V(16, methodChoice, tokenForm, deviceForm, result);
        var cancel = new PDButton("Cancel", close, AccountText.CancelTip).Cancel();
        return FormFirst(new PDSetupSheet("Add Account", "", body, [cancel, add], scrolls: true));
    }

    private void PasswordChanged(string value)
    {
        if (clearing) return;
        var repaint = active is not null || viewer is not null || error is not null;
        if (repaint)
        {
            CancelAttempt();
            credentials = null;
            viewer = null;
            error = null;
            Paint();
        }
        verify.IsEnabled = !Text.IsBlank(value) && step == Step.Idle;
    }

    private void ClearPassword()
    {
        clearing = true;
        password.Box.Clear();
        clearing = false;
    }

    private void CancelAttempt()
    {
        var attempt = active;
        active = null;
        attempt?.Cancel();
        step = Step.Idle;
    }

    private void Reset()
    {
        CancelAttempt();
        ClearPassword();
        credentials = null;
        clientID = null;
        viewer = null;
        error = null;
        userCode = null;
        approvalPage = null;
    }

    private CancellationTokenSource Begin(Step next)
    {
        CancelAttempt();
        error = null;
        viewer = null;
        credentials = null;
        clientID = null;
        var attempt = new CancellationTokenSource();
        active = attempt;
        step = next;
        Paint();
        return attempt;
    }

    private void Finish(CancellationTokenSource attempt)
    {
        if (!ReferenceEquals(active, attempt)) return;
        active = null;
        step = Step.Idle;
        userCode = null;
        approvalPage = null;
        Paint();
    }

    private async void Verify()
    {
        var token = Text.Trim(password.Box.Password);
        if (token.Length == 0) return;
        ClearPassword();
        using var attempt = Begin(Step.Verifying);
        try { await VerifyToken(new(token, ""), null, attempt.Token); }
        catch (OperationCanceledException) when (attempt.IsCancellationRequested) { }
        finally { Finish(attempt); }
    }

    private async void Start()
    {
        var client = readOnly ? GitHubOAuth.ReadOnlyClientID : GitHubOAuth.ClientID;
        using var attempt = Begin(Step.Starting);
        var stop = attempt.Token;
        var http = new SheetHttp(store.Http, stop);
        try
        {
            var code = await DeviceFlow.Start(http, client);
            stop.ThrowIfCancellationRequested();
            userCode = code.UserCode;
            approvalPage = code.VerificationURI;
            Paint();

            OAuthTokens tokens;
            using (var expiry = CancellationTokenSource.CreateLinkedTokenSource(stop))
            {
                expiry.CancelAfter(TimeSpan.FromMilliseconds(Math.Clamp(code.ExpiresIn * 1_000L, 0, uint.MaxValue - 1L)));
                try
                {
                    tokens = await DeviceFlow.Poll(code, new SheetHttp(store.Http, expiry.Token), client,
                        seconds => Task.Delay(TimeSpan.FromSeconds(seconds), expiry.Token));
                }
                catch (OperationCanceledException) when (!stop.IsCancellationRequested && expiry.IsCancellationRequested)
                {
                    throw new DeviceFlowError(DeviceFlowError.Kinds.Expired);
                }
            }
            stop.ThrowIfCancellationRequested();
            userCode = null;
            approvalPage = null;
            step = Step.Verifying;
            Paint();
            await VerifyToken(tokens, client, stop);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (DeviceFlowError failure)
        {
            if (!stop.IsCancellationRequested)
                error = failure.Message;
        }
        catch (Exception failure)
        {
            if (!stop.IsCancellationRequested) error = FailureWord(failure);
        }
        finally { Finish(attempt); }
    }

    private async Task VerifyToken(OAuthTokens tokens, string? client, CancellationToken stop)
    {
        try
        {
            var found = await new GitHubClient(new SheetHttp(store.Http, stop), tokens.Access).Me();
            stop.ThrowIfCancellationRequested();
            viewer = found;
            credentials = tokens;
            clientID = client;
        }
        catch (Exception failure)
        {
            if (!stop.IsCancellationRequested) error = FailureWord(failure, tokens.Access, tokens.Refresh);
        }
    }

    private void DeviceAction()
    {
        if (userCode is { } code && approvalPage is { } page)
        {
            store.Windows.Copy(code);
            store.Windows.Open(page);
        }
        else if (step != Step.Verifying) Start();
    }

    private void Add()
    {
        if (viewer is null || credentials is null) return;
        error = store.AddAccount(viewer, credentials.Access, credentials.Refresh,
            clientID is null ? AuthKind.Pat : AuthKind.Oauth, clientID);
        if (error is null)
        {
            Reset();
            close();
        }
        else Paint();
    }

    private void Paint()
    {
        tokenForm.Visibility = method == AuthKind.Pat ? Visibility.Visible : Visibility.Collapsed;
        deviceForm.Visibility = method == AuthKind.Oauth ? Visibility.Visible : Visibility.Collapsed;
        using var secret = password.Box.SecurePassword;
        verify.IsEnabled = secret.Length > 0 && step == Step.Idle;
        access.IsEnabled = step != Step.Verifying;
        accessHelp.Text = AccountText.AccessHelp(readOnly);
        add.IsEnabled = viewer is not null;
        deviceStep.Visibility = method == AuthKind.Oauth && viewer is null && step != Step.Verifying
            ? Visibility.Visible : Visibility.Collapsed;
        displayedCode.Content = userCode is { } code ? new PDCode(code) : null;
        displayedCode.Visibility = userCode is null ? Visibility.Collapsed : Visibility.Visible;
        var signIn = userCode is null;
        var tip = signIn ? AccountText.SignInTip : AccountText.CopyCodeTip;
        deviceButton.Label(signIn ? "Sign in with GitHub" : AccountText.CopyCode);
        deviceButton.Tip(tip).Named(signIn ? "Sign in with GitHub" : AccountText.CopyCode, tip);
        deviceProgress.Content = signIn
            ? step == Step.Starting ? Working("Getting a code…") : null
            : Working(AccountText.Waiting);
        deviceProgress.Visibility = deviceProgress.Content is null ? Visibility.Collapsed : Visibility.Visible;
        result.Content = step == Step.Verifying ? Working(AccountText.Verifying)
            : error is { } reason ? Problem(reason)
            : viewer is { } found ? Verified(found)
            : null;
        result.Visibility = result.Content is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private FrameworkElement Verified(Viewer found)
    {
        var signed = Said(AccountText.SignedIn(found), PDFont.BodyStrong);
        var readOnlySignIn = clientID == GitHubOAuth.ReadOnlyClientID || example is { Method: AuthKind.Oauth, ReadOnly: true };
        return new PDGroup("", new PDBlock(PD.V(6,
            PD.Fill(signed, left: AccountsPage.Avatar().Margin(0, 0, 8)),
            readOnlySignIn
                ? AccountsPage.InstallationNote(store, null, found.Login, async () =>
                {
                    var available = credentials;
                    return available is null ? null : await new GitHubClient(store.Http, available.Access).Installations();
                }, example?.Installations)
                : Said(AccountText.Scopes(found), PDFont.Caption, PDColor.SecondaryInk, lines: 2),
            found.Status.Case == StatusCase.Ok ? null : Problem(StatusWord(found.Status, credentials?.Access, credentials?.Refresh)),
            AccountText.Existing(found, store.Accounts) is { } existing ? Said(existing, PDFont.Caption, PDColor.SecondaryInk, lines: 2) : null)));
    }

    private static string FailureWord(Exception failure, string? access = null, string? refresh = null) =>
        failure is HttpRequestException ? "Couldn't reach GitHub." : StatusWord(GitHubClient.StatusOf(failure), access, refresh);

    private static string StatusWord(AccountStatus status, params string?[] secrets)
    {
        var words = status.Word;
        foreach (var secret in secrets)
            if (secret is { Length: > 0 }) words = words.Replace(secret, "…", StringComparison.Ordinal);
        return words;
    }

    private static TextBlock Help(string text) => PD.Text(text, PDFont.Caption, PDColor.SecondaryInk, wrap: true);
    private static ContentControl ResultSlot() => new() { Focusable = false, HorizontalContentAlignment = HorizontalAlignment.Stretch };

    // Closing or changing method also stops retries. IHttp bounds the one request it may already be sending.
    private sealed class SheetHttp(IHttp http, CancellationToken stop) : IHttp
    {
        public async Task<HttpReply> Send(HttpCall call)
        {
            stop.ThrowIfCancellationRequested();
            return await http.Send(call).WaitAsync(stop);
        }
    }
}
