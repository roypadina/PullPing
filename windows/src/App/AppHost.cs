using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using Microsoft.Win32;
using PadinaDesign;
using WindowsKit;

namespace PullPing.App;

/// <summary>The running app: the store, the tray icon and one of each window. (Swift: `AppDelegate` and the `shared` windows.)</summary>
/// <param name="first">What this copy was started with, as <see cref="Receive"/> takes it.</param>
internal sealed class AppHost(Application app, string first) : IWindows
{
    internal static bool IsDemo => Environment.GetEnvironmentVariable("PULLPING_DEMO") == "1";
    /// <summary>The user's links and sign-in entry are for the user's own copy.</summary>
    private static bool IsOwnCopy => !IsDemo && !AppHome.IsTest;
    private static string Exe => Environment.ProcessPath!;

    private readonly List<string> early = [];
    private readonly Dictionary<string, DraftWindow> drafts = new(StringComparer.Ordinal);
    private readonly SignInStart signIn = new(Program.Name, Exe, Program.Background);
    private Notices? notices;
    private PowerAndNetwork? power;
    private Store? store;
    private StatusItem? panel;
    private (TrayPicture Picture, PDTray Tray)? tray;
    private bool trayWanted, testOpensAtLogin;
    private MainWindow? main;
    private SettingsWindow? settings;
    private WelcomeWindow? welcome;
    private AboutWindow? about;

    private static readonly Guid NotSaved = new("6b1f1c52-3a0e-4c55-9a39-2f3c6f0a7d10");

    internal void Start()
    {
        app.DispatcherUnhandledException += (_, e) =>
        {
            EventLog.Error("app", "unexpected", e.Exception);
            e.Handled = true;
            if (Live.IsFileTrouble(e.Exception))  // a click that could not be saved
                notices?.Note("Not saved", "Another program holds one of PullPing's files. Try again.", NotSaved, []);
        };
        TaskScheduler.UnobservedTaskException += (_, e) => EventLog.Error("app", "unexpected", e.Exception.GetBaseException());
        PDLook.Start(app, GitHubServer.IsOther ? "PullPing · Test server" : Program.Name, icon: AppIcon.Picture());

        notices = new Notices();
        try
        {
            store = Store.Launch(new StoreSeams
            {
                Notifications = notices, Windows = this, Launcher = new TerminalLauncher(new AutomationStore(AutomationStore.DefaultPath, repair: false).RunsDirectory!),
                Secrets = SecretFiles.Default, Http = WebHttp.Shared, Environment = Paths.Environment,
            });
        }
        catch (Exception e)
        {
            // Never go on with empty data: it would be written over the file that cannot be read.
            EventLog.Error("app", "could not start", e);
            MessageBox.Show($"PullPing could not read its data and did not change it.\n\n{e.Message}\n\nFolder: {AppHome.Folder}", Program.Name, MessageBoxButton.OK, MessageBoxImage.Error);
            app.Shutdown(1);
            return;
        }
        notices.Store = store;
        panel = new StatusItem(store);
        panel.PanelClosed += () => { if (tray is { } shown) shown.Tray.PanelClosed = DateTime.UtcNow; };
        store.Changed += DrawTray;
        ShowTrayIcon(trayWanted || IsDemo);

        power = new PowerAndNetwork();
        power.Sleep += () => store.SetPaused(true);
        power.Wake += () => store.SetPaused(false);
        power.NetworkBack += store.NetworkBack;
        power.NetworkLost += store.NetworkLost;
        power.SessionEnding += store.Stop;
        if (IsOwnCopy) Tried("the pullping:// links were not registered", () => LinkHandler.Register(Exe));

        var isNew = !IsDemo && store.Prefs?.Flag(DefaultsKey.DidShowWelcome) is not true;
        if (isNew)
        {
            store.Prefs?.Set(DefaultsKey.DidShowWelcome, true);
            ShowWelcome();
        }
        else Receive(first);
        foreach (var text in early) Receive(text);
        early.Clear();
    }

    /// <summary>
    /// What this copy or a later one was started with. Any program of this user can send a text, so it is read here again: a known word or a link, and
    /// everything else only shows the window.
    /// </summary>
    internal void Receive(string text)
    {
        if (store is null) { early.Add(text); return; }
        if (text == Program.Quit) { Quit(); return; }
        if (text == Program.Background) return;
        var link = Links.Parse(text);
        switch (link?.Kind)
        {
            case LinkKind.Refresh: store.Refresh(); break;
            case LinkKind.Settings: ShowSettings(); break;
            default: Main().ShowMain(link?.Pr); break;
        }
    }

    public void Quit()
    {
        power?.Dispose();
        store?.Stop();
        notices?.DismissAll();
        panel?.ClosePanel();
        main?.CloseForShutdown();
        ShowTrayIcon(false);
        app.Shutdown();
    }

    // MARK: Tray

