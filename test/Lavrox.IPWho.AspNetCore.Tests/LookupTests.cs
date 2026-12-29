using System.Diagnostics;
using System.Text.Json;
using Lavrox.IPWho.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;
using static Lavrox.IPWho.AspNetCore.Tests.Support;

namespace Lavrox.IPWho.AspNetCore.Tests;

/// <summary>What a lookup finds, keeps and reports.</summary>
public class LookupTests
{
    [Fact]
    public async Task SetsCountryCurrencyTimeZoneAndFlags()
    {
        await using var app = await Start(new FakeApi());
        var reply = await app.Get(German, "/");
        var body = reply.Json;
        Assert.Equal(German, reply.Text("ip"));
        Assert.Equal("DE", reply.Text("countryCode"));
        Assert.Equal("Germany", reply.Text("country"));
        Assert.True(body.GetProperty("isEu").GetBoolean());
        Assert.Equal("EUR", reply.Text("currency"));
        Assert.Equal("Europe/Berlin", reply.Text("timeZone"));
        Assert.False(body.GetProperty("isVpn").GetBoolean());
        Assert.False(body.GetProperty("isTor").GetBoolean());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("error").ValueKind);
        var data = body.GetProperty("data");
        Assert.Equal("40211", data.GetProperty("geoLocation").GetProperty("postal_Code").GetString()); // the API's names
        Assert.False(data.GetProperty("timezone").TryGetProperty("current_time", out _));
    }

    [Fact]
    public async Task AnAddressWithNoKnownCountryGivesNullsNotInTheEu()
    {
        // The shape returned for 2606:4700:4700::1111 on 29 December 2026.
        var client = Client(Replies(200,
            """{"success":true,"data":{"currency":null,"geoLocation":{"countryCode":null,"country":null,"is_in_eu":true}}}"""));
        var info = await client.LookupAsync("2606:4700:4700::1111");
        Assert.Null(info.CountryCode);
        Assert.Null(info.IsEu);
        Assert.Null(info.Currency);
        Assert.Null(info.TimeZone);
        Assert.Null(info.IsVpn);
        Assert.Null(info.Error);
    }

    [Fact]
    public async Task SendsTheKeyInAHeaderOnly()
    {
        var api = new FakeApi();
        await Client(api).LookupAsync(German);
        var call = Assert.Single(api.Calls);
        Assert.Equal("https://api.ipwho.org/ip/91.0.0.1?get=geoLocation,timezone,currency,security", call.Uri.ToString());
        Assert.Equal("test-key", call.Headers["X-API-Key"]);
        Assert.Equal("ipwho-aspnetcore/0.1.0", call.Headers["User-Agent"]);
    }

    /// <summary>A server on this machine that stands in for api.ipwho.org, for the real handler.</summary>
    private static async Task<(WebApplication Server, IpwhoClient Client)> RealHandler(
        RequestDelegate handle, TimeSpan? timeout = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var server = builder.Build();
        server.Run(handle);
        await server.StartAsync();
        var address = server.Urls.First();
        var client = Client(options =>
        {
            options.ApiUrl = address + "/ip/";
            options.Timeout = timeout ?? TimeSpan.FromSeconds(5);
        });
        return (server, client);
    }

    [Fact]
    public async Task TheRealHandlerReadsAReplyAndSendsTheHeaders()
    {
        var seen = new List<string>();
        var (server, client) = await RealHandler(context =>
        {
            seen.Add(context.Request.Path + context.Request.QueryString.Value);
            seen.Add(context.Request.Headers["X-API-Key"].ToString());
            seen.Add(context.Request.Headers.UserAgent.ToString());
            return context.Response.WriteAsync(Germany);
        });
        await using (server)
        {
            Assert.Equal("DE", (await client.LookupAsync(German)).CountryCode);
            var expected = new List<string>
            {
                "/ip/91.0.0.1?get=geoLocation,timezone,currency,security", "test-key", "ipwho-aspnetcore/0.1.0",
            };
            Assert.Equal(expected, seen);
        }
    }

    [Fact]
    public async Task RedirectsAreNotFollowed()
    {
        var elsewhere = 0;
        var (server, client) = await RealHandler(context =>
        {
            if (context.Request.Path == "/elsewhere")
            {
                Interlocked.Increment(ref elsewhere);
            }
            else
            {
                context.Response.Redirect("/elsewhere");
            }

            return Task.CompletedTask;
        });
        await using (server)
        {
            Assert.Equal("http_302", (await client.LookupAsync(German)).Error);
            Assert.Equal(0, elsewhere);
        }
    }

    [Fact]
    public void AHandlerThatFollowsRedirectsIsRefused()
    {
        foreach (var handler in new HttpMessageHandler[]
        {
            new SocketsHttpHandler(),
            new HttpClientHandler(),
            new Wrapper(new SocketsHttpHandler()),
        })
        {
            var error = Assert.Throws<InvalidOperationException>(() => Client(handler));
            Assert.Contains("AllowAutoRedirect", error.Message);
        }

        Client(new SocketsHttpHandler { AllowAutoRedirect = false });
    }

    private sealed class Wrapper(HttpMessageHandler inner) : DelegatingHandler(inner);

    [Fact]
    public async Task TheTimeLimitCoversABodyThatStalls()
    {
        var (server, client) = await RealHandler(
            async context =>
            {
                await context.Response.WriteAsync("{");
                await context.Response.Body.FlushAsync();
                await Task.Delay(5000, context.RequestAborted);
            },
            TimeSpan.FromMilliseconds(300));
        await using (server)
        {
            var clock = Stopwatch.StartNew();
            Assert.Equal("timeout", (await client.LookupAsync(German)).Error);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3));
        }
    }

    [Fact]
    public async Task TheTimeLimitHoldsWhenTheHandlerIgnoresIt()
    {
        var never = new TaskCompletionSource<HttpResponseMessage>();
        var quiet = Client(options =>
        {
            options.BackchannelHandler = new FakeApi((_, _) => never.Task);
            options.Timeout = TimeSpan.FromMilliseconds(50);
        });
        Assert.Equal("timeout", (await quiet.LookupAsync(German)).Error);

        var blocks = Client(options =>
        {
            options.BackchannelHandler = new FakeApi((_, _) =>
            {
                Thread.Sleep(5000);
                return Task.FromResult(Json(200, Germany));
            });
            options.Timeout = TimeSpan.FromMilliseconds(50);
        });
        var clock = Stopwatch.StartNew();
        Assert.Equal("timeout", (await blocks.LookupAsync(German)).Error);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task AtMostOneHundredCallsRunAtOnce()
    {
        var never = new TaskCompletionSource<HttpResponseMessage>();
        var api = new FakeApi((_, _) => never.Task);
        var client = Client(options =>
        {
            options.BackchannelHandler = api;
            options.Timeout = TimeSpan.FromMilliseconds(300);
        });
        var results = await Task.WhenAll(Enumerable.Range(1, 150).Select(i => client.LookupAsync($"91.0.1.{i}")));
        Assert.All(results, info => Assert.Equal("timeout", info.Error));
        Assert.True(api.Calls.Count <= 100, $"{api.Calls.Count} calls");
    }

    [Fact]
    public async Task OneLookupForRepeatAndSimultaneousRequests()
    {
        var api = new FakeApi(async (_, _) =>
        {
            await Task.Delay(200);
            return Json(200, Germany);
        });
        var client = Client(api);
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => client.LookupAsync(German)));
        Assert.All(results, info => Assert.Equal("DE", info.CountryCode));
        await client.LookupAsync(German);
        Assert.Single(api.Calls);
    }

    [Fact]
    public async Task LooksAnAddressUpAgainWhenTheCacheTimeIsOver()
    {
        var api = new FakeApi();
        var client = Client(options =>
        {
            options.BackchannelHandler = api;
            options.CacheDuration = TimeSpan.FromMilliseconds(1);
        });
        await client.LookupAsync(German);
        await Task.Delay(50);
        await client.LookupAsync(German);
        Assert.Equal(2, api.Calls.Count);
    }

    [Fact]
    public async Task KeepsAtMostMaxEntriesAddresses()
    {
        var api = new FakeApi();
        var client = Client(options =>
        {
            options.BackchannelHandler = api;
            options.MaxEntries = 1;
        });
        await client.LookupAsync("91.0.0.1");
        await client.LookupAsync("91.0.0.2");
        await client.LookupAsync("91.0.0.1");
        Assert.Equal(3, api.Calls.Count);
    }

    [Fact]
    public async Task PrivateLocalAndReservedAddressesAreNotSent()
    {
        var api = new FakeApi();
        var client = Client(api);
        foreach (var ip in new[]
        {
            null, "", "10.0.0.1", "192.168.1.5", "172.31.0.1", "100.64.0.1", "127.0.0.1", "169.254.1.1", "192.0.0.1",
            "192.0.2.1", "198.18.0.1", "198.51.100.7", "203.0.113.9", "224.0.0.1", "255.255.255.255", "0.1.2.3",
            "::", "::1", "0:0:0:0:0:0:0:1", "fd00::1", "fc00::1", "fe80::1%eth0", "ff02::1", "64:ff9b::5b00:1",
            "2001:db8::1", "::ffff:127.0.0.1", "::ffff:a00:1", "garbage", "localhost", "example.com", "1", "1.2.3",
            "0x5b.0.0.1", "091.0.0.1", "1.2.3.4.5", "256.1.1.1", ":::", "1::2::3", "91.0.0.1/24", "91.0.0.1?x=1",
            "91.0.0.1\n.1", "2a02:8100::g",
        })
        {
            var info = await client.LookupAsync(ip);
            Assert.True(info.Error == "no_public_ip", ip);
            Assert.Null(info.Ip);
        }

        Assert.Empty(api.Calls);
    }

    [Fact]
    public async Task CleansPortsAndReadsIpv4WrittenAsIpv6InAnySpelling()
    {
        var api = new FakeApi();
        var client = Client(api);
        (string Sent, string Ip)[] cases =
        [
            ("91.0.0.1:5555", "91.0.0.1"),
            ("::ffff:91.0.0.2", "91.0.0.2"),
            ("::ffff:5b00:3", "91.0.0.3"),
            ("::FFFF:5B00:0004", "91.0.0.4"),
            ("0:0:0:0:0:ffff:5b00:5", "91.0.0.5"),
            ("0000:0000:0000:0000:0000:ffff:91.0.0.6", "91.0.0.6"),
            ("[::ffff:91.0.0.7]:443", "91.0.0.7"),
            ("[2a02:8100::1]:443", "2a02:8100::1"),
            ("2a02:8101::1%eth0", "2a02:8101::1"),
        ];
        foreach (var (sent, ip) in cases)
        {
            Assert.Equal(ip, (await client.LookupAsync(sent)).Ip);
        }

        Assert.Equal(cases.Length, api.Calls.Count); // one each: they are different visitors
    }

    [Fact]
    public async Task Ipv6AddressesInOneSlash64ShareALookupEachKeepingItsOwnIp()
    {
        var api = new FakeApi();
        var client = Client(api);
        Assert.Equal("2a02:8100:1:2::1", (await client.LookupAsync("2a02:8100:1:2::1")).Ip);
        var second = await client.LookupAsync("2a02:8100:0001:0002:ffff:ffff:ffff:ffff");
        Assert.Equal("2a02:8100:0001:0002:ffff:ffff:ffff:ffff", second.Ip);
        Assert.Equal("DE", second.CountryCode);
        Assert.Single(api.Calls);
        await client.LookupAsync("2a02:8100:1:3::1");
        await client.LookupAsync("2a02:8100::1");
        Assert.Equal(3, api.Calls.Count);
    }

    [Theory]
    [InlineData("not_found", 404, """{"success":false,"message":"Reserved range/Invalid IP address"}""")]
    [InlineData("invalid_api_key", 401, """{"error":"invalid_api_key"}""")]
    [InlineData("missing_entitlement", 403, """{"error":"missing_entitlement"}""")]
    [InlineData("rate_limit_exceeded", 429, """{"error":"rate_limit_exceeded"}""")]
    [InlineData("runtime_unavailable", 503, """{"error":"runtime_unavailable"}""")]
    [InlineData("http_500", 500, """{"success":false,"message":"lookup error"}""")]
    [InlineData("http_302", 302, "")]
    [InlineData("http_404", 404, "<html>not found</html>")]
    [InlineData("bad_response", 200, "<html>")]
    [InlineData("bad_response", 200, "null")]
    [InlineData("bad_response", 200, """{"success":true,"data":[]}""")]
    [InlineData("bad_response", 200, """{"success":true,"success":true}""")]
    public async Task FailuresNeverFailTheRequestAndSayWhy(string code, int status, string body)
    {
        await using var app = await Start(Replies(status, body));
        var reply = await app.Get(German, "/");
        Assert.Equal(200, reply.Status);
        Assert.Equal(code, reply.Text("error"));
        Assert.Null(reply.Text("countryCode"));
        Assert.Equal(JsonValueKind.Null, reply.Json.GetProperty("data").ValueKind);
        Assert.Equal(German, reply.Text("ip"));
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(429)]
    public async Task AfterARefusalItStopsCallingForAWhile(int status)
    {
        var api = Replies(status, """{"error":"rate_limit_exceeded"}""");
        var client = Client(api);
        await client.LookupAsync("91.0.0.1");
        Assert.Equal("rate_limit_exceeded", (await client.LookupAsync("91.0.0.2")).Error);
        Assert.Single(api.Calls);
    }

    [Fact]
    public async Task AfterABurstLimitItCallsAgainAboutASecondLater()
    {
        var client = Client(new FakeApi((_, n) => Task.FromResult(
            n == 1 ? Json(429, """{"error":"burst_limit_exceeded"}""") : Json(200, Germany))));
        await client.LookupAsync(German);
        await Task.Delay(1200);
        Assert.Equal("DE", (await client.LookupAsync(German)).CountryCode);
    }

    [Fact]
    public async Task ALateBurstRefusalDoesNotCutALongerPauseShort()
    {
        var burst = new TaskCompletionSource<HttpResponseMessage>();
        var daily = new TaskCompletionSource<HttpResponseMessage>();
        var api = new FakeApi((request, _) =>
            request.RequestUri!.AbsolutePath.EndsWith("91.0.0.2", StringComparison.Ordinal) ? burst.Task : daily.Task);
        var client = Client(options =>
        {
            options.BackchannelHandler = api;
            options.Timeout = TimeSpan.FromSeconds(10);
        });
        var first = client.LookupAsync("91.0.0.1");
        var second = client.LookupAsync("91.0.0.2");
        for (var i = 0; i < 500 && api.Calls.Count < 2; i++)
        {
            await Task.Delay(10);
        }

        Assert.Equal(2, api.Calls.Count);
        daily.SetResult(Json(429, """{"error":"rate_limit_exceeded"}"""));
        await first;
        burst.SetResult(Json(429, """{"error":"burst_limit_exceeded"}"""));
        await second;
        await Task.Delay(1200);
        Assert.Equal("rate_limit_exceeded", (await client.LookupAsync("91.0.0.3")).Error);
        Assert.Equal(2, api.Calls.Count);
    }

    [Theory]
    [InlineData(500)]
    [InlineData(429)]
    public async Task AKnownCountryIsKeptWhenALaterLookupFailsOrIsRefused(int status)
    {
        var client = Client(options =>
        {
            options.BackchannelHandler = new FakeApi((_, n) => Task.FromResult(
                n == 1 ? Json(200, Germany) : Json(status, """{"error":"rate_limit_exceeded"}""")));
            options.CacheDuration = TimeSpan.FromMilliseconds(1);
        });
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal("DE", (await client.LookupAsync(German)).CountryCode);
            await Task.Delay(50);
        }
    }

    [Fact]
    public async Task ErrorsReportedNeverContainTheKey()
    {
        var throwsAtOnce = new FakeApi((request, _) =>
            throw new InvalidOperationException("bad header: " + request.Headers));
        var failsLater = new FakeApi((request, _) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException("bad header: " + request.Headers)));
        foreach (var api in new[] { throwsAtOnce, failsLater })
        {
            var errors = new List<IpwhoError>();
            var client = Client(
                options =>
                {
                    options.ApiKey = "secret-key-123";
                    options.BackchannelHandler = api;
                },
                errors);
            await client.LookupAsync(German);
            await Until(() =>
            {
                lock (errors)
                {
                    return errors.Count > 0;
                }
            });
            var error = Assert.Single(errors);
            Assert.Equal("network_error", error.Code);
            Assert.DoesNotContain("secret-key-123", error.ToString());
        }
    }

    [Fact]
    public async Task ASlowErrorHandlerDoesNotHoldWaitingRequests()
    {
        var release = new ManualResetEventSlim();
        var client = Client(options =>
        {
            options.BackchannelHandler = Replies(500, "{}");
            options.OnError = _ =>
            {
                release.Wait(TimeSpan.FromSeconds(20));
                return Task.CompletedTask;
            };
        });
        var clock = Stopwatch.StartNew();
        var results = await Task.WhenAll(client.LookupAsync(German), client.LookupAsync(German));
        release.Set();
        Assert.All(results, info => Assert.Equal("http_500", info.Error));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"waited {clock.Elapsed}");
    }

    [Fact]
    public async Task AnErrorHandlerThatFailsDoesNotFailTheRequest()
    {
        Func<IpwhoError, Task>[] handlers =
        [
            _ => throw new InvalidOperationException("logger down"),
            async _ =>
            {
                await Task.Yield();
                throw new InvalidOperationException("logger down");
            },
            async _ => await Task.FromException(new InvalidOperationException("logger down")),
            _ => null!,
        ];
        foreach (var handler in handlers)
        {
            await using var app = await Start(Replies(500, "{}"), options => options.OnError = handler);
            var reply = await app.Get(German, "/");
            Assert.Equal(200, reply.Status);
            Assert.Equal("http_500", reply.Text("error"));
        }
    }
}
