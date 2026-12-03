using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace RemoteMan.Protocols.Rdp;

/// <summary>
/// Copy-on-select for RDP. The selection lives on the remote machine, so after a mouse drag
/// (or a double-click) inside the session we send Ctrl+C to the remote; RDP clipboard
/// redirection then brings the text to the local clipboard. A low-level mouse hook is used
/// because the ActiveX window swallows mouse messages before WinForms sees them.
/// A drag that moved something instead (a window by its title bar, a scrollbar, a window edge) gets no Ctrl+C:
/// in a command prompt with nothing selected Ctrl+C is "cancel" and prints a fresh prompt line, or stops what runs.
/// </summary>
public sealed class CopyOnSelect : IDisposable
{
    private const int WH_MOUSE_LL = 14, WM_MOUSEMOVE = 0x0200, WM_LBUTTONDOWN = 0x0201, WM_LBUTTONUP = 0x0202;
    private const int DragThreshold = 5;
    /// <summary>Side of the square of screen pixels compared under the pointer at press and release.</summary>
    private const int Patch = 16;

    private readonly Control _target;
    private readonly HookProc _proc;
    private IntPtr _hook;
    /// <summary>Looks after release, this far apart: the remote may take a moment to finish a selection, or to redraw
    /// a window that was dropped somewhere else (busy link, or "show window contents while dragging" off).</summary>
    private const int CheckEveryMs = 100, ChecksAfterRelease = 4;
    /// <summary>During a drag, how often the spot under the pointer is compared with the one that was pressed.</summary>
    private const int SampleEveryMs = 80;

    private Point _down, _up;
    private byte[]? _atPress;
    private bool _wasDrag, _moved, _atPressHasDetail, _sampling;
    private int _checksLeft, _samples;
    private double _closest;
    private long _lastSampleTicks;
    private bool _pressedInside;
    private long _lastUpTicks;
    private readonly System.Windows.Forms.Timer _send = new() { Interval = CheckEveryMs };

    public CopyOnSelect(Control target)
    {
        _target = target;
        _proc = HookCallback;
        _send.Tick += (_, _) => CheckAfterRelease();
        Install();
    }

    /// <summary>Off for background tabs: the global mouse hook is removed, so many open
    /// sessions don't each add work to every mouse move on the machine.</summary>
    public bool Enabled
    {
        get => _hook != IntPtr.Zero;
        set { if (value) Install(); else Uninstall(); }
    }

    private void Install()
    {
        if (_hook != IntPtr.Zero) return;
        using var p = Process.GetCurrentProcess();
        _hook = SetWindowsHookEx(WH_MOUSE_LL, _proc, GetModuleHandle(p.MainModule?.ModuleName), 0);
    }

