// @purpose: Shows a long task's progress on Parsec's taskbar buttons, so it stays visible while the windows are minimized.
// @depends: System.Windows.Shell.TaskbarItemInfo
// @exports: TaskbarProgress

using System.Windows;
using System.Windows.Shell;

namespace OpenRadViewer.Views;

/// <summary>
/// Puts the same progress on the taskbar button of every open Parsec window (main window, Database, Lung Nodules queue),
/// because the user may minimize any of them. Call on the UI thread.
/// </summary>
public static class TaskbarProgress
{
    /// <summary>fraction 0..1; null clears the bar.</summary>
    public static void Set(double? fraction)
    {
        if (Application.Current == null) return;
        foreach (Window w in Application.Current.Windows)
        {
            if (!w.IsLoaded) continue;
            w.TaskbarItemInfo ??= new TaskbarItemInfo();
            if (fraction == null)
            {
                w.TaskbarItemInfo.ProgressState = TaskbarItemProgressState.None;
            }
            else
            {
                w.TaskbarItemInfo.ProgressState = TaskbarItemProgressState.Normal;
                w.TaskbarItemInfo.ProgressValue = Math.Clamp(fraction.Value, 0, 1);
            }
        }
    }
}
