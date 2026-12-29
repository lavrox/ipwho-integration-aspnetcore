using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Encodings.Web;
using Lavrox.IPWho.AspNetCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;
using static Lavrox.IPWho.AspNetCore.Tests.Support;

namespace Lavrox.IPWho.AspNetCore.Tests;

/// <summary>The middleware, the country rules and the trusted-proxy settings, in a running app.</summary>
public class WebTests
{
    private static void AssertRefused(Reply reply, int status = 403)
    {
        Assert.Equal(status, reply.Status);
        Assert.DoesNotContain(Secret, reply.Body);
        Assert.Equal("private, no-store", reply.Headers["Cache-Control"]);
    }

    private static void Mvc(WebApplicationBuilder builder) =>
        builder.Services.AddControllers().AddApplicationPart(typeof(WebTests).Assembly);

    // --- where the visitor's address comes from ---

    [Fact]
    public async Task AVisitorCannotPickTheirAddressPastTheTrustedProxy()
    {
        await using var app = await Start(new FakeApi());
        Assert.Equal("91.0.0.1", (await app.Get("8.8.4.4, 91.0.0.1", "/")).Text("ip"));
        var lines = await app.Send("/", "X-Forwarded-For: 8.8.4.4", "X-Forwarded-For: 91.0.0.2");
        Assert.Equal("91.0.0.2", lines.Text("ip"));
    }

    [Fact]
    public async Task ForwardedHeadersAreIgnoredByDefaultAndWarnedAboutOnce()
    {
        var api = new FakeApi();
        var errors = new List<IpwhoError>();
        await using var app = await Start(
            api,
            options => options.OnError = error =>
            {
                errors.Add(error);
                return Task.CompletedTask;
            },
            pipeline: web => web.UseIpwho());
        Assert.Equal("no_public_ip", (await app.Get(null, "/")).Text("error"));
        Assert.Empty(errors); // local development: nothing forwarded, nothing to say
        var reply = await app.Get(German, "/");
        Assert.Equal("no_public_ip", reply.Text("error"));
        Assert.Null(reply.Text("ip"));
        await app.Get(German, "/");
        Assert.Empty(api.Calls);
        Assert.Contains("UseForwardedHeaders", Assert.Single(errors).Message);
    }