    private void Uninstall()
    {
        if (_hook != IntPtr.Zero) { UnhookWindowsHookEx(_hook); _hook = IntPtr.Zero; }
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        // Every mouse move on the machine passes through here (twice in split view): moves without a press in this
        // session go straight on.
        if (nCode >= 0 && (wParam != WM_MOUSEMOVE || _pressedInside) && _target.IsHandleCreated && _target.Visible)
        {
            var info = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            var pt = new Point(info.x, info.y);
            if (wParam == WM_LBUTTONDOWN)
            {
                var inside = IsInside(pt);
                if (_send.Enabled) Finish(); // a new press before the last drag was settled: settle it now
                _down = pt;
                _pressedInside = inside;
                // What was under the pointer before the press reaches the remote.
                _atPress = inside ? Grab(pt) : null;
                _atPressHasDetail = _atPress is not null && RemoteMan.Core.Rdp.DragGuess.HasDetail(_atPress);
                _moved = false;
                _samples = 0;
                _closest = double.MaxValue;
                _lastSampleTicks = Environment.TickCount64;
            }
            else if (wParam == WM_MOUSEMOVE && !_moved && !_sampling && _atPressHasDetail && IsDrag(pt)
                     && Environment.TickCount64 - _lastSampleTicks >= SampleEveryMs)
            {
                // A window dragged with its contents shows the grabbed spot under the pointer while it moves. Looked
                // at after the hook returns, so a busy screen never holds up the pointer.
                _lastSampleTicks = Environment.TickCount64;
                _sampling = true;
                try { _target.BeginInvoke((Action)(() => { _sampling = false; if (_pressedInside && !_moved) Compare(pt); })); }
                catch (InvalidOperationException) { _sampling = false; }
            }
            else if (wParam == WM_LBUTTONUP && _pressedInside && IsInside(pt))
            {
                var dragged = IsDrag(pt);
                var now = Environment.TickCount64;
                var doubleClick = now - _lastUpTicks < SystemInformation.DoubleClickTime;
                _lastUpTicks = now;
                // Let the remote finish its selection first, then copy.
                if (dragged || doubleClick)
                {
                    _up = pt;
                    _wasDrag = dragged;
                    _checksLeft = ChecksAfterRelease;
                    _send.Stop();
                    _send.Start();
                }
                _pressedInside = false;
            }
            else if (wParam == WM_LBUTTONUP) _pressedInside = false;
        }
        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    private bool IsOurWindowForeground()
    {
        var fg = GetForegroundWindow();
        return fg == _target.TopLevelControl?.Handle || GetAncestor(_target.Handle, 2 /* GA_ROOT */) == fg;
    }

    private bool IsInside(Point pt) => _target.RectangleToScreen(_target.ClientRectangle).Contains(pt) && IsOurWindowForeground();

    private bool IsDrag(Point pt) => Math.Abs(pt.X - _down.X) > DragThreshold || Math.Abs(pt.Y - _down.Y) > DragThreshold;

    private void Compare(Point pt)
    {
        if (_atPress is null || Grab(pt) is not { } now) return;
        _samples++;
        var d = RemoteMan.Core.Rdp.DragGuess.Difference(_atPress, now);
        _closest = Math.Min(_closest, d);
        if (d <= RemoteMan.Core.Rdp.DragGuess.Tolerance) _moved = true;
    }

    /// <summary>Dragging a window by its title bar is a drag too. Then the grabbed spot shows up under the pointer
    /// (while moving, or once the remote redraws after release), and there is nothing selected to copy: no Ctrl+C,
    /// which a command prompt would take as "cancel".</summary>
    private void CheckAfterRelease()
    {
        if (_wasDrag && !_moved && _atPress is not null)
        {
            Compare(_up);
            if (!_moved && --_checksLeft > 0) return; // look again on the next tick
        }
        Finish();
    }

    private void Finish()
    {
        _send.Stop();
        if (_wasDrag) Log();
        if (!_wasDrag || !_moved) SendCtrlC();
    }

    /// <summary>One line per drag in %LOCALAPPDATA%\RemoteMan\copy-on-select.log, so a wrong guess can be traced.</summary>
    private void Log()
    {
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RemoteMan");
            var file = Path.Combine(dir, "copy-on-select.log");
            Directory.CreateDirectory(dir);
            if (File.Exists(file) && new FileInfo(file).Length > 256 * 1024) File.Delete(file);
            var closest = _closest == double.MaxValue ? "n/a" : _closest.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
            File.AppendAllText(file, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} drag ({_down.X},{_down.Y})->({_up.X},{_up.Y}) " +
                $"{(_moved ? "moved: no copy" : "selection: Ctrl+C")} closest={closest} samples={_samples} " +
                $"captured={(_atPress is null ? "no" : "yes")}{Environment.NewLine}");
        }
        catch (Exception) { }
    }

    /// <summary>The screen pixels (BGRA) in a small square centered on <paramref name="center"/>, or null when the
    /// screen can't be read (a secure desktop, a locked workstation).</summary>
    private static byte[]? Grab(Point center)
    {
        try
        {
            using var bmp = new Bitmap(Patch, Patch, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
                g.CopyFromScreen(center.X - Patch / 2, center.Y - Patch / 2, 0, 0, new Size(Patch, Patch));
            var data = bmp.LockBits(new Rectangle(0, 0, Patch, Patch), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                var bytes = new byte[Patch * Patch * 4];
                for (var y = 0; y < Patch; y++)
                    Marshal.Copy(data.Scan0 + y * data.Stride, bytes, y * Patch * 4, Patch * 4);
                return bytes;
            }
            finally { bmp.UnlockBits(data); }
        }
        catch (Exception) { return null; }
    }

    private static void SendCtrlC()
    {
        var inputs = new[]
        {
            Key(0x11, false), Key(0x43, false), Key(0x43, true), Key(0x11, true), // Ctrl down, C down, C up, Ctrl up
        };
        SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }

    private static INPUT Key(ushort vk, bool up) => new()
    {
        type = 1,
        u = new InputUnion { ki = new KEYBDINPUT { wVk = vk, dwFlags = up ? 2u : 0u } },
    };

    public void Dispose()
    {
        _send.Dispose();
        Uninstall();
    }

    private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)] private struct MSLLHOOKSTRUCT { public int x, y; public uint mouseData, flags, time; public IntPtr extra; }
    [StructLayout(LayoutKind.Sequential)] private struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr extra; }
    [StructLayout(LayoutKind.Sequential)] private struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr extra; }
    [StructLayout(LayoutKind.Explicit)] private struct InputUnion { [FieldOffset(0)] public KEYBDINPUT ki; [FieldOffset(0)] public MOUSEINPUT mi; }
    // Sequential layout puts the union at the right offset on both 32- and 64-bit.
    [StructLayout(LayoutKind.Sequential)] private struct INPUT { public uint type; public InputUnion u; }

    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int idHook, HookProc fn, IntPtr hMod, uint threadId);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hhk);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern uint SendInput(uint n, INPUT[] inputs, int size);
}
