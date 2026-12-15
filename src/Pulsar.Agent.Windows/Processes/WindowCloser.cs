using Windows.Win32;
using Windows.Win32.Foundation;

namespace Pulsar.Agent.Windows.Processes;

/// <summary>
/// The <c>closeWindow</c> stop (Pulsar 1.2.0): <c>WM_CLOSE</c> posted to every top-level window of the game's processes on
/// the calling thread's desktop (hidden ones too: a Unity server's window is), as closing them by hand or <c>taskkill</c>
/// without <c>/F</c> does. Posted, never sent: a game that does not answer never holds the agent.
/// </summary>
internal static class WindowCloser
{
    /// <summary>Posts <c>WM_CLOSE</c> to the windows of <paramref name="processIds"/>; returns how many got it.</summary>
    public static int Close(IReadOnlySet<uint> processIds)
    {
        ArgumentNullException.ThrowIfNull(processIds);
        var windows = new List<HWND>();
        unsafe
        {
            PInvoke.EnumWindows((window, parameter) =>
            {
                uint owner = 0;
                _ = PInvoke.GetWindowThreadProcessId(window, &owner);
                if (owner != 0 && processIds.Contains(owner))
                {
                    windows.Add(window);
                }

                return true;
            }, default);
        }

        var posted = 0;
        foreach (var window in windows)
        {
            if (PInvoke.PostMessage(window, PInvoke.WM_CLOSE, default, default))
            {
                posted++;
            }
        }

        return posted;
    }
}
