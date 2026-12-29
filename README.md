# IPWho.org for ASP.NET Core

IP geolocation middleware for [ASP.NET Core](https://dotnet.microsoft.com/apps/aspnet), using the [IPWho.org](https://www.ipwho.org) IP geolocation API. Add two lines and each request carries the visitor's country, currency, time zone and VPN and Tor flags. Block or allow countries with one more.

No dependencies beyond ASP.NET Core. Tested with ASP.NET Core 10 and 11, on Kestrel.

## Install

It is not on NuGet yet. Until the first release, get it from GitHub and reference the project:

```bash
# in your app's project folder; the clone goes beside it, not inside it
git clone https://github.com/lavrox/ipwho-integration-aspnetcore ../ipwho-integration-aspnetcore
dotnet add YourApp.csproj reference ../ipwho-integration-aspnetcore/src/Lavrox.IPWho.AspNetCore/Lavrox.IPWho.AspNetCore.csproj
```

Keep the clone outside your project folder, or your app compiles the library's files as its own.

## Set up

Get an API key from the [free plan](https://www.ipwho.org/free-plan) (2,000 lookups a day, no card), and keep it on your server:

```bash
export IPWHO_API_KEY=your-key
```

It is read from your app's configuration, so user secrets work too, or set `options.ApiKey`. Without a key the application does not start. Anything else that starts your app, such as your tests, needs one too: any text will do there, because requests from your own machine are never sent.

## Use

```csharp
using Lavrox.IPWho.AspNetCore;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddIpwho();

var app = builder.Build();

// app.UseForwardedHeaders();   // ONLY behind your own proxy: see "Behind a proxy"
app.UseIpwho();                 // before static files, caching and authentication

app.MapGet("/", (IpwhoInfo visitor) => new { visitor.CountryCode, visitor.Currency, visitor.TimeZone, visitor.IsVpn });
app.MapGet("/shop", () => "Shop open").BlockCountries("AQ");
app.MapGroup("/members").AllowCountries("AU", "NZ").MapGet("", () => "Members");

app.Run();
```

With controllers:

```csharp
[BlockCountries("AQ")]
public class ShopController : ControllerBase
{
    [HttpGet("/store")]
    public string Store() => HttpContext.GetIpwho()?.Currency ?? "unknown";
}
```

`HttpContext.GetIpwho()` is null when `UseIpwho` did not run. To look up some other address, inject `IpwhoClient` and call `LookupAsync`.

## What `IpwhoInfo` holds

For the address `91.0.0.1`:

| Property | Example | |
| --- | --- | --- |
| `Ip` | `"91.0.0.1"` | The public address that was looked up. |
| `CountryCode` | `"DE"` | Two-letter country code. |
| `Country` | `"Germany"` | |
| `IsEu` | `true` | Is the country in the EU. |
| `Currency` | `"EUR"` | The currency of the country. |
| `TimeZone` | `"Europe/Berlin"` | IANA time zone name. |
| `IsVpn` | `false` | VPN flag. |
| `IsTor` | `false` | Tor flag. |
| `Data` | `{ geoLocation, timezone, currency, security }` | The API's reply as a `JsonElement`, with its own key names (for example `postal_Code`). |
| `Error` | `null` | Why there is no answer, if there is none. |

Any of them can be `null`. In the reply, `region` and `city` often are. Location from an IP address is an estimate, and a visitor using a VPN can appear to be in another country. The VPN and Tor flags are basic signals, not a fraud check.

## Block or allow countries

On a minimal API endpoint or route group:

```csharp
app.MapGet("/shop", Shop).BlockCountries("AQ");                                           // 403 for these
app.MapGet("/news", News).BlockCountries(new BlockCountriesAttribute("AQ") { StatusCode = 451 });
app.MapGet("/au", Au).AllowCountries(new AllowCountriesAttribute("AU") { BlockUnknown = true });  // only these
```

On a controller or action, use `[BlockCountries("AQ")]` or `[AllowCountries("AU", "NZ")]`, with the same `StatusCode` and `BlockUnknown` settings. Rules on a base class, the controller and the action all apply.

For the whole application:

```csharp
builder.Services.AddIpwho(options => options.BlockedCountries = ["AQ"]);   // or options.AllowedCountries
```

Your own response, for every rule:

```csharp
builder.Services.AddIpwho(options =>
    options.OnRefused = (context, visitor) => context.Response.WriteAsync("Not available where you are."));
```

The application-wide lists cover every page of your app, so with them don't redirect to your own page (it would be refused too). A refused request never goes further, even if your handler writes nothing. A refusal is marked `Cache-Control: private, no-store`. If a CDN or page cache answers without running your app, your rules don't run, so don't let it cache the pages you guard.

### What each kind of rule covers

Rules depend on where `UseIpwho` is in your pipeline. Keep this order:

```csharp
app.UseForwardedHeaders();   // if you are behind a proxy
app.UseIpwho();
app.UseStaticFiles();        // whichever of these you use
app.UseOutputCache();
app.UseAuthentication();
app.UseAuthorization();
```

- **The application-wide lists** cover every request that reaches `UseIpwho`: your endpoints, addresses that match nothing, the websocket handshake (a refused visitor gets the refusal and no socket) and static files served after it. Anything answered by middleware placed before it is not covered.
- **Sign-in callbacks.** `WebApplication` adds authentication at the front of the pipeline by itself, so the callback paths of OpenID Connect, OAuth and similar are answered before `UseIpwho`. To cover them with the application-wide lists, call `app.UseAuthentication()` and `app.UseAuthorization()` yourself, after `app.UseIpwho()`. Endpoint rules never cover them.
- **Endpoint rules** (`BlockCountries`, `AllowCountries` and the attributes) travel with the endpoint, however the address is spelled. They don't apply to files served by `UseStaticFiles`.
- **Short-circuit endpoints** (`.ShortCircuit()`, `MapShortCircuit`) are answered by routing itself, which `WebApplication` puts first. The application-wide lists don't cover them, and one with a country rule answers with an error. To cover them, call `app.UseRouting()` after `app.UseIpwho()`. In that order an endpoint rule is checked after any output cache, so don't cache the endpoints you guard.
- **Caches.** Put `UseIpwho` before an output cache, and after `app.UseRouting()` if you call that yourself. Otherwise a cached page can be sent before the rule is checked.
- **A rule never passes without the lookup:** if `UseIpwho` is missing, a guarded endpoint answers with an error. One exception: the attribute on a minimal API handler does nothing if you never call `AddIpwho`, so on minimal APIs prefer `.BlockCountries()`.
- A streaming response is checked once, before it starts.
- Endpoint rules are tested on minimal APIs, MVC controllers (including areas) and `MapStaticAssets`. Razor Pages, Blazor, SignalR, gRPC and YARP are not tested.

## When there is no answer

**By default, a visitor whose country is unknown is let through**, by both block and allow rules. This includes the case where your daily lookups have run out. Use `BlockUnknown = true` (or `options.BlockUnknownCountries` for the application-wide lists) to refuse unknown visitors instead. That also refuses visitors on your own machine or private network, and every new visitor while lookups can't be made.

A country that is already known stays known: if a later lookup for that address fails or is refused, the last answer is used.

A failed lookup never fails the request (an exception thrown by your own `GetClientIp` or `Skip` is an error like any other in your app). `Error` says what happened:

| `Error` | Meaning |
| --- | --- |
| `no_public_ip` | The address is private, local or missing. Nothing was sent. |
| `not_found` | The API does not recognise the address. |
| `skipped` | Your `Skip` function returned true. |
| `timeout`, `network_error`, `bad_response`, `http_500`, `runtime_unavailable` and similar | The lookup failed. It is tried again after a minute. |
| `invalid_api_key`, `missing_entitlement`, `rate_limit_exceeded`, `burst_limit_exceeded` and other [API refusals](https://www.ipwho.org/docs/gettingstarted/errors) (401, 403, 429) | The API refused. The middleware stops calling for a minute (a second for the burst limit), then tries again. |

Failures are logged as warnings. Set `OnError` to send them elsewhere. Your key is never in them.

## Behind a proxy

The middleware looks up `HttpContext.Connection.RemoteIpAddress`. Behind a proxy or load balancer, that is the proxy until ASP.NET Core's [forwarded headers middleware](https://learn.microsoft.com/aspnet/core/host-and-deploy/proxy-load-balancer) is told to believe your proxy:

```csharp
using System.Net;
using Microsoft.AspNetCore.HttpOverrides;

builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders |= ForwardedHeaders.XForwardedFor;
    // A proxy on the same machine is trusted already. Add yours:
    options.KnownProxies.Add(IPAddress.Parse("10.0.0.5"));
    // or a range: options.KnownIPNetworks.Add(System.Net.IPNetwork.Parse("10.0.0.0/8"));
    options.ForwardLimit = 1; // the number of proxies you control
});

// ...
app.UseForwardedHeaders(); // before app.UseIpwho()
app.UseIpwho();
```

- **Too little** (no `UseForwardedHeaders`, your proxy not in the lists, or `ForwardLimit` below the number of your proxies): the address looked up is a proxy's, so you get no country, or the proxy's country, with no error.
- **Too much** (addresses trusted that are not your proxies, or both lists cleared): a visitor can choose their own address and get past your rules.
- **`ASPNETCORE_FORWARDEDHEADERS_ENABLED=true`** turns the headers on and clears both lists, so whoever connects is believed. Use it only if visitors can't reach your app except through your proxy.

If requests arrive with a forwarded header and no public address, a warning is logged once. On a host that puts the address in its own header, supply it yourself, and only if visitors can't reach your app except through that host:

```csharp
builder.Services.AddIpwho(options =>
    options.GetClientIp = context => context.Request.Headers["CF-Connecting-IP"]); // only if Cloudflare is in front
```

The guide to [a visitor's real IP address](https://www.ipwho.org/guides/get-visitor-ip-address) covers common hosts.

## Lookups and caching

Each new visitor address uses one lookup (IPv6 addresses in the same /64 share one). The answer is kept in memory for 24 hours, and requests that arrive together share one lookup. A restart empties the cache, and each process keeps its own. Bots have IP addresses too, so count their traffic when you choose a plan.

To make no lookup for some requests:

```csharp
builder.Services.AddIpwho(options => options.Skip = context => context.Request.Path.StartsWithSegments("/health"));
```

## Options

| Option | Default | |
| --- | --- | --- |
| `ApiKey` | `IPWHO_API_KEY` | Sent in the `X-API-Key` header, never in the URL. |
| `Timeout` | 1.5 seconds | Longest a request waits for a lookup. |
| `CacheDuration` | 24 hours | How long an answer is kept. |
| `MaxEntries` | `10000` | Most addresses kept in memory. |
| `GetClientIp` | `Connection.RemoteIpAddress` | Where the visitor's address comes from. |
| `Skip` | none | Return true to make no lookup. Country rules then treat the country as unknown. |
| `OnError` | log a warning | Gets an `IpwhoError` with `Code` and `Status`. |
| `BackchannelHandler` | none | For tests or an outbound proxy. It must not follow redirects. |
| `BlockedCountries` | none | Refused on every request. |
| `AllowedCountries` | none | The only countries let through, on every request. |
| `BlockUnknownCountries` | `false` | Whether those two lists also refuse an unknown country. |
| `RefusalStatusCode` | `403` | Status of a refusal by those two lists. |
| `OnRefused` | a short text | Your own response to a refused visitor. |

Settings can also come from configuration. Pass the section to `AddIpwho`:

```csharp
builder.Services.AddIpwho(builder.Configuration.GetSection("Ipwho"));
```

```json
{ "Ipwho": { "BlockedCountries": ["AQ"] } }
```

As an environment variable, a list can be one value (`Ipwho__BlockedCountries=AQ,BV`) or numbered (`Ipwho__BlockedCountries__0=AQ`). A key that is not a setting stops the app. Don't use `Configure<IpwhoOptions>` for this: .NET ignores a list written as one value.

## Privacy

The middleware sends visitors' IP addresses to IPWho.org. IP addresses can be personal data, so say so in your privacy notice.

## Links

- [IPWho.org](https://www.ipwho.org)
- [Free API key](https://www.ipwho.org/free-plan)
- [API documentation](https://www.ipwho.org/docs)
- [Source](https://github.com/lavrox/ipwho-integration-aspnetcore)

Built and run by [Lavrox](https://lavrox.com). MIT licence.
