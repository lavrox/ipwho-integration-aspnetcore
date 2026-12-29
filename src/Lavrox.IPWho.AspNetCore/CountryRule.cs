using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Lavrox.IPWho.AspNetCore;

/// <summary>One block or allow list, and what it does with a request.</summary>
internal sealed class CountryRule
{
    private readonly HashSet<string> _codes;
    private readonly bool _allow;
    private readonly bool _blockUnknown;
    private readonly int _status;

    private CountryRule(HashSet<string> codes, bool allow, bool blockUnknown, int status)
    {
        _codes = codes;
        _allow = allow;
        _blockUnknown = blockUnknown;
        _status = status;
    }

    internal static CountryRule Create(IEnumerable<string> countries, bool allow, bool blockUnknown, int status, string name)
    {
        var codes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var value in countries)
        {
            var text = value?.Trim() ?? string.Empty;
            if (text.Length == 0)
            {
                continue;
            }

            if (text.Length != 2 || !char.IsAsciiLetter(text[0]) || !char.IsAsciiLetter(text[1]))
            {
                throw new InvalidOperationException($"ipwho: {name}: \"{value}\" is not a two-letter country code");
            }

            var code = text.ToUpperInvariant();
            if (code == "UK")
            {
                throw new InvalidOperationException($"ipwho: {name}: use \"GB\" for the United Kingdom");
            }

            if (code == "EU")
            {
                throw new InvalidOperationException(
                    $"ipwho: {name}: \"EU\" is not a country. List each one, or check IpwhoInfo.IsEu");
            }

            codes.Add(code);
        }

        if (allow && codes.Count == 0)
        {
            throw new InvalidOperationException($"ipwho: {name}: the list is empty, which would block every country");
        }

        if (status is < 400 or > 599)
        {
            throw new InvalidOperationException(
                $"ipwho: {name}: a refusal status must be from 400 to 599 (use OnRefused to redirect)");
        }

        return new CountryRule(codes, allow, blockUnknown, status);
    }

    private bool Permits(string? countryCode) =>
        countryCode is null ? !_blockUnknown : _codes.Contains(countryCode.ToUpperInvariant()) == _allow;

    /// <summary>True to let the request on. Otherwise the response has been written.</summary>
    internal async Task<bool> EnforceAsync(HttpContext context)
    {
        var info = context.GetIpwho() ?? throw new InvalidOperationException(
            "ipwho: a country rule ran without the lookup, so the request was not let through. "
            + "Call services.AddIpwho() and app.UseIpwho().");
        if (Permits(info.CountryCode))
        {
            return true;
        }

        context.Response.StatusCode = _status;
        context.Response.Headers.CacheControl = "private, no-store";
        var options = context.RequestServices.GetRequiredService<IOptions<IpwhoOptions>>().Value;
        if (options.OnRefused is { } onRefused)
        {
            await onRefused(context, info);
        }
        else
        {
            context.Response.ContentType = "text/plain; charset=utf-8";
            await context.Response.WriteAsync("Sorry, this is not available in your country.");
        }

        return false;
    }
}
