using Eto.Forms;

namespace Rhino.AI.UI;

public partial class AIPanel
{
    public static Guid PanelId => typeof(AIPanel).GUID;

    internal bool PromptFromHost(string text) => !IsTurnedOffByPolicy && Model.PromptFromHost(text);

    // RH-100462: true when the administrator turned off the AI tools and the panel shows only PolicyNotice.
    // The constructor creates the chat view only when the tools are allowed; DataContext isn't a reliable
    // test, because Eto can inherit it from a parent control.
    private bool IsTurnedOffByPolicy => View is null;

    // RH-100462: what the panel shows instead of the chat page when DISABLE_RHINO_AI_TOOLS is set.
    private static Control PolicyNotice() => new Label
    {
        Text = AIPolicy.AIToolsDisabledNotice,
        Wrap = WrapMode.Word,
        VerticalAlignment = VerticalAlignment.Top,
    };

    // A newly loaded page holds no tokens, so the fingerprint has to be cleared or the resend is suppressed.
    private void OnPageLoaded(object? sender, WebViewLoadedEventArgs e)
    {
        ThemeFingerprint = null;
        OnThemeChanged(this, EventArgs.Empty);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !IsTurnedOffByPolicy && DataContext is AIPanelViewModel model) // RH-100462: never an inherited one
            model.Dispose();

        base.Dispose(disposing);
    }
}
