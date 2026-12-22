using RemoteMan.App.Platform;

namespace RemoteMan.App.Services;

/// <summary>Copying logins for pasting elsewhere; each UI toolkit does the clipboard work (see <see cref="IUiPlatform"/>).</summary>
public static class CredentialClipboard
{
    public static TimeSpan ClearAfter => Ui.Platform.CredentialClearAfter;
    public static void CopyText(string text, bool secret) => Ui.Platform.CopyCredential(text, secret);
    public static void CopyBoth(string user, string password) => Ui.Platform.CopyCredentialBoth(user, password);
}
