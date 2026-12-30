using System.Net;
using System.Text.RegularExpressions;

namespace Lavrox.IPWho.AspNetCore;

/// <summary>Reads IP addresses strictly: <see cref="IPAddress.TryParse(string, out IPAddress)"/> also accepts "1" and "0x7f.1".</summary>
internal static partial class IpAddresses
{
    // Private, local and reserved ranges have no location, and asking about them
    // still uses a lookup, so these are not sent.
    private static readonly IPNetwork[] NotPublic =
        new[]
        {
            "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16", "172.16.0.0/12",
            "192.168.0.0/16", "192.0.0.0/24", "192.0.2.0/24", "198.18.0.0/15", "198.51.100.0/24",
            "203.0.113.0/24", "224.0.0.0/4", "240.0.0.0/4", "::/128", "::1/128", "64:ff9b::/96",
            "2001:db8::/32", "fc00::/7", "fe80::/10", "ff00::/8",
        }.Select(prefix => IPNetwork.Parse(prefix)).ToArray();

    [GeneratedRegex(@"^\[(.*)\](:[0-9]+)?\z")]
    private static partial Regex Bracketed();

    [GeneratedRegex(@"^([0-9.]+):[0-9]+\z")]
    private static partial Regex Ipv4WithPort();

    [GeneratedRegex(@"^((25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])\.){3}(25[0-5]|2[0-4][0-9]|1[0-9][0-9]|[1-9]?[0-9])\z")]
    private static partial Regex Ipv4();

    [GeneratedRegex(@"^[0-9a-fA-F:.]+\z")]
    private static partial Regex Ipv6Characters();

    /// <summary>
    /// A public address in plain form, with the key it is cached under: IPv4 addresses one by
    /// one, IPv6 addresses by their /64, the block one connection usually gets.
    /// </summary>
    internal readonly record struct Public(string Text, string CacheKey);

    internal static Public? Read(string? value)
    {
        if (value is null || value.Length > 128)
        {
            return null;
        }

        var ip = value.Trim();
        // Some load balancers add a port: 203.0.113.7:5555 or [2001:db8::1]:5555.
        if (Bracketed().Match(ip) is { Success: true } bracketed)
        {
            ip = bracketed.Groups[1].Value;
        }
        else if (Ipv4WithPort().Match(ip) is { Success: true } withPort)
        {
            ip = withPort.Groups[1].Value;
        }

        var zone = ip.IndexOf('%');
        if (zone >= 0)
        {
            ip = ip[..zone];
        }

        var isShape = ip.Contains(':') ? Ipv6Characters().IsMatch(ip) : Ipv4().IsMatch(ip);
        if (!isShape || !IPAddress.TryParse(ip, out var address))
        {
            return null;
        }

        // An IPv4 address written as IPv6, in any spelling, is looked up as IPv4.
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
            ip = address.ToString();
        }

        foreach (var network in NotPublic)
        {
            if (network.BaseAddress.AddressFamily == address.AddressFamily && network.Contains(address))
            {
                return null;
            }
        }

        var bytes = address.GetAddressBytes();
        return new Public(ip, bytes.Length == 4 ? ip : Convert.ToHexString(bytes, 0, 8) + "/64");
    }
}
