namespace Rhino.AI.UI;

// Links come from agent-written markdown, and the Mac shell throws on any address NSURL rejects, so only absolute addresses with a known scheme are handed on.
internal static class PanelLinks
{
    private static HashSet<string> Schemes { get; } = new(StringComparer.OrdinalIgnoreCase)
    {
        Uri.UriSchemeHttp,
        Uri.UriSchemeHttps,
        Uri.UriSchemeMailto,
        Uri.UriSchemeFile,
    };

    public static Uri? Parse(string link)
    {
        if (!Uri.TryCreate(link.Trim(), UriKind.Absolute, out Uri? uri))
            return null;

        return Schemes.Contains(uri.Scheme) ? uri : null;
    }
}
