using Microsoft.Extensions.Configuration;

namespace Lavrox.IPWho.AspNetCore;

/// <summary>
/// Reads settings from configuration. The .NET binder silently ignores a list written as one
/// value, which for a country list would let everyone in.
/// </summary>
internal static class IpwhoConfiguration
{
    private static readonly string[] Lists = [nameof(IpwhoOptions.BlockedCountries), nameof(IpwhoOptions.AllowedCountries)];

    private static readonly HashSet<string> Settings = new(StringComparer.OrdinalIgnoreCase)
    {
        nameof(IpwhoOptions.ApiKey), nameof(IpwhoOptions.Timeout), nameof(IpwhoOptions.CacheDuration),
        nameof(IpwhoOptions.MaxEntries), nameof(IpwhoOptions.BlockedCountries), nameof(IpwhoOptions.AllowedCountries),
        nameof(IpwhoOptions.BlockUnknownCountries), nameof(IpwhoOptions.RefusalStatusCode),
    };

    internal static void Bind(IConfiguration section, IpwhoOptions options)
    {
        foreach (var child in section.GetChildren())
        {
            if (!Settings.Contains(child.Key))
            {
                throw new InvalidOperationException($"ipwho: configuration: \"{child.Key}\" is not a setting");
            }
        }

        var blocked = Countries(section, nameof(IpwhoOptions.BlockedCountries));
        var allowed = Countries(section, nameof(IpwhoOptions.AllowedCountries));
        section.Bind(options);
        options.BlockedCountries = blocked ?? options.BlockedCountries;
        options.AllowedCountries = allowed ?? options.AllowedCountries;
    }

    /// <summary>A list, or one value split at commas. Null when the section does not have it.</summary>
    private static string[]? Countries(IConfiguration section, string name)
    {
        var list = section.GetSection(name);
        var items = list.GetChildren().ToArray();
        if (items.Length == 0)
        {
            return list.Value?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }

        if (!string.IsNullOrEmpty(list.Value))
        {
            throw new InvalidOperationException($"ipwho: configuration: give {name} as a list or as one value, not both");
        }

        return items
            .Select(item => item.Value
                ?? throw new InvalidOperationException($"ipwho: configuration: {name} is not a list of country codes"))
            .ToArray();
    }

    /// <summary>For settings bound some other way: stop rather than run without a list that was written.</summary>
    internal static void RequireListsAreBound(IConfiguration? configuration, IpwhoOptions options)
    {
        foreach (var name in Lists)
        {
            var bound = name == nameof(IpwhoOptions.BlockedCountries) ? options.BlockedCountries : options.AllowedCountries;
            if (bound is not { Length: > 0 } && !string.IsNullOrWhiteSpace(configuration?[$"Ipwho:{name}"]))
            {
                throw new InvalidOperationException(
                    $"ipwho: configuration has Ipwho:{name} as one value, which .NET does not bind to a list, so no rule "
                    + "would apply. Use services.AddIpwho(configuration.GetSection(\"Ipwho\")) or write it as a list.");
            }
        }
    }
}
