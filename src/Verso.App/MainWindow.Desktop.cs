using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace Verso.App;

public partial class MainWindow
{
    private TrayIcon? tray;
    private DispatcherTimer? sizeSave;
    private WindowState visibleState;
    private Size normalSize;
    private bool exitRequested;

    internal void EnableTray()
    {
        tray = new TrayIcon(
            () => RestoreFromTray(),
            () => RestoreFromTray(LibraryTab),
            () => RestoreFromTray(TasksTab),
            () => RestoreFromTray(SettingsTab),
            RequestExit);
        tray.Show();
    }

    internal void RestoreFromTray() => RestoreFromTray(null);

    private void RequestExit()
    {
        RestoreFromTray();
        exitRequested = true;
        try { Close(); }
        finally { exitRequested = false; }
    }

    private void HideToTray()
    {
        SaveWindowDimensions();
        Hide();
    }

    private void RestoreFromTray(RadioButton? page)
    {
        var restoring = !IsVisible || WindowState == WindowState.Minimized;
        var restoreState = immersive is { } full
            ? full.Placement.ShowCommand == 3 ? WindowState.Maximized : WindowState.Normal : visibleState;
        if (!IsVisible)
        {
            // Restore the pre-minimize state before making the window and its taskbar button visible.
            WindowState = restoreState;
            Show();
        }
        else if (WindowState == WindowState.Minimized)
            WindowState = restoreState;
        if (immersive is not null && page is not null) LeaveImmersive();
        else if (restoring && immersive is not null)
        {
            var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            var bounds = Forms.Screen.FromHandle(handle).Bounds;
            SetFrameBits(handle, 0);
            SetWindowPos(handle, IntPtr.Zero, bounds.X, bounds.Y, bounds.Width, bounds.Height, FrameChange);
        }
        if (page is not null) page.IsChecked = true;
        Activate();
    }

    private void InitializeDesktop()
    {
        SourceInitialized += (_, _) => SetNativeBackground();
        var display = Forms.Screen.FromPoint(Forms.Cursor.Position).WorkingArea;
        var primary = Forms.Screen.PrimaryScreen?.Bounds;
        var scaleX = (primary?.Width ?? SystemParameters.PrimaryScreenWidth) / SystemParameters.PrimaryScreenWidth;
        var scaleY = (primary?.Height ?? SystemParameters.PrimaryScreenHeight) / SystemParameters.PrimaryScreenHeight;
        var workWidth = display.Width / scaleX;
        var workHeight = display.Height / scaleY;
        MinWidth = Math.Min(MinWidth, workWidth);
        MinHeight = Math.Min(MinHeight, workHeight);
        var previous = store.ReadSetting<WindowDimensions>("window-dimensions");
        var halfAreaFactor = Math.Sqrt(0.5);
        Width = StartupLength(previous?.Width, workWidth * halfAreaFactor, MinWidth, workWidth);
        Height = StartupLength(previous?.Height, workHeight * halfAreaFactor, MinHeight, workHeight);
        normalSize = new Size(Width, Height);
        visibleState = previous?.Maximized == true ? WindowState.Maximized : WindowState.Normal;
        WindowState = visibleState;

        sizeSave = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        sizeSave.Tick += (_, _) => SaveWindowDimensions();
        SizeChanged += (_, _) => ScheduleWindowSave();
        StateChanged += DesktopStateChanged;
        Closed += (_, _) =>
        {
            SaveWindowDimensions();
            tray?.Dispose();
            tray = null;
        };
    }

    private void DesktopStateChanged(object? sender, EventArgs e)
    {
        if (switchingImmersive) return;
        if (WindowState == WindowState.Minimized)
        {
            SaveServiceSettingsOnLeave();
            SaveWindowDimensions();
            return;
        }
        if (immersive is not null) return;
        visibleState = WindowState;
        ScheduleWindowSave();
    }

    private void ScheduleWindowSave()
    {
        if (immersive is not null || switchingImmersive || !IsLoaded || WindowState == WindowState.Minimized) return;
        if (WindowState == WindowState.Normal && ActualWidth > 0 && ActualHeight > 0)
            normalSize = new Size(ActualWidth, ActualHeight);
        sizeSave?.Stop();
        sizeSave?.Start();
    }

    private void SaveWindowDimensions()
    {
        sizeSave?.Stop();
        if (normalSize.IsEmpty || normalSize.Width <= 0 || normalSize.Height <= 0) return;
        TryAction(() => store.SaveSetting("window-dimensions",
            new WindowDimensions(normalSize.Width, normalSize.Height, visibleState == WindowState.Maximized)));
    }

    private static double StartupLength(double? saved, double initial, double minimum, double maximum) =>
        Math.Clamp(saved is { } valid && double.IsFinite(valid) && valid > 0 ? valid : initial, minimum, maximum);

    private sealed record WindowDimensions(double Width, double Height, bool Maximized);
}