    [Fact]
    public async Task APeerThatIsNotATrustedProxyIsNotBelieved()
    {
        var api = new FakeApi();
        await using var app = await Start(api, setup: builder => builder.Services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.KnownProxies.Clear();
            options.KnownIPNetworks.Clear();
            options.KnownIPNetworks.Add(System.Net.IPNetwork.Parse("10.0.0.0/8"));
        }));
        Assert.Equal("no_public_ip", (await app.Get(German, "/")).Text("error"));
        Assert.Empty(api.Calls);
    }

    /// <summary>What the README warns about: the environment switch trusts every sender.</summary>
    [Fact]
    public async Task TheForwardedHeadersEnvironmentSwitchTrustsAnySender()
    {
        await using var app = await Start(
            new FakeApi(),
            pipeline: web => web.UseIpwho(),
            setup: builder => builder.Configuration["ForwardedHeaders_Enabled"] = "true");
        var options = app.Services.GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value;
        Assert.Empty(options.KnownProxies);
        Assert.Empty(options.KnownIPNetworks);
        Assert.Equal(German, (await app.Get(German, "/")).Text("ip"));
    }

    [Fact]
    public async Task YourOwnClientIpAndSkip()
    {
        var api = new FakeApi();
        await using var app = await Start(api, options =>
        {
            options.GetClientIp = _ => "91.0.0.9";
            options.Skip = context => context.Request.Path.StartsWithSegments("/health");
        });
        Assert.Equal("skipped", (await app.Get(null, "/health")).Text("error"));
        Assert.Empty(api.Calls);
        Assert.Equal("91.0.0.9", (await app.Get(null, "/")).Text("ip"));
    }

    // --- country rules ---

    [Fact]
    public async Task RulesRefuseAndLetThrough()
    {
        await using var app = await Start(new FakeApi());
        var blocked = await app.Get(German, "/blocked");
        AssertRefused(blocked);
        Assert.Equal("Sorry, this is not available in your country.", blocked.Body);
        AssertRefused(await app.Get(German, "/legal"), 451);
        Assert.Contains(Secret, (await app.Get(German, "/other")).Body);
        Assert.Contains(Secret, (await app.Get(German, "/eu")).Body);
        foreach (var path in new[] { "/au", "/lenient", "/attribute", "/shop", "/shop/shoes" })
        {
            AssertRefused(await app.Get(German, path));
        }
    }

    [Fact]
    public async Task AnUnknownCountryIsLetThroughUnlessBlockUnknown()
    {
        await using var app = await Start(Replies(500, "{}"));
        Assert.Contains(Secret, (await app.Get(German, "/lenient")).Body);
        Assert.Contains(Secret, (await app.Get(German, "/blocked")).Body);
        AssertRefused(await app.Get(German, "/strict"));
    }

    [Fact]
    public async Task AKnownCountryKeepsBeingRefusedWhenTheApiFails()
    {
        var api = new FakeApi((_, n) => Task.FromResult(
            n == 1 ? Json(200, Germany) : Json(429, """{"error":"rate_limit_exceeded"}""")));
        await using var app = await Start(api, options => options.CacheDuration = TimeSpan.FromMilliseconds(1));
        for (var i = 0; i < 3; i++)
        {
            AssertRefused(await app.Get(German, "/blocked"));
            await Task.Delay(50);
        }
    }

    [Fact]
    public async Task ApplicationWideRulesCoverEveryRequestThatReachesThem()
    {
        void StaticFirst(WebApplication web)
        {
            web.UseForwardedHeaders();
            web.UseIpwho();
            web.UseStaticFiles();
        }

        await using (var app = await Start(
            new FakeApi(),
            options =>
            {
                options.BlockedCountries = ["de"];
                options.RefusalStatusCode = 451;
            },
            pipeline: StaticFirst))
        {
            foreach (var path in new[] { "/", "/health", "/nothing-here", "/docs/price.txt", "//docs/price.txt" })
            {
                AssertRefused(await app.Get(German, path), 451);
            }

            Assert.Contains(Secret, (await app.Get(null, "/docs/price.txt")).Body);
        }

        await using (var app = await Start(new FakeApi(), options => options.AllowedCountries = ["AU", "NZ"]))
        {
            AssertRefused(await app.Get(German, "/"));
            Assert.Equal(200, (await app.Get(null, "/")).Status); // unknown is let through
        }

        await using (var app = await Start(new FakeApi(), options =>
        {
            options.BlockedCountries = [];
            options.BlockUnknownCountries = true;
        }))
        {
            Assert.Equal(200, (await app.Get(German, "/")).Status);
            AssertRefused(await app.Get(null, "/"));
        }
    }

    private static readonly string[] Spellings =
    [
        "/shop", "/shop/", "/shop//", "//shop", "/Shop", "/SHOP", "/%73hop", "/sh%6Fp", "/shop;x=1", "/./shop",
        "/x/../shop", "/x/%2e%2e/shop", "/shop%2F", "/shop?x=1", "/shop/shoes", "/SHOP/shoes", "/shop/%73hoes",
        "/shop//shoes", "/shop/./shoes", "/shop/a%2Fb", "/blocked", "/blocked/", "/BLOCKED", "/%62locked",
        "/./blocked", "/x/../blocked", "/attribute", "/attribute/", "/ATTRIBUTE", "/%61ttribute",
    ];

    [Theory]
    [InlineData("")]
    [InlineData("/base")]
    public async Task RulesHoldForEverySpellingThatReachesTheHandler(string pathBase)
    {
        void Pipeline(WebApplication web)
        {
            if (pathBase.Length > 0)
            {
                web.UsePathBase(pathBase);
            }

            web.UseRouting();
            web.UseForwardedHeaders();
            web.UseIpwho();
        }

        await using (var app = await Start(new FakeApi(), pipeline: Pipeline))
        {
            var leaked = new List<string>();
            foreach (var path in Spellings)
            {
                if ((await app.Get(German, pathBase + path)).Body.Contains(Secret))
                {
                    leaked.Add(pathBase + path);
                }
            }

            Assert.Empty(leaked);
        }

        // The same spellings do reach the handlers for a visitor who is let through.
        await using (var app = await Start(Replies(200, Australia), pipeline: Pipeline))
        {
            foreach (var path in new[] { "/shop", "/shop/", "/SHOP", "/%73hop", "/x/../shop", "/shop/%73hoes", "/%62locked" })
            {
                Assert.True((await app.Get(German, pathBase + path)).Body.Contains(Secret), pathBase + path);
            }
        }
    }

    [Fact]
    public async Task RulesHoldWhenRoutingRunsAfterTheLookup()
    {
        await using var app = await Start(new FakeApi(), pipeline: web =>
        {
            web.UseForwardedHeaders();
            web.UseIpwho();
            web.UseRouting();
        });
        AssertRefused(await app.Get(German, "/blocked"));
        AssertRefused(await app.Get(German, "/attribute"));
        AssertRefused(await app.Get(German, "/shop/shoes"));
        Assert.Contains(Secret, (await app.Get(German, "/other")).Body);
    }

    [Fact]
    public async Task ARuleOrAParameterWithoutTheLookupIsAnErrorNotASilentPass()
    {
        await using var app = await Start(new FakeApi(), pipeline: web => web.UseForwardedHeaders());
        foreach (var path in new[] { "/blocked", "/attribute", "/shop", "/" })
        {
            var reply = await app.Get(German, path);
            Assert.Equal(500, reply.Status);
            Assert.DoesNotContain(Secret, reply.Body);
        }
    }

    [Fact]
    public async Task AnEndpointRuleWithoutAddIpwhoIsAnErrorNotASilentPass()
    {
        try
        {
            await using var app = await Start(
                new FakeApi(),
                routes: web => web.MapGet("/blocked", () => Secret).BlockCountries("DE"),
                pipeline: _ => { },
                register: false);
            var reply = await app.Get(German, "/blocked");
            Assert.Equal(500, reply.Status);
            Assert.DoesNotContain(Secret, reply.Body);
        }
        catch (InvalidOperationException error)
        {
            Assert.Contains("AddIpwho", error.Message);
        }

        var missing = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Start(new FakeApi(), pipeline: web => web.UseIpwho(), register: false));
        Assert.Contains("AddIpwho", missing.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ControllersAreGuardedByTheirAttributes(bool routingFirst)
    {
        await using var app = await Start(
            new FakeApi(),
            setup: Mvc,
            pipeline: web =>
            {
                web.UseForwardedHeaders();
                if (routingFirst)
                {
                    web.UseRouting();
                }

                web.UseIpwho();
                if (!routingFirst)
                {
                    web.UseRouting();
                }
            },
            routes: web =>
            {
                web.MapControllers();
                web.MapAreaControllerRoute("admin", "admin", "admin/{controller}/{action=Index}");
            });
        foreach (var path in new[] { "/mvc", "/MVC/", "/mvc/7", "/mvc-action", "/mvc-allow", "/admin/panel", "/Admin/Panel/Index" })
        {
            AssertRefused(await app.Get(German, path));
        }

        Assert.Contains(Secret, (await app.Get(German, "/mvc-open")).Body);
    }

    [Fact]
    public async Task ARuleOnAllControllersAndOnAFallback()
    {
        await using var app = await Start(new FakeApi(), setup: Mvc, routes: web =>
        {
            web.MapControllers().BlockCountries("DE");
            web.MapFallback(() => Secret).BlockCountries("DE");
        });
        AssertRefused(await app.Get(German, "/mvc-open"));
        AssertRefused(await app.Get(German, "/nothing-here"));
        Assert.Contains(Secret, (await app.Get(null, "/nothing-here")).Body);
    }

    [Fact]
    public async Task AControllerWithoutAddIpwhoIsNotLetThrough()
    {
        await using var app = await Start(
            new FakeApi(), setup: Mvc, pipeline: _ => { }, routes: web => web.MapControllers(), register: false);
        var reply = await app.Get(German, "/mvc-action");
        Assert.Equal(500, reply.Status);
        Assert.DoesNotContain(Secret, reply.Body);
    }

    private static void OutputCache(WebApplicationBuilder builder) => builder.Services.AddOutputCache();

    private static void Cached(WebApplication web) =>
        web.MapGet("/cached", () => Secret).CacheOutput().BlockCountries("DE");

    private static FakeApi ByAddress() => new((request, _) => Task.FromResult(
        Json(200, request.RequestUri!.AbsolutePath.EndsWith("91.0.0.1", StringComparison.Ordinal) ? Germany : Australia)));

    [Fact]
    public async Task ARuleHoldsInFrontOfTheOutputCache()
    {
        await using var app = await Start(ByAddress(), setup: OutputCache, routes: Cached, pipeline: web =>
        {
            web.UseForwardedHeaders();
            web.UseIpwho();
            web.UseOutputCache();
        });
        Assert.Contains(Secret, (await app.Get("91.0.0.2", "/cached")).Body);
        AssertRefused(await app.Get(German, "/cached"));
    }

    /// <summary>What the README warns about: a cache in front answers before any rule.</summary>
    [Fact]
    public async Task AnOutputCacheInFrontOfTheLookupAnswersBeforeTheRule()
    {
        await using var app = await Start(ByAddress(), setup: OutputCache, routes: Cached, pipeline: web =>
        {
            web.UseForwardedHeaders();
            web.UseOutputCache();
            web.UseIpwho();
        });
        Assert.Contains(Secret, (await app.Get("91.0.0.2", "/cached")).Body);
        Assert.Contains(Secret, (await app.Get(German, "/cached")).Body);
    }

    private sealed class CallbackHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder), IAuthenticationRequestHandler
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
            Task.FromResult(AuthenticateResult.NoResult());

        public async Task<bool> HandleRequestAsync()
        {
            if (Request.Path != "/signin-callback")
            {
                return false;
            }

            await Response.WriteAsync(Secret);
            return true;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ApplicationWideRulesCoverASignInCallbackOnlyInFrontOfUseAuthentication(bool explicitly)
    {
        await using var app = await Start(
            new FakeApi(),
            options => options.BlockedCountries = ["DE"],
            setup: builder => builder.Services.AddAuthentication("callback")
                .AddScheme<AuthenticationSchemeOptions, CallbackHandler>("callback", null),
            pipeline: web =>
            {
                web.UseForwardedHeaders();
                web.UseIpwho();
                if (explicitly)
                {
                    web.UseAuthentication();
                }
            });
        var reply = await app.Get(German, "/signin-callback");
        if (explicitly)
        {
            AssertRefused(reply);
        }
        else
        {
            // WebApplication adds UseAuthentication in front by itself, as the README says.
            Assert.Contains(Secret, reply.Body);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task YourOwnRefusalAndOneThatSendsNothingOrFails(bool appWide)
    {
        string[]? everywhere = appWide ? ["DE"] : null;
        await using (var app = await Start(new FakeApi(), options =>
        {
            options.BlockedCountries = everywhere;
            options.OnRefused = (context, visitor) =>
            {
                context.Response.Redirect("/sorry?" + visitor.CountryCode);
                return Task.CompletedTask;
            };
        }))
        {
            var reply = await app.Get(German, "/blocked");
            Assert.Equal(302, reply.Status);
            Assert.Equal("/sorry?DE", reply.Headers["Location"]);
            Assert.DoesNotContain(Secret, reply.Body);
        }

        await using (var app = await Start(new FakeApi(), options =>
        {
            options.BlockedCountries = everywhere;
            options.OnRefused = (_, _) => Task.CompletedTask;
        }))
        {
            AssertRefused(await app.Get(German, "/blocked"));
        }

        await using (var app = await Start(new FakeApi(), options =>
        {
            options.BlockedCountries = everywhere;
            options.OnRefused = (_, _) => throw new InvalidOperationException("view missing");
        }))
        {
            var reply = await app.Get(German, "/blocked");
            Assert.Equal(500, reply.Status);
            Assert.DoesNotContain(Secret, reply.Body);
        }
    }

    // --- websockets ---

    private static void Socket(WebApplication web) =>
        web.Map("/socket", async context =>
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
        }).BlockCountries("DE");

    private static ClientWebSocket WebSocketFrom(string visitor)
    {
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("X-Forwarded-For", visitor);
        socket.Options.CollectHttpResponseDetails = true;
        return socket;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARefusedWebsocketGetsTheRefusalAndNoSocket(bool appWide)
    {
        void Pipeline(WebApplication web)
        {
            web.UseForwardedHeaders();
            web.UseIpwho();
            web.UseWebSockets();
        }

        Action<WebApplication> routes = appWide
            ? web => web.Map("/socket", async context =>
            {
                using var socket = await context.WebSockets.AcceptWebSocketAsync();
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
            })
            : Socket;
        await using var app = await Start(
            ByAddress(),
            options => options.BlockedCountries = appWide ? ["DE"] : null,
            routes: routes,
            pipeline: Pipeline);
        var address = new Uri($"ws://127.0.0.1:{app.Port}/socket");

        using var refused = WebSocketFrom(German);
        await Assert.ThrowsAsync<WebSocketException>(() => refused.ConnectAsync(address, CancellationToken.None));
        Assert.Equal(HttpStatusCode.Forbidden, refused.HttpStatusCode);

        using var allowed = WebSocketFrom("91.0.0.2");
        await allowed.ConnectAsync(address, CancellationToken.None);
    }

    // --- settings ---

    private static async Task AssertFailsToStart(
        string message, Action<IpwhoOptions>? configure = null, Action<WebApplication>? routes = null)
    {
        var error = await Assert.ThrowsAnyAsync<Exception>(() => Start(new FakeApi(), configure, routes));
        Assert.Contains(message, error.ToString());
    }

    [Fact]
    public async Task SetupMistakesFailAtStart()
    {
        if (Environment.GetEnvironmentVariable("IPWHO_API_KEY") is null)
        {
            await AssertFailsToStart("set IPWHO_API_KEY", options => options.ApiKey = null);
        }

        await AssertFailsToStart("set IPWHO_API_KEY", options => options.ApiKey = "  ");
        await AssertFailsToStart("Timeout", options => options.Timeout = TimeSpan.Zero);
        await AssertFailsToStart("Timeout", options => options.Timeout = TimeSpan.FromDays(1500));
        await AssertFailsToStart("CacheDuration", options => options.CacheDuration = TimeSpan.FromSeconds(-1));
        await AssertFailsToStart("MaxEntries", options => options.MaxEntries = 0);
        await AssertFailsToStart("two-letter", options => options.BlockedCountries = ["Germany"]);
        await AssertFailsToStart("two-letter", options => options.BlockedCountries = ["ß"]);
        await AssertFailsToStart("GB", options => options.BlockedCountries = ["UK"]);
        await AssertFailsToStart("not a country", options => options.BlockedCountries = ["EU"]);
        await AssertFailsToStart("empty", options => options.AllowedCountries = []);
        await AssertFailsToStart("400 to 599", options =>
        {
            options.BlockedCountries = ["DE"];
            options.RefusalStatusCode = 200;
        });
        await AssertFailsToStart("GB", routes: web => web.MapGet("/a", () => "").BlockCountries("UK"));
        await AssertFailsToStart("empty", routes: web => web.MapGet("/a", () => "").AllowCountries());
        await AssertFailsToStart("GB", routes: web => web.MapGet("/a", [BlockCountries("UK")] () => ""));
    }

    [Fact]
    public async Task AKeyThatCannotBeSentFailsAtStartWithoutBeingQuoted()
    {
        var error = await Assert.ThrowsAnyAsync<Exception>(
            () => Start(new FakeApi(), options => options.ApiKey = "secret\nkey"));
        Assert.Contains("can't be sent", error.ToString());
        Assert.DoesNotContain("secret", error.ToString());
    }

    [Fact]
    public async Task SettingsCanComeFromConfiguration()
    {
        static void FromJson(WebApplicationBuilder builder, string json)
        {
            builder.Configuration.AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json)));
            builder.Services.Configure<IpwhoOptions>(builder.Configuration.GetSection("Ipwho"));
        }

        await using (var app = await Start(
            new FakeApi(),
            setup: builder => FromJson(builder, """{"Ipwho":{"BlockedCountries":["DE"],"RefusalStatusCode":451}}""")))
        {
            AssertRefused(await app.Get(German, "/"), 451);
        }

        var error = await Assert.ThrowsAnyAsync<Exception>(() => Start(
            new FakeApi(), setup: builder => FromJson(builder, """{"Ipwho":{"AllowedCountries":[]}}""")));
        Assert.Contains("empty", error.ToString());
    }
}
