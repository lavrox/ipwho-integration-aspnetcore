using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Lavrox.IPWho.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Lavrox.IPWho.AspNetCore.Tests;

/// <summary>A real ASP.NET Core app on Kestrel, with a stand-in for the API. No key, no network.</summary>
internal static class Support
{
    internal const string Secret = "SECRET";
    internal const string German = "91.0.0.1";

    /// <summary>A reply captured from GET /ip/91.0.0.1?get=geoLocation,timezone,currency,security</summary>
    internal static readonly string Germany = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "reply-91.0.0.1.json"));

    internal const string Australia =
        """{"success":true,"data":{"geoLocation":{"countryCode":"AU","country":"Australia","is_in_eu":false}}}""";

    /// <summary>Waits for something done off the request, such as the error handler.</summary>
    internal static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 500 && !done(); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(done());
    }

    internal static HttpResponseMessage Json(int status, string body) =>
        new((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    internal static FakeApi Replies(int status, string body) => new((_, _) => Task.FromResult(Json(status, body)));

    internal static IpwhoClient Client(Action<IpwhoOptions> configure, List<IpwhoError>? errors = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddIpwho(options =>
        {
            options.ApiKey = "test-key";
            if (errors is not null)
            {
                options.OnError = error =>
                {
                    lock (errors)
                    {
                        errors.Add(error);
                    }

                    return Task.CompletedTask;
                };
            }

            configure(options);
        });
        return services.BuildServiceProvider().GetRequiredService<IpwhoClient>();
    }

    internal static IpwhoClient Client(HttpMessageHandler api) => Client(options => options.BackchannelHandler = api);

    internal static void StandardRoutes(WebApplication app)
    {
        app.MapGet("/", (IpwhoInfo visitor) => visitor);
        app.MapGet("/health", (IpwhoInfo visitor) => visitor);
        app.MapGet("/blocked", () => Secret).BlockCountries("de");
        app.MapGet("/legal", () => Secret).BlockCountries(new BlockCountriesAttribute("DE") { StatusCode = 451 });
        app.MapGet("/other", () => Secret).BlockCountries("FR");
        app.MapGet("/eu", () => Secret).AllowCountries("DE", "FR");
        app.MapGet("/au", () => Secret).AllowCountries("AU");
        app.MapGet("/lenient", () => Secret).AllowCountries("AU").BlockCountries("DE");
        app.MapGet("/strict", () => Secret).BlockCountries(new BlockCountriesAttribute("DE") { BlockUnknown = true });
        app.MapGet("/attribute", [BlockCountries("DE")] () => Secret);
        var shop = app.MapGroup("/shop").BlockCountries("DE");
        shop.MapGet("", () => Secret);
        shop.MapGet("{item}", (string item) => Secret);
    }

    /// <summary>Starts an app. The default pipeline trusts a proxy on this machine.</summary>
    internal static async Task<TestApp> Start(
        HttpMessageHandler api,
        Action<IpwhoOptions>? configure = null,
        Action<WebApplication>? routes = null,
        Action<WebApplication>? pipeline = null,
        Action<WebApplicationBuilder>? setup = null,
        bool register = true)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory,
            WebRootPath = "wwwroot",
        });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.Configure<ForwardedHeadersOptions>(options => options.ForwardedHeaders = ForwardedHeaders.XForwardedFor);
        if (register)
        {
            builder.Services.AddIpwho(options =>
            {
                options.ApiKey = "test-key";
                options.BackchannelHandler = api;
                configure?.Invoke(options);
            });
        }

        setup?.Invoke(builder);
        var app = builder.Build();
        try
        {
            if (pipeline is null)
            {
                app.UseForwardedHeaders();
                app.UseIpwho();
            }
            else
            {
                pipeline(app);
            }

            (routes ?? StandardRoutes)(app);
            await app.StartAsync();
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }

        return new TestApp(app, new Uri(app.Urls.First()).Port);
    }
}

internal sealed class FakeApi(Func<HttpRequestMessage, int, Task<HttpResponseMessage>> replies) : HttpMessageHandler
{
    private readonly List<(Uri Uri, Dictionary<string, string> Headers)> _calls = [];

    internal FakeApi()
        : this((_, _) => Task.FromResult(Support.Json(200, Support.Germany)))
    {
    }

    internal IReadOnlyList<(Uri Uri, Dictionary<string, string> Headers)> Calls
    {
        get
        {
            lock (_calls)
            {
                return _calls.ToList();
            }
        }
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        int number;
        lock (_calls)
        {
            _calls.Add((request.RequestUri!, request.Headers.ToDictionary(h => h.Key, h => string.Join(" ", h.Value))));
            number = _calls.Count;
        }

        return replies(request, number);
    }
}

internal sealed record Reply(int Status, Dictionary<string, string> Headers, string Body)
{
    internal JsonElement Json => JsonDocument.Parse(Body).RootElement;

    internal string? Text(string name) => Json.GetProperty(name).GetString();
}

internal sealed class TestApp(WebApplication app, int port) : IAsyncDisposable
{
    internal int Port => port;

    internal IServiceProvider Services => app.Services;

    /// <summary>A request from the given visitor, through a proxy on this machine.</summary>
    internal Task<Reply> Get(string? visitor, string path) =>
        visitor is null ? Send(path) : Send(path, "X-Forwarded-For: " + visitor);

    /// <summary>The path goes on the wire exactly as written.</summary>
    internal async Task<Reply> Send(string path, params string[] headerLines)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        await using var stream = client.GetStream();
        var request = new StringBuilder($"GET {path} HTTP/1.0\r\nHost: localhost\r\n");
        foreach (var line in headerLines)
        {
            request.Append(line).Append("\r\n");
        }

        request.Append("\r\n");
        await stream.WriteAsync(Encoding.UTF8.GetBytes(request.ToString()));
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var raw = await reader.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(20));
        var split = raw.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        var head = raw[..split].Split("\r\n");
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in head.Skip(1))
        {
            var colon = line.IndexOf(':');
            headers[line[..colon]] = line[(colon + 1)..].Trim();
        }

        return new Reply(int.Parse(head[0].Split(' ')[1]), headers, raw[(split + 4)..]);
    }

    public async ValueTask DisposeAsync()
    {
        await app.StopAsync();
        await app.DisposeAsync();
    }
}
