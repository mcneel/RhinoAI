using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

using Rhino.AI.Server;

namespace Rhino.AI;

internal sealed class McpServer : IDisposable
{
    private const string ExternalRoute = "/";
    private const string AgentRoute = "/agent";

    private HttpListener? ExternalListener { get; set; }
    private HttpListener? AgentListener { get; set; }
    private CancellationTokenSource Cts { get; } = new CancellationTokenSource();

    public bool HasStarted => ExternalListener is not null || AgentListener is not null;

    public int Port { get; private set; }

    public DateTime StartTime { get; private set; } = DateTime.UtcNow;

    public bool Start(RhinoDoc doc, int port)
    {
        if (HasStarted)
            return true;
        Port = port;
        try
        {
            DocumentServices services = new(doc);

            // The external route is the Rhino MCP; the agent route is the panel's own hands, so each follows its own switch.
            if (KillSwitch.YesMCP)
                ExternalListener = Listen(port, ExternalRoute);
            if (KillSwitch.YesAI)
                AgentListener = Listen(port, $"{AgentRoute}/");

            if (ExternalListener is not null)
                _ = AcceptAsync(ExternalListener, new McpDispatcher(services, filtered: false), ExternalRoute);
            if (AgentListener is not null)
                _ = AcceptAsync(AgentListener, new McpDispatcher(services, filtered: true), AgentRoute);

            StartTime = DateTime.UtcNow;

            return HasStarted;
        }
        catch (Exception ex)
        {
            RhinoApp.WriteLine($"[RhinoAI] Failed to start: {DescribeException(ex)}");
            Stop();
            return false;
        }
    }

    // Both loopback spellings: a prefix is matched against the Host header, and on Unix it also picks the single address bound. Windows HTTP.SYS grants `localhost` unelevated, so the IP spelling degrades rather than failing the start.
    private static HttpListener Listen(int port, string prefixPath)
    {
        try
        { return Bind($"http://localhost:{port}{prefixPath}", $"http://127.0.0.1:{port}{prefixPath}"); }
        catch (HttpListenerException)
        { return Bind($"http://localhost:{port}{prefixPath}"); }
    }

    private static HttpListener Bind(params string[] prefixes)
    {
        HttpListener listener = new();
        foreach (string prefix in prefixes)
            listener.Prefixes.Add(prefix);
        try
        { listener.Start(); }
        catch
        {
            listener.Close();
            throw;
        }
        return listener;
    }

    private async Task AcceptAsync(HttpListener listener, McpDispatcher dispatcher, string route)
    {
        while (listener.IsListening && !Cts.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try
            { ctx = await listener.GetContextAsync().ConfigureAwait(false); }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                if (!Cts.IsCancellationRequested)
                    RhinoApp.WriteLine($"[RhinoAI] MCP listener for {route} stopped accepting: {DescribeException(ex)}");
                return;
            }

            _ = Task.Run(() => ServeAsync(ctx, dispatcher, route));
        }
    }

    private async Task ServeAsync(HttpListenerContext ctx, McpDispatcher dispatcher, string route)
    {
        try
        {
            if (!IsAllowedOrigin(ctx.Request.Headers["Origin"]))
                ctx.Response.StatusCode = (int)HttpStatusCode.Forbidden;
            else if (!string.Equals(NormalizePath(ctx.Request.Url), route, StringComparison.Ordinal))
                ctx.Response.StatusCode = (int)HttpStatusCode.NotFound;
            else if (!string.Equals(ctx.Request.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
                ctx.Response.StatusCode = (int)HttpStatusCode.MethodNotAllowed;
            else
                await dispatcher.HandleAsync(ctx, Cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpListenerException or IOException or ObjectDisposedException or OperationCanceledException)
        { }
        finally
        {
            try
            { ctx.Response.Close(); }
            catch (Exception ex) when (ex is HttpListenerException or IOException or ObjectDisposedException)
            { }
        }
    }

    // Browsers always send Origin on cross-site POSTs; native MCP clients send none. Mirrors McpRequestParser.IsAllowedOrigin in the SDK, which this assembly cannot reference.
    private static bool IsAllowedOrigin(string? origin)
        => string.IsNullOrEmpty(origin) || (Uri.TryCreate(origin, UriKind.Absolute, out Uri? uri) && uri.IsLoopback);

    private static string NormalizePath(Uri? url)
    {
        string path = url?.AbsolutePath ?? ExternalRoute;
        return path.Length > 1 ? path.TrimEnd('/') : path;
    }

    private static string DescribeException(Exception ex)
    {
        List<string> parts = [];
        Exception deepest = ex;
        for (Exception? cur = ex; cur is not null; cur = cur.InnerException)
        {
            parts.Add($"{cur.GetType().FullName}: {cur.Message}");
            deepest = cur;
        }

        string described = string.Join(" --> ", parts);

        return deepest is HttpListenerException || deepest.StackTrace is null
            ? described
            : $"{described}{Environment.NewLine}{deepest.StackTrace}";
    }

    public void Stop()
    {
        try
        { Cts.Cancel(); }
        catch { }

        CloseListener(ExternalListener);
        CloseListener(AgentListener);
        ExternalListener = null;
        AgentListener = null;
    }

    private static void CloseListener(HttpListener? listener)
    {
        try
        { listener?.Close(); }
        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
        { }
    }

    public void Dispose() => Stop();
}
