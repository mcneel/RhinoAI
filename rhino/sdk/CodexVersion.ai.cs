using System;
using System.Diagnostics;
using System.Threading.Tasks;

namespace Rhino.AI;

// Older Codex builds leave tool_name out of MCP approval requests, so Rhino cannot ask about the call and declines it.
internal static class CodexVersion
{

    public static readonly Version Minimum = new(0, 171, 0);

    private const int TimeoutMs = 5000;

    public static Version? Of(string exePath)
    {
        try
        {
            using Process process = new()
            {
                StartInfo = new ProcessStartInfo(exePath, "--version")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                },
            };
            process.Start();
            Task<string> output = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();

            if (!process.WaitForExit(TimeoutMs))
            {
                try { process.Kill(); } catch (InvalidOperationException) { }
                return null;
            }

            return output.Wait(TimeoutMs) ? FromVersionOutput(output.Result) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Reads "codex-cli 0.171.0-alpha.13.2" as 0.171.0.</summary>
    internal static Version? FromVersionOutput(string? output)
    {
        string? text = output?.Trim();
        if (string.IsNullOrEmpty(text)) return null;

        int space = text!.LastIndexOf(' ');
        return Parse(space < 0 ? text : text.Substring(space + 1));
    }

    /// <summary>Reads "rhino/0.171.0-alpha.13.2 (Windows …) …" as 0.171.0.</summary>
    public static Version? FromUserAgent(string? userAgent)
    {
        int slash = userAgent?.IndexOf('/') ?? -1;
        if (slash < 0) return null;

        string rest = userAgent!.Substring(slash + 1);
        int space = rest.IndexOf(' ');
        return Parse(space < 0 ? rest : rest.Substring(0, space));
    }

    private static Version? Parse(string text)
    {
        int dash = text.IndexOf('-');
        return Version.TryParse(dash < 0 ? text : text.Substring(0, dash), out Version? version) ? version : null;
    }
}
