using System.Runtime.InteropServices;
using RemoteMan.App.Platform;
using RemoteMan.Protocols.Rdp;

namespace RemoteMan.App.Services;

/// <summary>Shares an RDP tab's rectangle with Windows Desktop Sharing (<see cref="DesktopShare"/>).</summary>
public sealed class WindowsScreenShare : IScreenShare
{
    private readonly DesktopShare _desk = new();

    public static bool IsAvailable => DesktopShare.IsAvailable;

    public string ConnectionString => _desk.ConnectionString;
    public string Password => _desk.Password;
    public int Port => _desk.Port;
    public IReadOnlyList<(string Address, int Port)> Listeners => _desk.Listeners;

    public event Action<string>? ViewerConnected { add => _desk.ViewerConnected += value; remove => _desk.ViewerConnected -= value; }
    public event Action<string>? ViewerLeft { add => _desk.ViewerLeft += value; remove => _desk.ViewerLeft -= value; }

    public void Start(nint window) => _desk.Start(ScreenRect(window));

    public bool Follow(nint hwnd, bool tabActive)
    {
        var hidden = hwnd == IntPtr.Zero || !tabActive || !IsWindowVisible(hwnd) || IsIconic(GetAncestor(hwnd, 2));
        if (!hidden) _desk.SetArea(ScreenRect(hwnd));   // area first, so un-pausing never shows the whole window
        _desk.SetPaused(hidden);
        return hidden;
    }

    public void SetController(string? participantId) => _desk.SetController(participantId);
    public void Dispose() => _desk.Dispose();

    private static System.Drawing.Rectangle ScreenRect(IntPtr hwnd) =>
        hwnd != IntPtr.Zero && GetWindowRect(hwnd, out var r) ? System.Drawing.Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom) : System.Drawing.Rectangle.Empty;

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hWnd, uint flags);
}
