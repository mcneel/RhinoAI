using System;
using System.Net.Http;

namespace Rhino.AI;

internal sealed class RateLimitedException(string vendor, TimeSpan retryAfter, string reason)
    : HttpRequestException($"{vendor} rejected the request (429): {reason}")
{
    public string Vendor { get; } = vendor;

    public TimeSpan RetryAfter { get; } = retryAfter;
}
