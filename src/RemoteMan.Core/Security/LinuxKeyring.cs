using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace RemoteMan.Core.Security;

/// <summary>
/// Linux stand-in for DPAPI: a random 256-bit key per user, kept in the desktop keyring (Secret Service: GNOME Keyring,
/// KWallet, KeePassXC) through secret-tool. Secrets are AES-256-GCM under that key, so they open only for this user,
/// on this machine, while the keyring is unlocked (it unlocks with the desktop login).
/// Without a Secret Service (a bare window manager, SSH session) the key falls back to a file only this user can read,
/// and <see cref="UsesFallbackFile"/> says so, so the app can tell the user.
/// </summary>
public static class LinuxKeyring
{
    private const string Service = "remoteman";
    private const string Account = "local-key";
    private static byte[]? _key;
    private static readonly object Gate = new();

    /// <summary>True when the key lives in a file instead of the keyring (no Secret Service was reachable).</summary>
    public static bool UsesFallbackFile { get; private set; }

    /// <summary>Where the fallback key goes: $XDG_DATA_HOME/RemoteMan/local.key (mode 600).</summary>
    public static string FallbackPath
    {
        get
        {
            var data = Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } x
                ? x : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
            return Path.Combine(data, "RemoteMan", "local.key");
        }
    }

    /// <summary>The user's key, created on first use.</summary>
    public static byte[] Key
    {
        get
        {
            lock (Gate)
            {
                if (_key is not null) return _key;
                // A key file from an earlier run without a keyring stays in use, so nothing saved then becomes unreadable.
                if (File.Exists(FallbackPath))
                {
                    _key = Convert.FromBase64String(File.ReadAllText(FallbackPath).Trim());
                    UsesFallbackFile = true;
                    return _key;
                }
                if (Lookup() is { } stored) return _key = Convert.FromBase64String(stored);
                var fresh = RandomNumberGenerator.GetBytes(32);
                if (Store(Convert.ToBase64String(fresh)) && Lookup() is not null) return _key = fresh;
                WriteFallback(fresh);
                UsesFallbackFile = true;
                return _key = fresh;
            }
        }
    }

    private static string? Lookup()
    {
        var (code, output) = Run(["lookup", "service", Service, "account", Account], null);
        return code == 0 && output.Trim() is { Length: > 0 } v ? v : null;
    }

    private static bool Store(string value) =>
        Run(["store", "--label=RemoteMan local secrets key", "service", Service, "account", Account], value).Code == 0;

    private static (int Code, string Output) Run(string[] args, string? stdin)
    {
        try
        {
            var psi = new ProcessStartInfo("secret-tool")
            {
                UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            if (stdin is not null) p.StandardInput.Write(stdin);
            p.StandardInput.Close();
            var output = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(15000)) { try { p.Kill(); } catch { } return (-1, ""); }
            return (p.ExitCode, output);
        }
        catch (Exception) { return (-1, ""); }  // secret-tool missing
    }

    private static void WriteFallback(byte[] key)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FallbackPath)!);
        var opts = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) opts.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var f = new FileStream(FallbackPath, opts);
        f.Write(Encoding.ASCII.GetBytes(Convert.ToBase64String(key)));
    }
}

/// <summary>
/// Local secrets on Linux, under the key in <see cref="LinuxKeyring"/>.
/// Format: "K1" + base64( nonce(12) | tag(16) | ciphertext ).
/// </summary>
public sealed class KeyringSecretProtector : ISecretProtector
{
    private readonly byte[] _key;

    public KeyringSecretProtector() : this(LinuxKeyring.Key) { }
    public KeyringSecretProtector(byte[] key) => _key = key;

    public string Protect(string plaintext)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var data = Encoding.UTF8.GetBytes(plaintext);
        var cipher = new byte[data.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(_key, 16)) aes.Encrypt(nonce, data, cipher, tag);
        return "K1" + Convert.ToBase64String([.. nonce, .. tag, .. cipher]);
    }

    /// <summary>True for a protected secret from either platform ("K1…" here, "D1…" DPAPI on Windows), false for plain text.</summary>
    public static bool LooksProtected(string? text) =>
        text is { Length: > 2 } && (text.StartsWith("D1", StringComparison.Ordinal) || text.StartsWith("K1", StringComparison.Ordinal));

    public string Unprotect(string protectedText)
    {
        if (!protectedText.StartsWith("K1", StringComparison.Ordinal))
            throw new CryptographicException(protectedText.StartsWith("D1", StringComparison.Ordinal)
                ? "This secret was saved by RemoteMan on Windows (DPAPI) and can only be opened there. Use a shared vault passphrase to move secrets between Windows and Linux."
                : "Not a RemoteMan secret.");
        var raw = Convert.FromBase64String(protectedText[2..]);
        if (raw.Length < 28) throw new CryptographicException("Not a RemoteMan secret.");
        var plain = new byte[raw.Length - 28];
        using (var aes = new AesGcm(_key, 16)) aes.Decrypt(raw.AsSpan(0, 12), raw.AsSpan(28), raw.AsSpan(12, 16), plain);
        return Encoding.UTF8.GetString(plain);
    }
}
