using Lavrox.IPWho.AspNetCore;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection
{
    /// <summary>Registers the IPWho.org lookup.</summary>
    public static class IpwhoServiceCollectionExtensions
    {
        /// <summary>Registers the lookup. Add <c>app.UseIpwho()</c> to run it on each request.</summary>
        /// <param name="services">The application's services.</param>
        /// <param name="configure">Settings.</param>
        /// <returns>The services.</returns>
        public static IServiceCollection AddIpwho(this IServiceCollection services, Action<IpwhoOptions>? configure = null)
        {
            var options = services.AddOptions<IpwhoOptions>();
            if (configure is not null)
            {
                options.Configure(configure);
            }

            services.AddRouting();
            services.TryAddSingleton(provider =>
            {
                var settings = provider.GetRequiredService<IOptions<IpwhoOptions>>().Value;
                var configuration = provider.GetService<IConfiguration>();
                IpwhoConfiguration.RequireListsAreBound(configuration, settings);
                var key = settings.ApiKey ?? configuration?["IPWHO_API_KEY"];
                return new IpwhoClient(settings, key, provider.GetRequiredService<ILogger<IpwhoClient>>());
            });
            services.TryAddEnumerable(ServiceDescriptor.Singleton<MatcherPolicy, IpwhoMatcherPolicy>());
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, IpwhoStartupCheck>());
            return services;
        }

        /// <summary>
        /// Registers the lookup with settings from a configuration section. A country list may be
        /// written as a list or as one value such as "AU,NZ" (an environment variable, say). A key
        /// that is not a setting stops the app.
        /// </summary>
        /// <param name="services">The application's services.</param>
        /// <param name="section">The section, for example <c>builder.Configuration.GetSection("Ipwho")</c>.</param>
        /// <param name="configure">Settings made in code. They win over the section.</param>
        /// <returns>The services.</returns>
        public static IServiceCollection AddIpwho(
            this IServiceCollection services, IConfiguration section, Action<IpwhoOptions>? configure = null)
        {
            ArgumentNullException.ThrowIfNull(section);
            services.AddOptions<IpwhoOptions>().Configure(options => IpwhoConfiguration.Bind(section, options));
            return services.AddIpwho(configure);
        }
    }
}

namespace Microsoft.AspNetCore.Builder
{
    /// <summary>Runs the lookup and adds country rules to endpoints.</summary>
    public static class IpwhoApplicationBuilderExtensions
    {
        /// <summary>
        /// Looks up each request's visitor and applies the country rules. Put it after
        /// <c>UseForwardedHeaders</c> (and after <c>UseRouting</c> if you call that), and before
        /// whatever it should cover: static files, authentication, output caching.
        /// </summary>
        /// <param name="app">The application.</param>
        /// <returns>The application.</returns>
        public static IApplicationBuilder UseIpwho(this IApplicationBuilder app)
        {
            // A missing key or a wrong setting stops the app here, at start.
            _ = app.ApplicationServices.GetService<IpwhoClient>() ?? throw new InvalidOperationException(
                "ipwho: call builder.Services.AddIpwho() before app.UseIpwho()");
            return app.UseMiddleware<IpwhoMiddleware>();
        }

        /// <summary>Refuses visitors from the listed countries on these endpoints.</summary>
        /// <typeparam name="TBuilder">The endpoint or group builder.</typeparam>
        /// <param name="builder">The endpoint or group.</param>
        /// <param name="countries">Two-letter country codes.</param>
        /// <returns>The builder.</returns>
        public static TBuilder BlockCountries<TBuilder>(this TBuilder builder, params string[] countries)
            where TBuilder : IEndpointConventionBuilder =>
            builder.BlockCountries(new BlockCountriesAttribute(countries));

        /// <summary>Adds a block rule with its own settings.</summary>
        /// <typeparam name="TBuilder">The endpoint or group builder.</typeparam>
        /// <param name="builder">The endpoint or group.</param>
        /// <param name="rule">The rule.</param>
        /// <returns>The builder.</returns>
        public static TBuilder BlockCountries<TBuilder>(this TBuilder builder, BlockCountriesAttribute rule)
            where TBuilder : IEndpointConventionBuilder => builder.WithCountryRule(rule, rule);

        /// <summary>Lets through only visitors from the listed countries on these endpoints.</summary>
        /// <typeparam name="TBuilder">The endpoint or group builder.</typeparam>
        /// <param name="builder">The endpoint or group.</param>
        /// <param name="countries">Two-letter country codes, at least one.</param>
        /// <returns>The builder.</returns>
        public static TBuilder AllowCountries<TBuilder>(this TBuilder builder, params string[] countries)
            where TBuilder : IEndpointConventionBuilder =>
            builder.AllowCountries(new AllowCountriesAttribute(countries));

        /// <summary>Adds an allow rule with its own settings.</summary>
        /// <typeparam name="TBuilder">The endpoint or group builder.</typeparam>
        /// <param name="builder">The endpoint or group.</param>
        /// <param name="rule">The rule.</param>
        /// <returns>The builder.</returns>
        public static TBuilder AllowCountries<TBuilder>(this TBuilder builder, AllowCountriesAttribute rule)
            where TBuilder : IEndpointConventionBuilder => builder.WithCountryRule(rule, rule);

        private static TBuilder WithCountryRule<TBuilder>(this TBuilder builder, ICountryRuleMetadata rule, object metadata)
            where TBuilder : IEndpointConventionBuilder
        {
            var countryRule = rule.Rule; // a wrong code stops the app here
            builder.Add(endpoint =>
            {
                // MapStaticAssets, MapRazorComponents and YARP build their endpoints with no service
                // provider, so this only stops the app where the registrations can be seen.
                if (endpoint.ApplicationServices.GetService<IServiceProviderIsService>() is { } registered
                    && !registered.IsService(typeof(IpwhoClient)))
                {
                    throw new InvalidOperationException("ipwho: an endpoint has a country rule. Call services.AddIpwho().");
                }

                endpoint.Metadata.Add(metadata);
                // The rule is also part of the endpoint itself, so without the lookup it fails there.
                if (endpoint.RequestDelegate is { } next)
                {
                    endpoint.RequestDelegate = async context =>
                    {
                        if (await countryRule.EnforceAsync(context))
                        {
                            await next(context);
                        }
                    };
                }
            });
            return builder;
        }
    }
}

namespace Microsoft.AspNetCore.Http
{
    /// <summary>Reads what the lookup found.</summary>
    public static class IpwhoHttpContextExtensions
    {
        /// <summary>What was found for this request, or null when <c>UseIpwho</c> did not run.</summary>
        /// <param name="context">The current request.</param>
        /// <returns>The visitor's information.</returns>
        public static IpwhoInfo? GetIpwho(this HttpContext context) =>
            context.Items.TryGetValue(typeof(IpwhoInfo), out var info) ? info as IpwhoInfo : null;
    }
}
