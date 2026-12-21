// @purpose: Replaces a window's native title bar with its toolbar: WindowChrome setup, maximized inset, native caption drag, and maximize/restore.
// @depends: System.Windows.Shell, user32.dll
// @exports: CustomTitleBar

using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;

namespace OpenRadViewer.Views;

public static class CustomTitleBar
{
    private const int SM_CXFRAME = 32;
    private const int SM_CYFRAME = 33;
    private const int SM_CXPADDEDBORDER = 92;
    private const int WM_NCLBUTTONDOWN = 0x00A1;
    private const int HTCAPTION = 2;

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    private const uint RDW_INVALIDATE = 0x0001;
    private const uint RDW_ALLCHILDREN = 0x0080;
    private const uint RDW_FRAME = 0x0400;

    [DllImport("user32.dll")]
    private static extern bool RedrawWindow(IntPtr hwnd, IntPtr rectUpdate, IntPtr regionUpdate, uint flags);

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);

    /// <summary>
    /// Makes dragArea act as the title bar of window. Call after InitializeComponent.
    /// </summary>
    public static void Attach(Window window, FrameworkElement root, UIElement dragArea)
    {
        WindowChrome.SetWindowChrome(window, new WindowChrome
        {
            CaptionHeight = 0,
            ResizeBorderThickness = new Thickness(5),
            CornerRadius = new CornerRadius(0),
            GlassFrameThickness = new Thickness(0),
            UseAeroCaptionButtons = false
        });

        window.SourceInitialized += (_, _) => UpdateMaximizedInset(window, root);
        window.ContentRendered += (_, _) => RedrawAll(window);
        window.StateChanged += (_, _) => UpdateMaximizedInset(window, root);
        dragArea.MouseLeftButtonDown += (_, e) => OnDragAreaMouseDown(window, e);
    }

    public static void ToggleMaximize(Window window)
    {
        if (window is MainWindow main && main.ViewModel.IsFullScreen)
        {
            main.ToggleFullScreen();
        }
        else if (window.WindowState == WindowState.Maximized)
        {
            SystemCommands.RestoreWindow(window);
        }
        else
        {
            SystemCommands.MaximizeWindow(window);
        }
    }

    // AI-NOTE: The first frame of a WindowChrome window can be lost on show. WPF then repaints only the
    // regions that change, so static content stays blank until a resize. A full invalidate repaints it all.
    private static void RedrawAll(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd != IntPtr.Zero)
        {
            RedrawWindow(hwnd, IntPtr.Zero, IntPtr.Zero, RDW_INVALIDATE | RDW_ALLCHILDREN | RDW_FRAME);
        }
    }

    // AI-NOTE: A maximized WindowChrome window extends past the screen by the resize frame, so the content is inset by the same amount.
    private static void UpdateMaximizedInset(Window window, FrameworkElement root)
    {
        if (window.WindowState != WindowState.Maximized)
        {
            root.Margin = new Thickness(0);
            return;
        }

        var dpi = VisualTreeHelper.GetDpi(window);
        int padded = GetSystemMetrics(SM_CXPADDEDBORDER);
        double insetX = (GetSystemMetrics(SM_CXFRAME) + padded) / dpi.DpiScaleX;
        double insetY = (GetSystemMetrics(SM_CYFRAME) + padded) / dpi.DpiScaleY;
        root.Margin = new Thickness(insetX, insetY, insetX, insetY);
    }

    private static void OnDragAreaMouseDown(Window window, MouseButtonEventArgs e)
    {
        // Popups route mouse events through the toolbar, but they are not part of the title bar
        if (e.OriginalSource is Visual visual && PresentationSource.FromVisual(visual)?.RootVisual != window) return;
        if (window.WindowStyle == WindowStyle.None) return;

        if (e.ClickCount == 2)
        {
            ToggleMaximize(window);
            return;
        }

        // Native caption drag, so Aero Snap and drag-to-restore keep working
        var hwnd = new WindowInteropHelper(window).Handle;
        ReleaseCapture();
        SendMessage(hwnd, WM_NCLBUTTONDOWN, new IntPtr(HTCAPTION), IntPtr.Zero);
    }
}
