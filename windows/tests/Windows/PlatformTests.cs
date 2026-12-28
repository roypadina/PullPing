using System.Windows.Threading;
using Microsoft.Win32;
using PullPing.App;

namespace PullPing.Tests;

public sealed class PlatformTests
{
    [Fact]
    public void SleepAndWakeAreOneEventEach() => OnAppThread(run =>
    {
        using var power = new PowerAndNetwork(() => true);
        var log = Log(power);
        Elsewhere(() => power.Power(PowerAndNetwork.Resume));  // never slept, as far as we know
        Elsewhere(() => power.Power(PowerAndNetwork.Suspend));
        Elsewhere(() => power.Power(PowerAndNetwork.Suspend));
        Elsewhere(() => power.Power(PowerAndNetwork.Resume));
        Elsewhere(() => power.Power(PowerAndNetwork.ResumeByUser));
        Elsewhere(() => power.Power(10));  // the battery: not ours
        Elsewhere(() => power.Power(PowerAndNetwork.Suspend));
        Elsewhere(() => power.Power(PowerAndNetwork.ResumeByUser));
        run();
        Assert.Equal(["sleep", "wake", "sleep", "wake"], log);
    });

    [Fact]
    public void UnlockingAlsoWakes() => OnAppThread(run =>
    {
        using var power = new PowerAndNetwork(() => true);
        var log = Log(power);
        power.Session(SessionSwitchReason.SessionLock);
        power.Power(PowerAndNetwork.Suspend);
        power.Session(SessionSwitchReason.SessionUnlock);
        power.Power(PowerAndNetwork.Resume);
        power.Session(SessionSwitchReason.RemoteConnect);
        run();
        Assert.Equal(["locked", "sleep", "wake", "unlocked"], log);
    });

    [Fact]
    public void TheNetworkIsToldOnlyWhenItChanges() => OnAppThread(run =>
    {
        var online = true;
        using var power = new PowerAndNetwork(() => online);
        var log = Log(power);
        Assert.True(power.Online);
        power.LookAtNetwork();
        online = false;
        Elsewhere(power.LookAtNetwork);
        Elsewhere(power.LookAtNetwork);
        run();
        Assert.False(power.Online);
        online = true;
        Elsewhere(power.LookAtNetwork);
        Elsewhere(power.LookAtNetwork);
        run();
        Assert.True(power.Online);
        Assert.Equal(["lost", "back"], log);
    });

    /// <summary>With Windows' own answers: the calls fit their signatures, and the end lets go of everything.</summary>
    [Fact]
    public void ItStartsAndEnds() => OnAppThread(run =>
    {
        for (var i = 0; i < 3; i++)
        {
            var power = new PowerAndNetwork();
            Assert.True(power.Registered);
            power.Dispose();
        }
        run();
    });

    [Fact]
    public void TheScreens()
    {
        foreach (var screen in new[] { Screens.OfPointer(), Screens.OfTray() })
        {
            Assert.InRange(screen.Scale, 1, 5);
            Assert.True(screen.Work.Width > 300 && screen.Work.Height > 200, $"{screen}");
        }
        Assert.InRange(Screens.TrayIconSize(), 16, 80);
    }

    /// <summary>Not played here: a test makes no noise.</summary>
    [Fact]
    public void WindowsKnowsTheSound()
    {
        using var sound = Registry.CurrentUser.OpenSubKey($@"AppEvents\Schemes\Apps\.Default\{Sound.Name}\.Current");
        Assert.NotNull(sound);
    }

    private static List<string> Log(PowerAndNetwork power)
    {
        var thread = Environment.CurrentManagedThreadId;
        List<string> log = [];
        void Add(string what) { Assert.Equal(thread, Environment.CurrentManagedThreadId); log.Add(what); }
        power.Sleep += () => Add("sleep");
        power.Wake += () => Add("wake");
        power.NetworkBack += () => Add("back");
        power.NetworkLost += () => Add("lost");
        power.Locked += () => Add("locked");
        power.Unlocked += () => Add("unlocked");
        return log;
    }

    private static void Elsewhere(Action action) => Task.Run(action).GetAwaiter().GetResult();

    /// <summary>A thread with a dispatcher, like the app's. `run` works off what waits there.</summary>
    internal static void OnAppThread(Action<Action> test)
    {
        Exception? failed = null;
        var thread = new Thread(() =>
        {
            try { test(() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle)); }
            catch (Exception e) { failed = e; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failed is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failed);
    }
}
