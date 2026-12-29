using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Lavrox.IPWho.AspNetCore;

/// <summary>Looks up each request's visitor, then applies the country rules.</summary>
internal sealed class IpwhoMiddleware
{
    private readonly RequestDelegate _next;
    private readonly IpwhoClient _client;
    private readonly IpwhoOptions _options;
    private readonly List<CountryRule> _rules = [];

    public IpwhoMiddleware(RequestDelegate next, IpwhoClient client, IOptions<IpwhoOptions> options)
    {
        _next = next;
        _client = client;
        _options = options.Value;
        var unknown = _options.BlockUnknownCountries;
        var status = _options.RefusalStatusCode;
        if (_options.BlockedCountries is { } blocked)
        {
            _rules.Add(CountryRule.Create(blocked, false, unknown, status, "BlockedCountries"));
        }

        if (_options.AllowedCountries is { } allowed)
        {
            _rules.Add(CountryRule.Create(allowed, true, unknown, status, "AllowedCountries"));
        }
    }

    public async Task InvokeAsync(HttpContext context)
    {
        context.Items[typeof(IpwhoInfo)] = await LookAsync(context);
        foreach (var rule in _rules)
        {
            if (!await rule.EnforceAsync(context))
            {
                return;
            }
        }

        // The endpoint's own rules are checked here too when routing has already run, so that
        // nothing between here and the endpoint (an output cache, say) answers first.
        foreach (var metadata in context.GetEndpoint()?.Metadata.GetOrderedMetadata<ICountryRuleMetadata>() ?? [])
        {
            if (!await metadata.Rule.EnforceAsync(context))
            {
                return;
            }
        }

        await _next(context);
    }

    private async Task<IpwhoInfo> LookAsync(HttpContext context)
    {
        if (_options.Skip?.Invoke(context) == true)
        {
            return IpwhoInfo.Unanswered(null, "skipped");
        }

        var address = _options.GetClientIp is { } getClientIp
            ? getClientIp(context)
            : context.Connection.RemoteIpAddress?.ToString();
        var info = await _client.LookupAsync(address);
        // A forwarded request with no public address usually means a proxy setting is wrong,
        // and then no visitor's country is ever known.
        if (info.Error == "no_public_ip"
            && (context.Request.Headers.ContainsKey("X-Forwarded-For") || context.Request.Headers.ContainsKey("X-Original-For"))
            && _client.FirstNoPublicIpWarning())
        {
            _client.Report(new IpwhoError("no_public_ip", null,
                "ipwho: no public address for a forwarded request. Check UseForwardedHeaders or GetClientIp."));
        }

        return info;
    }
}
