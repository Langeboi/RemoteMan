using Microsoft.Web.WebView2.Core;
using RemoteMan.Core.Model;

namespace RemoteMan.App.Services;

/// <summary>
/// Light or dark websites in web tabs. Tabs tell sites which scheme the user prefers
/// (prefers-color-scheme), so sites with a dark theme of their own (Proxmox, FortiGate, Grafana…)
/// come up dark. Dark unless changed under More; an entry can choose its own.
/// </summary>
public static class WebTheme
{
    private static WebColorScheme? _app;

    /// <summary>Raised when the app-wide scheme changes, so open tabs follow at once.</summary>
    public static event Action? Changed;

    /// <summary>The app-wide scheme (never Default).</summary>
    public static WebColorScheme App
    {
        get
        {
            if (_app is null)
            {
                var s = WebColorScheme.Dark;
                try { s = AppSettings.Load().WebColorScheme; } catch (Exception) { }
                _app = s == WebColorScheme.Default ? WebColorScheme.Dark : s;
            }
            return _app.Value;
        }
        set
        {
            var v = value == WebColorScheme.Default ? WebColorScheme.Dark : value;
            if (_app == v) return;
            _app = v;
            Changed?.Invoke();
        }
    }

    /// <summary>What a tab with this entry setting uses.</summary>
    public static WebColorScheme Resolve(WebColorScheme entry) => entry == WebColorScheme.Default ? App : entry;

    public static CoreWebView2PreferredColorScheme ToWebView(WebColorScheme scheme) => Resolve(scheme) switch
    {
        WebColorScheme.Light => CoreWebView2PreferredColorScheme.Light,
        WebColorScheme.System => CoreWebView2PreferredColorScheme.Auto,
        _ => CoreWebView2PreferredColorScheme.Dark,
    };

    /// <summary>
    /// Darkens a page that still comes up light: the page is inverted and pictures/video inverted back,
    /// so they keep their colours. Pages that are dark already, or declare a dark colour scheme, are left alone.
    /// Checked a few times while the page loads (single-page apps paint late) and dropped again if the
    /// page turns dark by itself.
    /// </summary>
    public const string DarkenScript = """
        (() => {
          if (window.top !== window) return;
          const ID = 'remoteman-darken';
          const lum = c => {
            const m = /rgba?\(([\d.]+),\s*([\d.]+),\s*([\d.]+)(?:,\s*([\d.]+))?/.exec(c || '');
            if (!m || (m[4] !== undefined && +m[4] < 0.1)) return null;
            return (0.2126 * m[1] + 0.7152 * m[2] + 0.0722 * m[3]) / 255;
          };
          const pageIsLight = () => {
            const root = document.documentElement;
            if (!root || !document.body) return false;
            const scheme = getComputedStyle(root).colorScheme || '';
            if (/dark/.test(scheme) && !/light/.test(scheme)) return false;
            for (const el of [document.body, root]) {
              const l = lum(getComputedStyle(el).backgroundColor);
              if (l !== null) return l > 0.6;
            }
            return true; // nothing painted: the browser's white canvas shows through
          };
          const check = () => {
            const style = document.getElementById(ID);
            // Measure the page's own colours, not the ones this style paints.
            if (style && style.sheet) style.sheet.disabled = true;
            const light = pageIsLight();
            if (style && style.sheet) style.sheet.disabled = false;
            if (light && !style) {
              const s = document.createElement('style');
              s.id = ID;
              s.textContent =
                'html{filter:invert(0.9) hue-rotate(180deg)!important;background:#fff!important}' +
                'img,picture,video,canvas,iframe,embed,object,svg image,[style*="background-image"]{filter:invert(1) hue-rotate(180deg)!important}';
              (document.head || document.documentElement).appendChild(s);
            } else if (!light && style) style.remove();
          };
          document.addEventListener('DOMContentLoaded', check);
          window.addEventListener('load', () => { check(); setTimeout(check, 1500); setTimeout(check, 5000); });
        })();
        """;
}
