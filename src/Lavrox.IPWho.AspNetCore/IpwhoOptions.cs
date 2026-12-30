using Microsoft.AspNetCore.Http;

namespace Lavrox.IPWho.AspNetCore;

/// <summary>Settings for <c>AddIpwho</c>.</summary>
public sealed class IpwhoOptions
{
    /// <summary>
    /// Your API key, sent in the X-API-Key header. When null, the IPWHO_API_KEY configuration
    /// value (an environment variable, for example) is used.
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>The longest a request waits for a lookup. Default 1.5 seconds.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromMilliseconds(1500);

    /// <summary>How long an answer is kept. Default 24 hours.</summary>
    public TimeSpan CacheDuration { get; set; } = TimeSpan.FromHours(24);

    /// <summary>The most addresses kept in memory. Default 10,000.</summary>
    public int MaxEntries { get; set; } = 10_000;

    /// <summary>
    /// Where the visitor's address comes from. Default: <c>HttpContext.Connection.RemoteIpAddress</c>,
    /// which the forwarded headers middleware sets behind a proxy.
    /// </summary>
    public Func<HttpContext, string?>? GetClientIp { get; set; }

    /// <summary>Return true to make no lookup. Country rules then treat the country as unknown.</summary>
    public Func<HttpContext, bool>? Skip { get; set; }

    /// <summary>Receives failed lookups. Default: a logged warning. Anything it throws is ignored.</summary>
    public Func<IpwhoError, Task>? OnError { get; set; }

    /// <summary>For tests or an outbound proxy. It must not follow redirects.</summary>
    public HttpMessageHandler? BackchannelHandler { get; set; }

    /// <summary>Countries refused on every request that reaches <c>UseIpwho</c>.</summary>
    public string[]? BlockedCountries { get; set; }

    /// <summary>The only countries let through by <c>UseIpwho</c>.</summary>
    public string[]? AllowedCountries { get; set; }

    /// <summary>Whether those two lists also refuse a visitor whose country is unknown.</summary>
    public bool BlockUnknownCountries { get; set; }

    /// <summary>The status of a refusal by those two lists. Default 403.</summary>
    public int RefusalStatusCode { get; set; } = StatusCodes.Status403Forbidden;

    /// <summary>
    /// Writes your own response to a refused visitor, for every rule. The status and
    /// <c>Cache-Control: private, no-store</c> are already set, and the request goes no further.
    /// </summary>
    public Func<HttpContext, IpwhoInfo, Task>? OnRefused { get; set; }

    // Only the tests change this. It is not public, so no setting can send the key elsewhere.
    internal string ApiUrl { get; set; } = "https://api.ipwho.org/ip/";
}
