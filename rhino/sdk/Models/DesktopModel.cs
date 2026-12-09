using System;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Rhino.AI.Models;

internal abstract class DesktopModel(string name, string vendor, string? exePath, string? effort) : IModel
{

    public string Name { get; } = name;
    public string Vendor { get; } = vendor;
    public string? Effort { get; } = effort;

    internal string? ExePath { get; } = exePath;

    public bool Available => ExePath is not null;

    internal CliSession? Cli { get; private set; }

    public async IAsyncEnumerable<ITurn> StreamAsync(Harness harness, IEnumerable<ITurn> turns, [EnumeratorCancellation]CancellationToken token)
    {
        throw new NotImplementedException($"Do not call {nameof(StreamAsync)} on desktop Models. Use the Agent.");

        // required for code to compile
#pragma warning disable CS0162 // Unreachable code detected
        yield break;
#pragma warning restore CS0162 // Unreachable code detected
    }

    public async Task<IEnumerable<ITurn>> SendAsync(Harness harness, IEnumerable<ITurn> turns, CancellationToken token)
    {
        throw new NotImplementedException($"Do not call {nameof(SendAsync)} on desktop Models. Use the Agent.");
    }

    internal void UseCli(CliSession cli)
    {
        Cli?.Dispose();
        Cli = cli;
    }

    internal void Release() => Cli?.Release();

    public void Dispose()
    {
        Cli?.Dispose();
        GC.SuppressFinalize(this);
    }

    ~DesktopModel()
    {
        Cli?.Kill();
    }

}
