using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace HonorMagicBookHelper;

/// <summary>Which corner was pressed; the firmware reports the two corners as separate events.</summary>
internal enum TouchpadWindowCorner
{
    /// <summary>A press in the top-left corner: minimize the window in the foreground.</summary>
    TopLeft,

    /// <summary>A press in the top-right corner: close the window in the foreground.</summary>
    TopRight
}

/// <summary>What the top-right corner press does to the foreground window.</summary>
internal enum CornerCloseAction
{
    /// <summary>Post WM_CLOSE: closes the whole window.</summary>
    CloseWindow,

    /// <summary>Send Ctrl+W: closes only the current tab.</summary>
    CloseTab,

    /// <summary>Post WM_SYSCOMMAND / SC_CLOSE: for players that only react to the system menu close.</summary>
    SystemClose
}

/// <summary>
/// The action behind the corner press gesture: minimize or close the window that is
/// currently in the foreground.
///
/// The firmware only reports the press. HONOR PC Manager performs the window operation
/// itself, in user mode: MagicTouchPadPlugin.dll (ULOpermpl.cpp, CloseWindowsOrder at
/// 0x180033590) picks the close operation by the foreground process:
///
/// - tabbed browsers (msedge.exe, chrome.exe, GooBrowser.exe) get Ctrl+W, so the corner
///   press closes the tab, not every tab in the window;
/// - the two video players (QQLive.exe, QyClient.exe) get WM_SYSCOMMAND / SC_CLOSE;
/// - every other main window gets WM_CLOSE (explorer.exe always does).
///
/// The window checks repeat that plugin's idea of a main window: a visible top-level
/// window without an owner (an owner would make it a dialog) and with a minimize box
/// (without one it is a gadget or a tool window). A window that fails those checks is
/// left alone, which is also why the helper's own panel is never touched: it has no
/// minimize box.
/// </summary>
internal static class WindowCornerActions
{
    private const uint CtrlWInputCount = 4;

    internal static void Apply(TouchpadWindowCorner corner)
    {
        var window = NativeMethods.GetForegroundWindow();
        if (!IsMainWindow(window))
        {
            // Not an error: the press happened over a dialog, the desktop or a tool
            // window. Logged because the absence of the action is otherwise unexplainable.
            AppLog.Info($"Touchpad corner {corner} ignored: the foreground window is not a main window");
            return;
        }

        if (corner == TouchpadWindowCorner.TopLeft)
        {
            if (NativeMethods.IsIconic(window))
                return;

            // Posted rather than sent: the target window lives on another thread, and a busy
            // window must not stall the HID reader.
            if (!NativeMethods.PostMessage(window, NativeMethods.WmSysCommand, new IntPtr(NativeMethods.ScMinimize), IntPtr.Zero))
                AppLog.Error($"Touchpad corner press: could not post message 0x{NativeMethods.WmSysCommand:X} to the foreground window");
            return;
        }

        switch (ClassifyCloseTarget(ProcessNameOf(window)))
        {
            case CornerCloseAction.CloseTab:
                // Synthesised input goes to the focused window, which is the browser the
                // person is looking at; the tab closes without touching the other tabs.
                switch (SendCtrlW())
                {
                    case CtrlWSendResult.SkippedWindowsKeyHeld:
                        // The injected Ctrl+W would become Win+Ctrl+W, and releasing Win
                        // would open Start; skipping the close is safer than closing all tabs.
                        AppLog.Info("Touchpad corner press: skipped Ctrl+W because the Windows key is held");
                        break;
                    case CtrlWSendResult.Failed:
                        AppLog.Error("Touchpad corner press: could not send Ctrl+W to the foreground browser");
                        break;
                }
                return;
            case CornerCloseAction.SystemClose:
                if (!NativeMethods.PostMessage(window, NativeMethods.WmSysCommand, new IntPtr(NativeMethods.ScClose), IntPtr.Zero))
                    AppLog.Error($"Touchpad corner press: could not post message 0x{NativeMethods.WmSysCommand:X} to the foreground window");
                return;
            default:
                if (!NativeMethods.PostMessage(window, NativeMethods.WmClose, IntPtr.Zero, IntPtr.Zero))
                    AppLog.Error($"Touchpad corner press: could not post message 0x{NativeMethods.WmClose:X} to the foreground window");
                return;
        }
    }

    private enum CtrlWSendResult
    {
        Sent,
        SkippedWindowsKeyHeld,
        Failed
    }

    /// <summary>
    /// The close operation for a foreground process name, following the branches of the
    /// official CloseWindowsOrder: tabbed browsers close the tab, the video players take
    /// the system-menu close, everything else is closed with WM_CLOSE.
    /// </summary>
    internal static CornerCloseAction ClassifyCloseTarget(string? processName)
    {
        var name = NormalizeProcessName(processName);
        return name switch
        {
            "msedge" or "chrome" or "goobrowser" => CornerCloseAction.CloseTab,
            "qqlive" or "qyclient" => CornerCloseAction.SystemClose,
            _ => CornerCloseAction.CloseWindow
        };
    }