    public void ShowTrayIcon(bool visible)
    {
        trayWanted = visible;
        if (store is null || panel is null) return;  // `Store.Start` asks before there is a store to draw
        if (!visible)
        {
            if (tray is not { } shown) return;
            tray = null;
            shown.Tray.Dispose();
            shown.Picture.Dispose();
        }
        else if (tray is null)
        {
            var picture = new TrayPicture(store.Tray.Look);
            PDTray icon = null!;
            icon = new PDTray(picture.Icon, () => panel.TrayClick(icon.OpenMenu), panel.MakeMenu) { Tip = store.Tray.Tip };
            picture.Changed += () => icon.Icon = picture.Icon;
            tray = (picture, icon);
        }
    }

    private void DrawTray()
    {
        if (tray is not { } shown || store is null) return;
        var (look, tip) = store.Tray;
        shown.Picture.Show(look);
        shown.Tray.Tip = tip;
    }

    // MARK: Windows

    private MainWindow Main()
    {
        panel?.ClosePanel();
        return main ??= new MainWindow(store!);
    }

    public void ShowMain() => Main().ShowMain();
    public void AskReminder(ValueSet<string> ids) => Main().AskReminder(ids);

    public void ShowSettings(string? page = null, string? group = null)
    {
        panel?.ClosePanel();
        if (settings is null)
        {
            settings = new SettingsWindow(store!);
            settings.Closed += (_, _) => settings = null;
        }
        settings.Show(page, group);
        settings.Bring();
    }

    public void ShowWelcome()
    {
        panel?.ClosePanel();
        if (welcome is null)
        {
            welcome = new WelcomeWindow(store!);
            welcome.AddAppKeys(store!);
            welcome.Closed += (_, _) => welcome = null;
        }
        welcome.Bring();
    }

    public void ShowAbout()
    {
        panel?.ClosePanel();
        if (about is null)
        {
            about = new AboutWindow();
            about.AddAppKeys(store!);
            about.Closed += (_, _) => about = null;
        }
        about.Bring();
    }

    public void ShowDraft(string runID)
    {
        panel?.ClosePanel();
        if (!drafts.TryGetValue(runID, out var window))
        {
            if (DraftWindow.Make(store!, runID) is not { } made) { Beep(); return; }
            drafts[runID] = window = made;
            made.AddAppKeys(store!);
            made.Closed += (_, _) => drafts.Remove(runID);
        }
        window.Bring();
    }

    public void CloseDraft(string runID) { if (drafts.TryGetValue(runID, out var window)) window.CloseForGood(); }

    private Window? Front => app.Windows.OfType<Window>().FirstOrDefault(x => x.IsActive && x is PDWindow);

    public Task<bool> Confirm(string title, string text, string button)
    {
        var owner = Front;
        panel?.ClosePanel();
        return Task.FromResult(PDWindow.Ask(owner, title, text, button));
    }

    public string? ChooseFolder()
    {
        var dialog = new OpenFolderDialog { Title = "Choose a folder" };
        return (Front is { } owner ? dialog.ShowDialog(owner) : dialog.ShowDialog()) == true ? dialog.FolderName : null;
    }

    // MARK: Windows itself

    public void Open(Url address)
    {
        if (!MainLook.IsWeb(address)) return;
        try { using var _ = Process.Start(new ProcessStartInfo(address.Text) { UseShellExecute = true }); }
        catch (Win32Exception e)
        {
            EventLog.Error("app", "the browser did not open", e);
            Beep();
        }
    }

    public void Copy(string text)
    {
        // Another program can hold the clipboard for a moment; WPF tries for a second by itself.
        try { Clipboard.SetDataObject(text, copy: true); }
        catch (ExternalException e)
        {
            EventLog.Error("app", "not copied", e);
            Beep();
        }
    }

    public void Beep() => System.Media.SystemSounds.Beep.Play();
    public void PlaySound() => Sound.Notification();

    public void Announce(string text)
    {
        if ((Front ?? main ?? app.Windows.OfType<Window>().FirstOrDefault(x => x.IsVisible)) is { } window)
            UIElementAutomationPeer.CreatePeerForElement(window)?.RaiseNotificationEvent(
                AutomationNotificationKind.ActionCompleted, AutomationNotificationProcessing.MostRecent, text, Program.Name);
    }

    public bool OpensAtLogin
    {
        get => IsOwnCopy ? signIn.State == SignInState.On : testOpensAtLogin;
        set
        {
            if (!IsOwnCopy) { testOpensAtLogin = value; return; }
            Tried("the start at sign-in was not changed", value ? signIn.TurnOn : signIn.TurnOff);
            if (value && signIn.State == SignInState.SwitchedOffInWindows && PDWindow.Ask(Front, "Windows keeps PullPing off",
                "You switched PullPing off in Windows' list of startup apps. Only you can switch it on again there.", "Open Windows Settings"))
                Tried("Windows Settings did not open", () => { using var _ = Process.Start(new ProcessStartInfo("ms-settings:startupapps") { UseShellExecute = true }); });
        }
    }

    private static void Tried(string what, Action action)
    {
        try { action(); }
        catch (Exception e) when (e is Win32Exception or UnauthorizedAccessException or System.Security.SecurityException or System.IO.IOException)
        {
            EventLog.Error("app", what, e);
        }
    }
}
