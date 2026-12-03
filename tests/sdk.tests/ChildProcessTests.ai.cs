using System.Collections.Concurrent;

using Rhino.AI;

namespace sdk.tests;

public class ChildProcessTests
{

    private static string TestChild { get; } = Path.Combine(
        AppContext.BaseDirectory,
        OperatingSystem.IsWindows() ? "StdioTestServer.exe" : "StdioTestServer");

    [Test]
    [CancelAfter(10_000)]
    public async Task ErrorTailKeepsTheLastLinesAndReportsEveryLine(CancellationToken token)
    {
        ConcurrentQueue<string> reported = new();
        using ChildProcess child = new(TestChild, ["--stderr-lines", "25"], reportErrorLine: reported.Enqueue);

        child.Start();
        await child.WaitForExitAsync(token);

        Assert.That(reported, Is.EqualTo(Lines(1, 25)));
        Assert.That(child.ErrorTail, Is.EqualTo(string.Join("\n", Lines(6, 20))));
    }

    [Test]
    [CancelAfter(10_000)]
    public async Task NonAsciiRoundTripsAsUtf8(CancellationToken token)
    {
        const string text = "Rhinocéros ✓ 犀牛 Ελληνικά";
        using ChildProcess child = new(TestChild, ["--echo"]);

        child.Start();
        await child.StandardInput.WriteLineAsync(text);
        await child.StandardInput.FlushAsync(token);

        Assert.That(await child.StandardOutput.ReadLineAsync(token), Is.EqualTo(text));
    }

    [Test]
    [CancelAfter(10_000)]
    public async Task DeadlineKillsTheChild(CancellationToken token)
    {
        using ChildProcess child = new(TestChild, ["--wait"]);
        child.Start();

        using CancellationTokenSource deadline = new(TimeSpan.FromMilliseconds(200));
        Assert.That(await child.TryWaitForExitAsync(deadline.Token), Is.False);

        await child.WaitForExitAsync(token);
    }

    [Test]
    [CancelAfter(10_000)]
    public async Task StopLetsAChildReadingStdinExit(CancellationToken token)
    {
        using ChildProcess child = new(TestChild, ["--echo"]);
        child.Start();

        child.Stop(TimeSpan.FromSeconds(5));
        await child.WaitForExitAsync(token);

        Assert.That(child.ExitCode, Is.Zero);
    }

    [Test]
    public void MissingExecutableDoesNotStart()
    {
        using ChildProcess child = new(Path.Combine(AppContext.BaseDirectory, "no-such-child"), []);
        Assert.That(child.TryStart(), Is.False);
    }

    private static IEnumerable<string> Lines(int first, int count)
        => Enumerable.Range(first, count).Select(i => $"line{i}");

}
