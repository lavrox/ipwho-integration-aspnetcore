using Lavrox.IPWho.AspNetCore;
using Microsoft.AspNetCore.HttpOverrides;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddIpwho(); // the key comes from IPWHO_API_KEY

// Only a proxy on this machine is believed. See "Behind a proxy" in the README.
builder.Services.Configure<ForwardedHeadersOptions>(options =>
    options.ForwardedHeaders |= ForwardedHeaders.XForwardedFor);

var app = builder.Build();

app.UseForwardedHeaders();
app.UseIpwho();

app.MapGet("/", (IpwhoInfo visitor) => new
{
    visitor.Ip,
    visitor.CountryCode,
    visitor.Currency,
    visitor.TimeZone,
    visitor.IsVpn,
    visitor.Error,
});
app.MapGet("/shop", () => "Shop open").BlockCountries("AQ");
app.MapGroup("/members").AllowCountries("AU", "NZ").MapGet("", () => "Members");

app.Run();
