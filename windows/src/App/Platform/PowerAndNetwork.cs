using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;

namespace PullPing.App;

/// <summary>
/// What happens to the computer, each as one event on the thread this is made on, the app's (Swift: `NSWorkspace` sleep and
/// wake, `NWPathMonitor`, `screenIsLocked`, `applicationWillTerminate`).
/// </summary>
internal sealed class PowerAndNetwork : IDisposable
{
    internal const uint Suspend = 4, ResumeByUser = 7, Resume = 0x12;  // PBT_APMSUSPEND, PBT_APMRESUMESUSPEND, PBT_APMRESUMEAUTOMATIC
    /// <summary>Wi-Fi, cable and VPN changes come in bursts.</summary>
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(1);

    private readonly Dispatcher app = Dispatcher.CurrentDispatcher;
    private readonly Func<bool> isOnline;
    private readonly Lock looking = new();
    private readonly Timer settled;
    private readonly PowerCallback callback;  // Windows holds only its address
    private readonly nint registration;
    private bool asleep;

    /// <summary>Windows does not wait for it: when time is short it runs right after waking, still before <see cref="Wake"/>.</summary>
    internal event Action? Sleep;
    internal event Action? Wake;
    internal event Action? NetworkBack;
    internal event Action? NetworkLost;
    internal event Action? Locked;
    internal event Action? Unlocked;
    /// <summary>Signing out, shutting down, or an installer closes the app. What must be saved is saved when this returns: Windows may end the app right after.</summary>
    internal event Action? SessionEnding;

    /// <summary>Some network leads out of this computer. Not a promise that GitHub answers.</summary>
    internal bool Online { get; private set; }

    /// <summary>Windows tells this program of sleep and wake.</summary>
    internal bool Registered => registration != 0;

    /// <param name="isOnline">Another answer than Windows' in tests.</param>
    internal PowerAndNetwork(Func<bool>? isOnline = null)
    {
        this.isOnline = isOnline ?? HasWayOut;
        Online = this.isOnline();
        settled = new Timer(_ => LookAtNetwork());
        NetworkChange.NetworkAddressChanged += AddressChanged;
        SystemEvents.SessionSwitch += SessionSwitch;
        if (Application.Current is { } current && current.Dispatcher == app) current.SessionEnding += Ending;
        // Not SystemEvents.PowerModeChanged: a PC with Modern Standby tells only programs that asked with this call.
        callback = (_, type, _) => { Power(type); return 0; };
        var ask = new Subscription { Callback = Marshal.GetFunctionPointerForDelegate(callback) };
        const uint byCallback = 2;
        // Refused: no Sleep and no Wake. The clock and the network events still bring the app back.
        if (PowerRegisterSuspendResumeNotification(byCallback, in ask, out registration) != 0) registration = 0;
    }

    public void Dispose()
    {
        if (Registered) _ = PowerUnregisterSuspendResumeNotification(registration);
        NetworkChange.NetworkAddressChanged -= AddressChanged;
        SystemEvents.SessionSwitch -= SessionSwitch;
        if (Application.Current is { } current && current.Dispatcher == app) current.SessionEnding -= Ending;
        settled.Dispose();
    }

    /// <summary>What Windows says, on any thread. It says "awake" once by itself and once more when the user is there.</summary>
    internal void Power(uint type) => app.BeginInvoke(() =>
    {
        if (type == Suspend && !asleep)
        {
            asleep = true;
            Sleep?.Invoke();
        }
        else if (type is Resume or ResumeByUser) Awake();
    });

    private void Awake()
    {
        if (!asleep) return;
        asleep = false;
        Wake?.Invoke();
    }

    internal void Session(SessionSwitchReason reason) => app.BeginInvoke(() =>
    {
        if (reason == SessionSwitchReason.SessionLock) Locked?.Invoke();
        if (reason != SessionSwitchReason.SessionUnlock) return;
        Awake();  // somebody is here: were a message lost, the app would stay paused for good
        Unlocked?.Invoke();
    });

    internal void LookAtNetwork()
    {
        lock (looking)  // two looks tell the app in the order they were taken
        {
            var now = isOnline();
            app.BeginInvoke(() =>
            {
                if (now == Online) return;
                Online = now;
                (now ? NetworkBack : NetworkLost)?.Invoke();
            });
        }
    }

    private void AddressChanged(object? sender, EventArgs e)
    {
        try { settled.Change(Settle, Timeout.InfiniteTimeSpan); }
        catch (ObjectDisposedException) { }  // one that was on its way while the app ends
    }

    private void SessionSwitch(object sender, SessionSwitchEventArgs e) => Session(e.Reason);
    private void Ending(object sender, SessionEndingCancelEventArgs e) => SessionEnding?.Invoke();

    /// <summary>
    /// A network with a gateway. `GetIsNetworkAvailable` also counts the ones that virtual machines and WSL make inside the PC,
    /// and Windows' "Internet access" is wrong behind some company proxies: then the app would never ask GitHub.
    /// </summary>
    private static bool HasWayOut()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces().Any(n =>
                n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                n.GetIPProperties().GatewayAddresses.Count > 0);
        }
        catch (NetworkInformationException) { return true; }  // unknown: let the request itself find out
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint PowerCallback(nint context, uint type, nint setting);

    [StructLayout(LayoutKind.Sequential)]
    private struct Subscription { public nint Callback, Context; }

    [DllImport("powrprof.dll")]
    private static extern uint PowerRegisterSuspendResumeNotification(uint flags, in Subscription recipient, out nint registration);

    [DllImport("powrprof.dll")]
    private static extern uint PowerUnregisterSuspendResumeNotification(nint registration);
}
