// @purpose: Opens Database and PACS next to the main window without blocking it: one instance each, closed by a click outside, kept while busy.
// @depends: System.Windows, user32.dll
// @exports: ICompanionWindow, CompanionWindow

using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace OpenRadViewer.Views;

/// <summary>A window that stays open beside the main window and closes on a click outside it.</summary>
public interface ICompanionWindow
{
    /// <summary>True while an import, transfer or deletion runs. A click outside then leaves the window open.</summary>
    bool IsBusy { get; }
}

public static class CompanionWindow
{
    [DllImport("user32.dll")]
    private static extern bool IsWindowEnabled(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetLastActivePopup(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    /// <summary>Shows the window of type T, or brings back the one already open (also when minimized).</summary>
    public static void Open<T>(Window owner, Func<T> create) where T : Window, ICompanionWindow
    {
        var existing = owner.OwnedWindows.OfType<T>().FirstOrDefault();
        if (existing != null)
        {
            if (existing.WindowState == WindowState.Minimized) SystemCommands.RestoreWindow(existing);
            existing.Activate();
            return;
        }

        var window = create();
        window.Owner = owner;

        // Unlike ShowDialog, Show does not give the focus back to the owner on close
        bool wasActive = false;
        window.Closing += (_, _) => wasActive = window.IsActive;
        window.Closed += (_, _) =>
        {
            if (!wasActive) return;
            owner.Dispatcher.BeginInvoke(() =>
            {
                if (owner.IsLoaded && owner.IsVisible && owner.WindowState != WindowState.Minimized) owner.Activate();
            });
        };
        window.Show();
    }

    /// <summary>
    /// Handles a click on the owner: closes the companion windows on screen. Minimized and busy ones stay.
    /// Returns true when the click was used up and must not reach the control under it.
    /// </summary>
    public static bool HandleOutsideClick(Window owner)
    {
        bool handled = false;
        foreach (var window in owner.OwnedWindows.OfType<Window>().ToList())
        {
            if (window is not ICompanionWindow companion || !window.IsVisible || window.WindowState == WindowState.Minimized) continue;
            if (companion.IsBusy) continue;

            // A disabled window is waiting for the answer to its own message box, so that box comes forward instead
            var hwnd = new WindowInteropHelper(window).Handle;
            if (!IsWindowEnabled(hwnd))
            {
                SetForegroundWindow(GetLastActivePopup(hwnd));
            }
            else
            {
                window.Close();
            }
            handled = true;
        }
        return handled;
    }

    private static int _runningWork;

    /// <summary>True while an import, transfer or deletion runs, also when the window that started it was closed meanwhile.</summary>
    public static bool AnyBusy => Volatile.Read(ref _runningWork) > 0;

    public static void WorkStarted() => Interlocked.Increment(ref _runningWork);
    public static void WorkEnded() => Interlocked.Decrement(ref _runningWork);
}
