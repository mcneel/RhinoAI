using System.IO;
using System.Reflection;
using System.Drawing;

using Rhino.UI;
using Rhino.Runtime;

using Rhino.AI.UI.Settings;

namespace Rhino.AI;

internal sealed class AIOptionsPage : OptionsDialogPage
{
    private const string IconResourceName = "Rhino.AI.Panel_light.svg";
    private const string DarkIconResourceName = "Rhino.AI.Panel_dark.svg";

    private const string EnglishTitle = "AI";
    private const string FormatValidDisplayNameStrippedChars = " _-,./()`~!#@$%^&*+=\":;?'\\[]{}|<>";

    private Eto.Forms.Panel? Host { get; set; }
    private SettingsView? View { get; set; }
    private bool IsSaved { get; set; }
    private Image? LightCachedImage { get; set; }
    private Image? DarkCachedImage { get; set; }

    public AIOptionsPage() : base(EnglishTitle)
    {
    }

    public override string LocalPageTitle => LocalTitle;

    private static string LocalTitle => Localization.LocalizeString("AI", 2);

    public static string OpenScript => HostUtils.RunningOnWindows
        ? string.Format("! _OptionsPage _{0}", EnglishTitle)
        : string.Format("! _PreferencesPage {0}", new string(LocalTitle.Where(c => FormatValidDisplayNameStrippedChars.IndexOf(c) < 0).ToArray()));

    private static SettingsTab? PendingTab { get; set; }

    // RunScript can't start a command from inside one that isn't a script runner, so wait for the caller's command to end.
    public static void Open(SettingsTab tab)
    {
        PendingTab = tab;
        Eto.Forms.Application.Instance.AsyncInvoke(() => RhinoApp.RunScript(OpenScript, false));
    }

    public override object PageControl => Host ??= NewHost();

    // Mac's Settings UI lists pages by icon; a page with no PageImage never shows in the navigation.
    public override Image PageImage => HostUtils.RunningInDarkMode switch
    {
        true => DarkCachedImage ??= LoadIcon(DarkIconResourceName),
        _ => LightCachedImage ??= LoadIcon(IconResourceName),
    };

    public override void OnHelp() => RhinoHelp.Show("commands/ai.htm");

    public override bool OnApply()
    {
        if (View is null)
            return true;

        IsSaved = View.TryCommit();
        return IsSaved;
    }

    // Mac keeps one page for the whole session and applies it whenever it stops being current, so a saved page reloads when shown again.
    public override bool OnActivate(bool active)
    {
        if (active)
        {
            Modified = true;
            if (IsSaved && Host is Eto.Forms.Panel host)
                Show(host);
            SelectPendingTab();
        }
        return base.OnActivate(active);
    }

    private Eto.Forms.Panel NewHost()
    {
        Eto.Forms.Panel host = new()
        {
            Width = 800,
            Height = 600,
            Padding = new Eto.Drawing.Padding(20),
        };
        host.UseRhinoStyle();
        Show(host);
        return host;
    }

    private void Show(Eto.Forms.Panel host)
    {
        SettingsView? previous = View;
        View = new SettingsView(SettingsViewModel.Load());
        View.UseRhinoStyle();
        host.Content = View;
        IsSaved = false;
        previous?.Dispose();
        SelectPendingTab();
    }

    private void SelectPendingTab()
    {
        if (View is null || PendingTab is not SettingsTab tab)
            return;

        View.Select(tab);
        PendingTab = null;
    }

    private static Bitmap LoadIcon(string resourceName)
    {
        Assembly assembly = typeof(AIOptionsPage).Assembly;
        using Stream stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded icon resource '{resourceName}' is missing.");

        using StreamReader reader = new(stream);
        string svg = reader.ReadToEnd();

        // The light and dark artwork are separate files, so the svg needs no dark-mode adjustment.
        const int pixels = 128;
        return DrawingUtilities.BitmapFromSvg(svg, pixels, pixels);
    }
}
