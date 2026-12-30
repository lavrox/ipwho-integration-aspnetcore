using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace Lavrox.IPWho.AspNetCore;

/// <summary>What is known about a request's visitor. A value that is not known is null.</summary>
/// <param name="Ip">The public address that was looked up.</param>
/// <param name="CountryCode">Two-letter country code.</param>
/// <param name="Country">Country name.</param>
/// <param name="IsEu">Is the country in the EU. Null when there is no country code.</param>
/// <param name="Currency">Currency code of the country.</param>
/// <param name="TimeZone">IANA time zone name.</param>
/// <param name="IsVpn">VPN flag.</param>
/// <param name="IsTor">Tor flag.</param>
/// <param name="Data">The API's "data" object with its own key names, without timezone.current_time.</param>
/// <param name="Error">Why there is no answer, or null when there is one.</param>
public sealed record IpwhoInfo(
    string? Ip,
    string? CountryCode,
    string? Country,
    bool? IsEu,
    string? Currency,
    string? TimeZone,
    bool? IsVpn,
    bool? IsTor,
    JsonElement? Data,
    string? Error)
{
    /// <summary>Lets a minimal API handler take an <see cref="IpwhoInfo"/> parameter.</summary>
    /// <param name="context">The current request.</param>
    /// <returns>What <c>UseIpwho</c> found.</returns>
    public static ValueTask<IpwhoInfo?> BindAsync(HttpContext context) =>
        ValueTask.FromResult<IpwhoInfo?>(context.GetIpwho() ?? throw new InvalidOperationException(
            "ipwho: the handler asks for IpwhoInfo, but the lookup did not run. Add app.UseIpwho()."));

    internal static IpwhoInfo Unanswered(string? ip, string? error) =>
        new(ip, null, null, null, null, null, null, null, null, error);
}

/// <summary>A failed lookup. It never holds the API key or the exception from the HTTP client.</summary>
/// <param name="Code">The value that <see cref="IpwhoInfo.Error"/> has.</param>
/// <param name="Status">The HTTP status, or null when there was none.</param>
/// <param name="Message">A line for a log.</param>
public sealed record IpwhoError(string Code, int? Status, string Message);
