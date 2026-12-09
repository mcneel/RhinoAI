using System;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

#pragma warning disable CS8424 // The EnumeratorCancellationAttribute will have no effect.

namespace Rhino.AI.Models;

/// <summary>
/// An AI Model
/// </summary>
internal interface IModel : IDisposable
{
    
    /// <summary>The Name of the Model</summary>
    public string Name { get; }

    // TODO : Id

    /// <summary>The Vendor of the Model</summary>
    public string Vendor { get; }

    /// <summary>The effort the Model was built with, or null for the vendor's default</summary>
    public string? Effort { get; }

    /// <summary>Send a series of messages to the Model</summary>
    /// <param name="harness">The Harness to use with the model</param>
    /// <param name="turns">The messages to start the conversation with</param>
    /// <param name="token">A Cancellation token</param>
    /// <returns>The response from the AI Model</returns>
    public Task<IEnumerable<ITurn>> SendAsync(Harness harness, IEnumerable<ITurn> turns, CancellationToken token);

    /// <summary>Send a series of messages to the Model</summary>
    /// <param name="harness">The Harness to use with the model</param>
    /// <param name="turns">The messages to start the conversation with</param>
    /// <param name="token">A Cancellation token</param>
    /// <returns>The response from the AI Model</returns>
    public IAsyncEnumerable<ITurn> StreamAsync(Harness harness, IEnumerable<ITurn> turns, [EnumeratorCancellation]CancellationToken token);

}
