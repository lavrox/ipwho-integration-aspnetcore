using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Lavrox.IPWho.AspNetCore;

/// <summary>Endpoint metadata that carries a country rule.</summary>
internal interface ICountryRuleMetadata
{
    CountryRule Rule { get; }
}

/// <summary>
/// Refuses visitors from the listed countries, on an MVC controller or action, or on a minimal
/// API handler. Rules on a base class, the controller and the action all apply.
/// </summary>
/// <param name="countries">Two-letter country codes.</param>
// AllowMultiple: otherwise a rule on a subclass would replace the base class's rule.
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, Inherited = true, AllowMultiple = true)]
public sealed class BlockCountriesAttribute(params string[] countries) : Attribute, ICountryRuleMetadata, IAsyncResourceFilter
{
    private CountryRule? _rule;

    /// <summary>Two-letter country codes.</summary>
    public IReadOnlyList<string> Countries { get; } = countries;

    /// <summary>Also refuse visitors whose country is unknown.</summary>
    public bool BlockUnknown { get; set; }

    /// <summary>The status of a refusal, from 400 to 599. Default 403.</summary>
    public int StatusCode { get; set; } = StatusCodes.Status403Forbidden;

    CountryRule ICountryRuleMetadata.Rule =>
        _rule ??= CountryRule.Create(Countries, false, BlockUnknown, StatusCode, "BlockCountries");

    /// <inheritdoc />
    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        // MVC also checks it here, so a controller is never let through without the lookup.
        if (await ((ICountryRuleMetadata)this).Rule.EnforceAsync(context.HttpContext))
        {
            await next();
        }
    }
}

/// <summary>
/// Lets through only visitors from the listed countries (and, unless <see cref="BlockUnknown"/>,
/// visitors whose country is unknown). Rules on the controller and on the action both apply.
/// </summary>
/// <param name="countries">Two-letter country codes, at least one.</param>
// AllowMultiple: otherwise a rule on a subclass would replace the base class's rule.
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, Inherited = true, AllowMultiple = true)]
public sealed class AllowCountriesAttribute(params string[] countries) : Attribute, ICountryRuleMetadata, IAsyncResourceFilter
{
    private CountryRule? _rule;

    /// <summary>Two-letter country codes.</summary>
    public IReadOnlyList<string> Countries { get; } = countries;

    /// <summary>Also refuse visitors whose country is unknown.</summary>
    public bool BlockUnknown { get; set; }

    /// <summary>The status of a refusal, from 400 to 599. Default 403.</summary>
    public int StatusCode { get; set; } = StatusCodes.Status403Forbidden;

    CountryRule ICountryRuleMetadata.Rule =>
        _rule ??= CountryRule.Create(Countries, true, BlockUnknown, StatusCode, "AllowCountries");

    /// <inheritdoc />
    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        if (await ((ICountryRuleMetadata)this).Rule.EnforceAsync(context.HttpContext))
        {
            await next();
        }
    }
}
