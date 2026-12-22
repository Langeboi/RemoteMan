using Microsoft.Web.WebView2.Core;
using RemoteMan.Core.Model;

namespace RemoteMan.App.Services;

/// <summary>The web tab colour scheme (<see cref="WebTheme"/>) in WebView2's terms.</summary>
public static class WebThemeWebView2
{
    public static CoreWebView2PreferredColorScheme ToWebView(WebColorScheme scheme) => WebTheme.Resolve(scheme) switch
    {
        WebColorScheme.Light => CoreWebView2PreferredColorScheme.Light,
        WebColorScheme.System => CoreWebView2PreferredColorScheme.Auto,
        _ => CoreWebView2PreferredColorScheme.Dark,
    };
}
