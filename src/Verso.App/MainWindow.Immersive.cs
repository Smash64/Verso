using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using Forms = System.Windows.Forms;

namespace Verso.App;

public partial class MainWindow
{
    private ImmersiveState? immersive;

    private bool switchingImmersive;
    private int presentationVersion;
    private int? previousTransitions;

    private void ImmersiveClick(object sender, RoutedEventArgs e)
    {
        if (immersive is not null) LeaveImmersive();
        else EnterImmersive();
    }

    private void EnterImmersive()
    {
        if (immersive is not null || switchingImmersive || book is null || !IsVisible ||
            WindowState == WindowState.Minimized || WorkbenchPage.Visibility != Visibility.Visible || !SaveBeforeMoving()) return;
        var handle = new WindowInteropHelper(this).Handle;
        var placement = new WindowPlacement { Length = Marshal.SizeOf<WindowPlacement>() };
        if (!GetWindowPlacement(handle, ref placement)) { Say("无法读取当前窗口的位置。"); return; }
        var bounds = Forms.Screen.FromHandle(handle).Bounds;
        if (!GetWindowRect(handle, out var frame)) return;
        var previous = new ImmersiveState(GetWindowLong(handle,-16)&FrameBits,frame,placement,Keyboard.FocusedElement);
        ChangeWindowPresentation(handle, () =>
        {
            immersive=previous;

            Workspace.Width=Workspace.ActualWidth; Workspace.Height=Workspace.ActualHeight;
            SetFrameBits(handle,0);
            var resized=SetWindowPos(handle,IntPtr.Zero,bounds.X,bounds.Y,bounds.Width,bounds.Height,FrameChange|NoRedraw);
            if (!resized)
            {
                Workspace.Width=Workspace.Height=double.NaN;
                RestoreWindowPlacement(handle,previous);
                immersive=null;
                Say("无法切换为全屏。");
                return;
            }
            try { StartReading(); }
            catch (Exception ex) { RestoreWorkbench(handle,previous); Report(ex); }
            RedrawWindow(handle, IntPtr.Zero, IntPtr.Zero, RedrawFrame);
        });
    }

    private void LeaveImmersive()
    {
        if (switchingImmersive || immersive is not { } previous) return;
        var handle = new WindowInteropHelper(this).Handle;
        ChangeWindowPresentation(handle, () => RestoreWorkbench(handle, previous));
        visibleState = WindowState;
    }

    private void RestoreWorkbench(IntPtr handle, ImmersiveState previous)
    {
        RestoreWindowPlacement(handle,previous);
        StopReading();
        immersive=null;
        previous.Focus?.Focus();
        ScheduleQueue();
    }

    private void RestoreWindowPlacement(IntPtr handle, ImmersiveState previous)
    {
        SetFrameBits(handle, previous.FrameStyle);
        var rect = previous.Frame;
        if (SetWindowPos(handle, IntPtr.Zero, rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top, FrameChange)
            && WindowState == (previous.Placement.ShowCommand == 3 ? WindowState.Maximized : WindowState.Normal)) return;
        var placement = previous.Placement;
        if (!SetWindowPlacement(handle, ref placement))
            Say("Windows 无法恢复原来的窗口位置。");
    }

    // Commit caption and resize-border changes with the final pixel bounds in one non-client recalculation.
    private const int FrameBits = 0x00C00000 | 0x00040000;
    private const uint FrameChange = 0x0020 | 0x0010 | 0x0004 | 0x0100; // FRAMECHANGED, NOACTIVATE, NOZORDER, NOCOPYBITS
    private const uint NoRedraw = 0x0008; // SWP_NOREDRAW
    private const uint RedrawFrame = 0x0001 | 0x0020 | 0x0400; // RDW_INVALIDATE, RDW_NOERASE, RDW_FRAME
    private static void SetFrameBits(IntPtr handle, int bits) =>
        SetWindowLong(handle, -16, (GetWindowLong(handle, -16) & ~FrameBits) | bits);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(IntPtr window, int index, int value);
    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr window, out NativeFrame rect);
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeFrame { public int Left, Top, Right, Bottom; }

    private void ChangeWindowPresentation(IntPtr handle, Action change)
    {
        const int transitionsForcedDisabled = 3;
        switchingImmersive = true;
        var version = ++presentationVersion;
        var disabled = 1;
        if (previousTransitions is null &&
            DwmGetWindowAttribute(handle, transitionsForcedDisabled, out var prior, sizeof(int)) == 0 &&
            DwmSetWindowAttribute(handle, transitionsForcedDisabled, ref disabled, sizeof(int)) == 0)
            previousTransitions = prior;
        try { change(); }
        finally
        {
            switchingImmersive = false;
            if (previousTransitions is not null) Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ContextIdle, () =>
            {
                if (version != presentationVersion || previousTransitions is not { } restore) return;
                previousTransitions = null;
                if (HwndSource.FromHwnd(handle) is { IsDisposed: false })
                    DwmSetWindowAttribute(handle, transitionsForcedDisabled, ref restore, sizeof(int));
            });
        }
    }

    private bool HandleImmersiveKey(KeyEventArgs e)
    {
        if (e.Key==Key.F11 && WorkbenchPage.IsVisible)
        {
            if (!e.IsRepeat) ImmersiveClick(this,e);
            return true;
        }
        if (immersive==null) return false;
        return ReaderKey(e);
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RedrawWindow(IntPtr window, IntPtr updateRect, IntPtr updateRegion, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowPlacement(IntPtr window, ref WindowPlacement placement);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPlacement(IntPtr window, ref WindowPlacement placement);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPlacement
    {
        public int Length, Flags, ShowCommand;
        public int MinX, MinY, MaxX, MaxY;
        public int Left, Top, Right, Bottom;
    }

    private sealed record ImmersiveState(int FrameStyle, NativeFrame Frame, WindowPlacement Placement, IInputElement? Focus);
}
