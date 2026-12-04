using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Pulsar.Agent.Windows;

/// <summary>What the service control manager asks of the agent's service (<see cref="ServiceDispatcher"/>).</summary>
public interface IServiceControls
{
    /// <summary>The service is to stop (services.msc, an update). Returns at once; the stop is reported when done.</summary>
    void StopRequested();

    /// <summary>
    /// Windows shuts down or restarts for real: the preshutdown notification, before Windows ends the machine's processes,
    /// which waits for the service to stop (up to its preshutdown timeout). Returns at once; the stop is reported when done.
    /// </summary>
    void Shutdown();

    /// <summary>
    /// The machine is about to sleep or hibernate, which is also what Windows' fast startup does on "Shut down": the
    /// service is not stopped then, its processes are frozen with the machine. Windows waits for this to return (checked:
    /// 20 s on Windows 11 with fast startup), so the agent stops its games here.
    /// </summary>
    void Suspending();

    /// <summary>The machine woke up (from sleep, hibernation or a fast startup "shut down"). Returns at once.</summary>
    void Resumed();
}

/// <summary>
/// The agent's Windows service, run with the service control manager's own API rather than .NET's ServiceBase: ServiceBase
/// answers power events at once and handles them later, so Windows would hibernate before the games stopped. Here the
/// suspend event is answered only once <see cref="IServiceControls.Suspending"/> returns. One service per process.
/// </summary>
public static unsafe partial class ServiceDispatcher
{
    public const int Stopped = 1;
    public const int StartPending = 2;
    public const int StopPending = 3;
    public const int Running = 4;

    private const int OwnProcess = 0x10;
    private const int AcceptStop = 0x1;
    private const int AcceptShutdown = 0x4;
    private const int AcceptPowerEvent = 0x40;
    private const int AcceptPreshutdown = 0x100;
    private const int ControlStop = 1;
    private const int ControlInterrogate = 4;
    private const int ControlShutdown = 5;
    private const int ControlPowerEvent = 13;
    private const int ControlPreshutdown = 15;
    private const int PowerSuspend = 4; // PBT_APMSUSPEND
    private const int PowerResumeAutomatic = 18; // PBT_APMRESUMEAUTOMATIC, sent on every wake-up
    private const int NoError = 0;
    private const int CallNotImplemented = 120;
    private const int ServiceSpecificError = 1066; // ERROR_SERVICE_SPECIFIC_ERROR

    private static IServiceControls? s_controls;
    private static string s_name = "";
    private static IntPtr s_status;
    private static readonly ManualResetEventSlim s_registered = new();
    private static int s_state;
    private static int s_checkPoint;

    /// <summary>
    /// Connects this process to the service control manager as service <paramref name="name"/> and blocks until the
    /// service reports <see cref="Stopped"/>. <paramref name="started"/> runs once the service is registered.
    /// </summary>
    /// <exception cref="Win32Exception">The process was not started by the service control manager.</exception>
    public static void Run(string name, IServiceControls controls, Action started)
    {
        ArgumentNullException.ThrowIfNull(controls);
        ArgumentNullException.ThrowIfNull(started);
        s_controls = controls;
        s_name = name;
        var serviceName = Marshal.StringToHGlobalUni(name);
        try
        {
            var table = stackalloc ServiceTableEntry[2];
            table[0] = new ServiceTableEntry { Name = serviceName, Main = &ServiceMain };
            table[1] = default;
            // Once the service is registered (in its ServiceMain, on the dispatcher's thread), the host may start.
            _ = Task.Run(() =>
            {
                s_registered.Wait();
                if (s_status != IntPtr.Zero)
                {
                    started(); // otherwise the dispatcher returns: the service did not start
                }
            });
            if (StartServiceCtrlDispatcherW(table) == 0)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
        }
        finally
        {
            Marshal.FreeHGlobal(serviceName);
        }
    }