    private static string NormalizeProcessName(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
            return string.Empty;

        var name = processName.Trim();
        var separator = name.LastIndexOfAny(['\\', '/']);
        if (separator >= 0)
            name = name[(separator + 1)..];
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            name = name[..^4];
        return name.ToLowerInvariant();
    }

    private static string? ProcessNameOf(IntPtr window)
    {
        var threadId = NativeMethods.GetWindowThreadProcessId(window, out var processId);
        if (threadId == 0 || processId == 0)
            return null;

        try
        {
            using var process = Process.GetProcessById((int)processId);
            return process.ProcessName;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or Win32Exception)
        {
            // The window outlived its process or the process cannot be queried: an unknown
            // name closes the window the way every other application is closed.
            return null;
        }
    }

    private static CtrlWSendResult SendCtrlW()
    {
        var inputs = BuildCtrlWInputs(
            lShiftDown: NativeMethods.GetAsyncKeyState(NativeMethods.VkLShift) < 0,
            rShiftDown: NativeMethods.GetAsyncKeyState(NativeMethods.VkRShift) < 0,
            lAltDown: NativeMethods.GetAsyncKeyState(NativeMethods.VkLMenu) < 0,
            rAltDown: NativeMethods.GetAsyncKeyState(NativeMethods.VkRMenu) < 0,
            lControlDown: NativeMethods.GetAsyncKeyState(NativeMethods.VkLControl) < 0,
            rControlDown: NativeMethods.GetAsyncKeyState(NativeMethods.VkRControl) < 0,
            lWinDown: NativeMethods.GetAsyncKeyState(NativeMethods.VkLWin) < 0,
            rWinDown: NativeMethods.GetAsyncKeyState(NativeMethods.VkRWin) < 0);

        if (inputs.Length == 0)
            return CtrlWSendResult.SkippedWindowsKeyHeld;

        return NativeMethods.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeMethods.Input>()) == inputs.Length
            ? CtrlWSendResult.Sent
            : CtrlWSendResult.Failed;
    }

    /// <summary>
    /// Builds the SendInput sequence for Ctrl+W. Any physically held Shift or Alt keys are
    /// released first so a corner press never turns into Ctrl+Shift+W (which closes the
    /// whole browser window) or Ctrl+Alt+W. They are intentionally not pressed back down
    /// afterward to avoid leaving a stuck modifier if focus changes when the tab closes.
    /// A physically held Windows key skips Ctrl+W entirely (empty sequence): injecting
    /// Ctrl+W would deliver Win+Ctrl+W, and releasing Win would open Start. A physically
    /// held Ctrl key keeps its logical state by injecting only W down/up, because an
    /// injected Ctrl-up would clear the state of the Ctrl key the person still holds.
    /// </summary>
    internal static NativeMethods.Input[] BuildCtrlWInputs(
        bool lShiftDown,
        bool rShiftDown,
        bool lAltDown,
        bool rAltDown,
        bool lControlDown,
        bool rControlDown,
        bool lWinDown,
        bool rWinDown)
    {
        if (lWinDown || rWinDown)
            return [];

        var controlHeld = lControlDown || rControlDown;
        var inputs = new List<NativeMethods.Input>((int)CtrlWInputCount + 4);
        if (lShiftDown)
            inputs.Add(KeyInput(NativeMethods.VkLShift, NativeMethods.KeyEventFKeyUp));
        if (rShiftDown)
            inputs.Add(KeyInput(NativeMethods.VkRShift, NativeMethods.KeyEventFKeyUp));
        if (lAltDown)
            inputs.Add(KeyInput(NativeMethods.VkLMenu, NativeMethods.KeyEventFKeyUp));
        if (rAltDown)
            inputs.Add(KeyInput(NativeMethods.VkRMenu, NativeMethods.KeyEventFKeyUp));

        if (!controlHeld)
            inputs.Add(KeyInput(NativeMethods.VkControl, 0));
        inputs.Add(KeyInput(NativeMethods.VkW, 0));
        inputs.Add(KeyInput(NativeMethods.VkW, NativeMethods.KeyEventFKeyUp));
        if (!controlHeld)
            inputs.Add(KeyInput(NativeMethods.VkControl, NativeMethods.KeyEventFKeyUp));
        return inputs.ToArray();
    }

    private static NativeMethods.Input KeyInput(ushort virtualKey, uint flags)
        => new()
        {
            Type = NativeMethods.InputKeyboard,
            Union = new NativeMethods.InputUnion
            {
                Ki = new NativeMethods.KeybdInput { WVk = virtualKey, DwFlags = flags }
            }
        };

    private static bool IsMainWindow(IntPtr window)
    {
        if (window == IntPtr.Zero || !NativeMethods.IsWindowVisible(window))
            return false;

        if (NativeMethods.GetWindow(window, NativeMethods.GwOwner) != IntPtr.Zero)
            return false;

        var style = unchecked((uint)NativeMethods.GetWindowLongPtr(window, NativeMethods.GwlStyle).ToInt64());
        return (style & NativeMethods.WsChild) == 0
            && (style & NativeMethods.WsMinimizeBox) != 0;
    }
}
