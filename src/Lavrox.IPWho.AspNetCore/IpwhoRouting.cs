using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Matching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Lavrox.IPWho.AspNetCore;

/// <summary>
/// Puts an endpoint's country rules around the endpoint itself, as routing selects it. So a rule
/// holds wherever app.UseIpwho() sits relative to app.UseRouting(), and never passes without it.
/// </summary>
internal sealed class IpwhoMatcherPolicy : MatcherPolicy, IEndpointSelectorPolicy
{
    private readonly ConditionalWeakTable<Endpoint, Endpoint> _guarded = new();

    // After the policies that choose or replace endpoints.
    public override int Order => int.MaxValue;

    public bool AppliesToEndpoints(IReadOnlyList<Endpoint> endpoints) =>
        endpoints.Any(endpoint => endpoint.Metadata.GetMetadata<ICountryRuleMetadata>() is not null
            || endpoint.Metadata.GetMetadata<IDynamicEndpointMetadata>()?.IsDynamic == true);

    public Task ApplyAsync(HttpContext httpContext, CandidateSet candidates)
    {
        for (var i = 0; i < candidates.Count; i++)
        {
            if (!candidates.IsValidCandidate(i))
            {
                continue;
            }

            var endpoint = candidates[i].Endpoint;
            if (endpoint.RequestDelegate is not null && endpoint.Metadata.GetMetadata<ICountryRuleMetadata>() is not null)
            {
                candidates.ReplaceEndpoint(i, _guarded.GetValue(endpoint, Guard), candidates[i].Values);
            }
        }

        return Task.CompletedTask;
    }

    private static Endpoint Guard(Endpoint endpoint)
    {
        var next = endpoint.RequestDelegate!;
        var rules = endpoint.Metadata.GetOrderedMetadata<ICountryRuleMetadata>();
        async Task Guarded(HttpContext context)
        {
            foreach (var metadata in rules)
            {
                if (!await metadata.Rule.EnforceAsync(context))
                {
                    return;
                }
            }

            await next(context);
        }

        return endpoint is RouteEndpoint route
            ? new RouteEndpoint(Guarded, route.RoutePattern, route.Order, route.Metadata, route.DisplayName)
            : new Endpoint(Guarded, endpoint.Metadata, endpoint.DisplayName);
    }
}

/// <summary>Builds every endpoint rule at start, so a wrong country code stops the app.</summary>
internal sealed class IpwhoStartupCheck(IServiceProvider services) : IHostedLifecycleService
{
    public Task StartedAsync(CancellationToken cancellationToken)
    {
        foreach (var endpoint in services.GetService<EndpointDataSource>()?.Endpoints ?? [])
        {
            foreach (var metadata in endpoint.Metadata.GetOrderedMetadata<ICountryRuleMetadata>())
            {
                _ = metadata.Rule;
            }
        }

        return Task.CompletedTask;
    }

    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