    /// <summary>
    /// Tells the service control manager the service's state; a pending state with how long the next step may take.
    /// </summary>
    /// <param name="state">One of the states above.</param>
    /// <param name="waitHint">How long a pending state's next step may take.</param>
    /// <param name="exitCode">
    /// With <see cref="Stopped"/>: not 0 when the service stopped itself over an error. Windows runs the service's
    /// recovery actions (restart it) for a stop reported with an error, and takes one reported without as wanted.
    /// </param>
    public static void Report(int state, TimeSpan waitHint = default, int exitCode = 0)
    {
        if (s_status == IntPtr.Zero)
        {
            return;
        }

        var status = new ServiceStatus
        {
            ServiceType = OwnProcess,
            CurrentState = state,
            // Only a running service takes controls: one starting or stopping is left alone.
            // Preshutdown rather than shutdown alone: it comes while the games still run (a service that takes it is not sent
            // the shutdown one).
            ControlsAccepted = state == Running ? AcceptStop | AcceptShutdown | AcceptPreshutdown | AcceptPowerEvent : 0,
            CheckPoint = state is StartPending or StopPending ? Interlocked.Increment(ref s_checkPoint) : 0,
            WaitHint = (int)Math.Min(waitHint.TotalMilliseconds, int.MaxValue),
        };
        (status.Win32ExitCode, status.ServiceSpecificExitCode) = ExitCodes(state, exitCode);
        Volatile.Write(ref s_state, state);
        _ = SetServiceStatus(s_status, &status);
    }

    /// <summary>What a state reports as its Win32 exit code and its service-specific one: an error only for a stop that has one.</summary>
    internal static (int Win32, int ServiceSpecific) ExitCodes(int state, int exitCode) =>
        state == Stopped && exitCode != 0 ? (ServiceSpecificError, exitCode) : (NoError, 0);

    [UnmanagedCallersOnly]
    private static void ServiceMain(int argc, IntPtr* argv)
    {
        var name = Marshal.StringToHGlobalUni(s_name);
        try
        {
            s_status = RegisterServiceCtrlHandlerExW(name, &Handler, IntPtr.Zero);
        }
        finally
        {
            Marshal.FreeHGlobal(name);
        }

        if (s_status != IntPtr.Zero)
        {
            Report(StartPending, TimeSpan.FromSeconds(30));
        }

        s_registered.Set();
    }

    [UnmanagedCallersOnly]
    private static int Handler(int control, int eventType, IntPtr eventData, IntPtr context)
    {
        var controls = s_controls!;
        try
        {
            switch (control)
            {
                case ControlStop:
                    controls.StopRequested();
                    return NoError;
                case ControlShutdown or ControlPreshutdown:
                    controls.Shutdown();
                    return NoError;
                case ControlPowerEvent when eventType == PowerSuspend:
                    controls.Suspending(); // Windows waits for this answer before the machine sleeps
                    return NoError;
                case ControlPowerEvent when eventType == PowerResumeAutomatic:
                    controls.Resumed();
                    return NoError;
                case ControlPowerEvent:
                    return NoError;
                case ControlInterrogate:
                    Report(Volatile.Read(ref s_state));
                    return NoError;
                default:
                    return CallNotImplemented;
            }
        }
        catch (Exception)
        {
            // Nothing may escape into the service control manager's thread.
            return NoError;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceTableEntry
    {
        public IntPtr Name;
        public delegate* unmanaged<int, IntPtr*, void> Main;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public int ServiceType;
        public int CurrentState;
        public int ControlsAccepted;
        public int Win32ExitCode;
        public int ServiceSpecificExitCode;
        public int CheckPoint;
        public int WaitHint;
    }

    [LibraryImport("advapi32.dll", SetLastError = true)]
    private static partial int StartServiceCtrlDispatcherW(ServiceTableEntry* table);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    private static partial IntPtr RegisterServiceCtrlHandlerExW(IntPtr name, delegate* unmanaged<int, int, IntPtr, IntPtr, int> handler, IntPtr context);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    private static partial int SetServiceStatus(IntPtr handle, ServiceStatus* status);
}
