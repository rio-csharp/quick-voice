using System.Diagnostics;
using System.Runtime.InteropServices;

namespace QuickVoice;

/// <summary>
/// Global WH_KEYBOARD_LL push-to-talk listener.
/// Pure hold-to-record behavior: pressing the hotkey starts recording, releasing stops it.
/// Other keys never interrupt or cancel an active recording.
/// </summary>
internal sealed class GlobalHotkeyHook : IDisposable
{
    private const int WhKeyboardLl = 13;
    private const int WmKeyDown = 0x0100;
    private const int WmKeyUp = 0x0101;
    private const int WmSysKeyDown = 0x0104;
    private const int WmSysKeyUp = 0x0105;
    private const uint LlkhfInjected = 0x10;

    private readonly LowLevelKeyboardProc _proc;
    private IntPtr _hookId;
    private int _targetVk;
    private bool _isDown;
    private int _disposed;

    public event Action? HoldStarted;
    public event Action? HoldReleased;

    public GlobalHotkeyHook(string hotkeyName)
    {
        _targetVk = ParseVirtualKey(hotkeyName);
        _proc = HookCallback;
    }

    public bool UpdateHotkey(string hotkeyName)
    {
        var nextVk = ParseVirtualKey(hotkeyName);
        if (nextVk == _targetVk) return false;
        _targetVk = nextVk;
        _isDown = false;
        return true;
    }

    /// <summary>
    /// Checks physical key state to recover if WM_KEYUP was swallowed by UAC/Lock screen.
    /// </summary>
    public bool IsPhysicallyDown() => (GetAsyncKeyState(_targetVk) & 0x8000) != 0;

    public void Install()
    {
        if (_hookId != IntPtr.Zero) return;
        using var curProcess = Process.GetCurrentProcess();
        using var curModule = curProcess.MainModule;
        _hookId = SetWindowsHookEx(WhKeyboardLl, _proc, GetModuleHandle(curModule?.ModuleName), 0);
        if (_hookId == IntPtr.Zero)
        {
            throw new InvalidOperationException($"Failed to install global keyboard hook (Win32 error: {Marshal.GetLastWin32Error()})");
        }
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var info = Marshal.PtrToStructure<KbdLlHookStruct>(lParam);
            if ((info.flags & LlkhfInjected) == 0)
            {
                var msg = wParam.ToInt32();
                var isKeyDown = msg == WmKeyDown || msg == WmSysKeyDown;
                var isKeyUp = msg == WmKeyUp || msg == WmSysKeyUp;
                var vk = (int)info.vkCode;

                if (vk == _targetVk)
                {
                    if (isKeyDown && !_isDown)
                    {
                        _isDown = true;
                        HoldStarted?.Invoke();
                    }
                    else if (isKeyUp && _isDown)
                    {
                        _isDown = false;
                        HoldReleased?.Invoke();
                    }
                }
            }
        }
        return CallNextHookEx(_hookId, nCode, wParam, lParam);
    }

    private static int ParseVirtualKey(string name)
    {
        return Enum.TryParse<Keys>(name, true, out var key) ? (int)key : (int)Keys.RControlKey;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_hookId != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hookId);
            _hookId = IntPtr.Zero;
        }
    }

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KbdLlHookStruct
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);
}

internal static class TextInjector
{
    private const uint InputKeyboard = 1;
    private const uint KeyEventFKeyUp = 0x0002;
    private const ushort VkControl = 0x11;
    private const ushort VkV = 0x56;
    private const ushort VkMenu = 0x12;
    private const ushort VkMaskKey = 0xE8; // Unassigned virtual key used to suppress solo Alt menu activation

    // Pure Ctrl+V sequence with hardware scan codes.
    // Never emit an unconditional VK_MENU key-up: orphan Alt events trigger menu/KeyTips mode in Win11 Notepad.
    private static readonly Input[] PasteSequence =
    [
        KeyInput(VkControl, 0),
        KeyInput(VkV, 0),
        KeyInput(VkV, KeyEventFKeyUp),
        KeyInput(VkControl, KeyEventFKeyUp),
    ];

    private static readonly Input[] ReleaseAltSequence =
    [
        KeyInput(VkMaskKey, 0),
        KeyInput(VkMaskKey, KeyEventFKeyUp),
        KeyInput(VkMenu, KeyEventFKeyUp),
    ];

    private static readonly int InputStructSize = Marshal.SizeOf<Input>();
    private static readonly object PasteSync = new();
    private static int _pasteVersion;

    /// <summary>
    /// Pastes text into the active control via Clipboard + Ctrl+V, optionally restoring previous clipboard text.
    /// Uses a version counter so a rapid follow-up paste never gets overwritten by an earlier clipboard restore.
    /// Must be called on the STA UI thread.
    /// </summary>
    public static async Task PasteTextAsync(string text, bool restoreClipboard, int restoreDelayMs)
    {
        if (string.IsNullOrEmpty(text)) return;

        int myVersion;
        string? previousText = null;
        var hadText = false;

        lock (PasteSync)
        {
            myVersion = ++_pasteVersion;
        }

        if (restoreClipboard)
        {
            try
            {
                if (Clipboard.ContainsText())
                {
                    previousText = Clipboard.GetText();
                    hadText = true;
                }
            }
            catch { }
        }

        try
        {
            Clipboard.SetDataObject(text, true, 5, 20);
        }
        catch (Exception ex)
        {
            AppLog.Write($"Failed to write clipboard: {ex.Message}");
            return;
        }

        await Task.Delay(30);

        // Only release Alt (with mask key 0xE8) if Alt is actually still physically pressed.
        if ((GetAsyncKeyState(VkMenu) & 0x8000) != 0)
        {
            SendInput((uint)ReleaseAltSequence.Length, ReleaseAltSequence, InputStructSize);
            await Task.Delay(10);
        }

        var sent = SendInput((uint)PasteSequence.Length, PasteSequence, InputStructSize);
        if (sent != PasteSequence.Length)
        {
            AppLog.Write($"SendInput sent {sent}/{PasteSequence.Length} events (target window may be elevated under UIPI).");
        }

        if (restoreClipboard && hadText && previousText != null)
        {
            _ = RestoreClipboardLaterAsync(myVersion, text, previousText, restoreDelayMs);
        }
    }

    private static async Task RestoreClipboardLaterAsync(int expectedVersion, string pastedText, string previousText, int restoreDelayMs)
    {
        await Task.Delay(Math.Min(Math.Max(restoreDelayMs, 80), 1000));
        lock (PasteSync)
        {
            // A newer paste already started; do not touch the clipboard.
            if (expectedVersion != _pasteVersion) return;
        }
        try
        {
            if (Clipboard.ContainsText() && Clipboard.GetText() == pastedText)
            {
                Clipboard.SetDataObject(previousText, true, 3, 15);
            }
        }
        catch { }
    }

    private static Input KeyInput(ushort vk, uint flags) => new()
    {
        type = InputKeyboard,
        u = new InputUnion
        {
            ki = new KeyboardInput
            {
                wVk = vk,
                wScan = (ushort)MapVirtualKey(vk, 0),
                dwFlags = flags,
                time = 0,
                dwExtraInfo = IntPtr.Zero
            }
        }
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint type;
        public InputUnion u;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MouseInput mi;
        [FieldOffset(0)] public KeyboardInput ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, Input[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint uCode, uint uMapType);
}
