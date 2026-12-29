using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Lavrox.IPWho.AspNetCore;

/// <summary>
/// Looks up addresses on the IPWho.org IP geolocation API and keeps the answers. It is safe to
/// use from many threads, and a lookup never throws. <c>AddIpwho</c> registers one.
/// </summary>
public sealed class IpwhoClient : IDisposable
{
    private const string Fields = "geoLocation,timezone,currency,security";

    // The most calls running at once, so a name server that hangs can't pile them up.
    private const int MaxInFlight = 100;

    private static readonly string Version = typeof(IpwhoClient).Assembly.GetName().Version!.ToString(3);

    private readonly SemaphoreSlim _slots = new(MaxInFlight);
    private readonly object _lock = new();
    private readonly Dictionary<string, LinkedListNode<Entry>> _cache = new();
    private readonly LinkedList<Entry> _order = new();

    private readonly Action<HttpRequestMessage> _sign;
    private readonly HttpClient _http;
    private readonly string _apiUrl;
    private readonly TimeSpan _timeout;
    private readonly long _cacheMilliseconds;
    private readonly int _maxEntries;
    private readonly Func<IpwhoError, Task> _onError;

    private long _pausedUntil;
    private string? _pausedCode; // null until the API has refused a call
    private int _warnedNoPublicIp;

    internal IpwhoClient(IpwhoOptions options, string? apiKey, ILogger<IpwhoClient> logger)
    {
        var key = apiKey?.Trim() ?? string.Empty;
        if (key.Length == 0)
        {
            throw new InvalidOperationException(
                "ipwho: set IPWHO_API_KEY or IpwhoOptions.ApiKey. Free key: https://www.ipwho.org/free-plan");
        }

        // Checked here, so no later exception can quote the key.
        if (!key.All(c => c > ' ' && c < 0x7f))
        {
            throw new InvalidOperationException(
                "ipwho: the API key has a space, a line break or another character that can't be sent");
        }

        Require(options.Timeout, "Timeout", TimeSpan.FromMilliseconds(1), TimeSpan.FromHours(1));
        Require(options.CacheDuration, "CacheDuration", TimeSpan.Zero, TimeSpan.FromDays(3650));
        if (options.MaxEntries < 1)
        {
            throw new InvalidOperationException("ipwho: MaxEntries must be at least 1");
        }

        _sign = request =>
        {
            // The key goes in a header, never in the URL.
            request.Headers.TryAddWithoutValidation("X-API-Key", key);
            request.Headers.TryAddWithoutValidation("User-Agent", "ipwho-aspnetcore/" + Version);
        };
        _http = CreateHttpClient(options);
        _apiUrl = options.ApiUrl;
        _timeout = options.Timeout;
        _cacheMilliseconds = (long)options.CacheDuration.TotalMilliseconds;
        _maxEntries = options.MaxEntries;
        _onError = options.OnError ?? (error =>
        {
            logger.LogWarning("{Message}", error.Message);
            return Task.CompletedTask;
        });
    }

    private static HttpClient CreateHttpClient(IpwhoOptions options)
    {
        var handler = options.BackchannelHandler;
        for (var inner = handler; inner is not null; inner = (inner as DelegatingHandler)?.InnerHandler)
        {
            if (inner is SocketsHttpHandler { AllowAutoRedirect: true } or HttpClientHandler { AllowAutoRedirect: true })
            {
                throw new InvalidOperationException(
                    "ipwho: BackchannelHandler must have AllowAutoRedirect = false, so the API key can't be sent anywhere else");
            }
        }

        var own = handler is null;
        handler ??= new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ConnectTimeout = options.Timeout,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        return new HttpClient(handler, disposeHandler: own)
        {
            Timeout = System.Threading.Timeout.InfiniteTimeSpan, // each call has its own limit
            MaxResponseContentBufferSize = 1 << 20,
        };
    }

    private static void Require(TimeSpan value, string name, TimeSpan least, TimeSpan most)
    {
        if (value < least || value > most)
        {
            throw new InvalidOperationException($"ipwho: {name} must be from {least} to {most}");
        }
    }

    /// <summary>
    /// What is known about one address, from the cache or from the API. A port, brackets or a
    /// zone ID are removed first. Private and reserved addresses are not sent.
    /// </summary>
    /// <param name="address">An IP address.</param>
    /// <returns>The answer. Its <c>Error</c> says why when there is none.</returns>
    public async Task<IpwhoInfo> LookupAsync(string? address)
    {
        if (IpAddresses.Read(address) is not { } ip)
        {
            return IpwhoInfo.Unanswered(null, "no_public_ip");
        }

        var found = await FindAsync(ip).ConfigureAwait(false);
        // Addresses in one IPv6 block share an answer, so put this one on it.
        return found with { Ip = ip.Text };
    }

    private Task<IpwhoInfo> FindAsync(IpAddresses.Public ip)
    {
        Entry entry;
        TaskCompletionSource<IpwhoInfo> pending;
        lock (_lock)
        {
            var now = Environment.TickCount64;
            var cached = _cache.TryGetValue(ip.CacheKey, out var node);
            // Requests that arrive together share one lookup.
            if (cached && node!.Value.Pending is { } running)
            {
                return running;
            }

            if (cached && node!.Value.ExpiresAt > now)
            {
                return Task.FromResult(node.Value.Result!);
            }

            if (_pausedCode is not null && _pausedUntil > now)
            {
                // The last real answer is used when a new lookup can't be made.
                return Task.FromResult((cached ? node!.Value.Known : null) ?? IpwhoInfo.Unanswered(null, _pausedCode));
            }

            if (cached)
            {
                _order.Remove(node!);
                entry = node!.Value;
            }
            else
            {
                entry = new Entry(ip.CacheKey);
                node = new LinkedListNode<Entry>(entry);
                _cache[ip.CacheKey] = node;
            }

            _order.AddLast(node!);
            if (_cache.Count > _maxEntries)
            {
                _cache.Remove(_order.First!.Value.Key);
                _order.RemoveFirst();
            }

            pending = new TaskCompletionSource<IpwhoInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
            entry.Pending = pending.Task;
        }

        // Not tied to the request: others may be waiting for the same answer.
        _ = RefreshAsync(entry, pending, ip.Text);
        return pending.Task;
    }

    private async Task RefreshAsync(Entry entry, TaskCompletionSource<IpwhoInfo> pending, string ip)
    {
        var outcome = Failed("network_error", 60_000, null);
        try
        {
            outcome = await FetchAsync(ip).ConfigureAwait(false);
        }
        finally
        {
            IpwhoInfo result;
            lock (_lock)
            {
                if (outcome.Answered)
                {
                    entry.Known = outcome.Result;
                }

                // A failure doesn't turn a known country into an unknown one.
                result = entry.Known ?? outcome.Result;
                entry.Result = result;
                entry.ExpiresAt = Environment.TickCount64 + outcome.KeepMilliseconds; // 0: ask again next time
                entry.Pending = null;
            }

            // Waiting requests go on first: a slow error handler must not hold them.
            pending.SetResult(result);
            if (outcome.Error is { } error)
            {
                _ = Task.Run(() => Report(error));
            }
        }
    }

    internal void Report(IpwhoError error)
    {
        try
        {
            // Not awaited. Reading Exception keeps a failed task from going unobserved.
            _onError(error)?.ContinueWith(
                task => _ = task.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default);
        }
        catch (Exception)
        {
            // A broken error handler must not break the request.
        }
    }

    internal bool FirstNoPublicIpWarning() => Interlocked.Exchange(ref _warnedNoPublicIp, 1) == 0;

    private async Task<Outcome> FetchAsync(string ip)
    {
        try
        {
            var reply = await CallAsync(new Uri($"{_apiUrl}{ip}?get={Fields}")).ConfigureAwait(false);
            return reply is null
                ? Failed("timeout", 0, null) // every slot was busy
                : Read(reply.Value.Status, reply.Value.Body);
        }
        // The exceptions are not passed on: they could carry request details.
        catch (Exception exception)
        {
            var code = exception is OperationCanceledException or TimeoutException ? "timeout" : "network_error";
            return Failed(code, 60_000, null);
        }
    }

    /// <summary>One call with a time limit that holds even if the handler ignores it. Null: no free slot.</summary>
    private async Task<(int Status, string Body)?> CallAsync(Uri uri)
    {
        var started = Environment.TickCount64;
        if (!await _slots.WaitAsync(_timeout).ConfigureAwait(false))
        {
            return null;
        }

        var left = TimeSpan.FromMilliseconds(Math.Max(0, _timeout.TotalMilliseconds - (Environment.TickCount64 - started)));
        var cancel = new CancellationTokenSource(left);
        // On its own thread-pool task, so a handler that blocks can't hold the request.
        var call = Task.Run(() => SendAsync(uri, cancel.Token));
        // The slot is held until the call itself is over, not just until we stop waiting.
        _ = call.ContinueWith(
            task =>
            {
                _ = task.Exception;
                cancel.Dispose();
                _slots.Release();
            },
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default);
        return await call.WaitAsync(left).ConfigureAwait(false);
    }

    private async Task<(int Status, string Body)> SendAsync(Uri uri, CancellationToken cancel)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        _sign(request);
        using var response = await _http.SendAsync(request, cancel).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancel).ConfigureAwait(false);
        return ((int)response.StatusCode, body);
    }

    private Outcome Read(int status, string text)
    {
        var body = Parse(text);
        var success = body?["success"] is JsonValue flag && flag.TryGetValue(out bool value) ? value : (bool?)null;
        if (status == 200 && success == true && body!["data"] is JsonObject data)
        {
            return new Outcome(Answer(data), _cacheMilliseconds, true, null);
        }

        // Only the API's own "no such address" reply counts. Any other 404 (a proxy or
        // routing fault) is a failure that is tried again.
        if (status == 404 && success == false)
        {
            return new Outcome(IpwhoInfo.Unanswered(null, "not_found"), _cacheMilliseconds, true, null);
        }

        var code = Text(body?["error"]) ?? (status == 200 ? "bad_response" : $"http_{status}");
        if (status is 401 or 403 or 429)
        {
            Pause(code);
            return Failed(code, 0, status);
        }

        return Failed(code, 60_000, status);
    }

    private static JsonObject? Parse(string text)
    {
        try
        {
            var body = JsonNode.Parse(text) as JsonObject;
            // A repeated key only shows when the object is first read.
            _ = body?.Count;
            return body;
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException)
        {
            return null;
        }
    }

    private static IpwhoInfo Answer(JsonObject data)
    {
        var geo = data["geoLocation"] as JsonObject;
        var zone = data["timezone"] as JsonObject;
        var security = data["security"] as JsonObject;
        // current_time is the time of the lookup; kept in a cache it would be wrong.
        zone?.Remove("current_time");
        var countryCode = Text(geo?["countryCode"]);
        return new IpwhoInfo(
            Ip: null,
            CountryCode: countryCode,
            Country: Text(geo?["country"]),
            // With no country the API can still say is_in_eu: true, so it is not trusted.
            IsEu: countryCode is null ? null : Flag(geo?["is_in_eu"]),
            Currency: Text((data["currency"] as JsonObject)?["code"]),
            TimeZone: Text(zone?["time_zone"]),
            IsVpn: Flag(security?["isVpn"]),
            IsTor: Flag(security?["isTor"]),
            Data: JsonSerializer.SerializeToElement<JsonNode>(data),
            Error: null);
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue(out string? text) && text.Length > 0 ? text : null;

    private static bool? Flag(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue(out bool flag) ? flag : null;

    private void Pause(string code)
    {
        var wait = code == "burst_limit_exceeded" ? 1_000 : 60_000;
        lock (_lock)
        {
            var until = Environment.TickCount64 + wait;
            // A short pause arriving late must not cut a longer one.
            if (_pausedCode is null || until > _pausedUntil)
            {
                _pausedUntil = until;
                _pausedCode = code;
            }
        }
    }

    private static Outcome Failed(string code, long keepMilliseconds, int? status)
    {
        var message = $"ipwho: lookup failed ({code}{(status is null ? string.Empty : $", HTTP {status}")})";
        return new Outcome(IpwhoInfo.Unanswered(null, code), keepMilliseconds, false, new IpwhoError(code, status, message));
    }

    /// <inheritdoc />
    public void Dispose() => _http.Dispose();

    private sealed class Entry(string key)
    {
        public string Key { get; } = key;

        public IpwhoInfo? Result { get; set; }

        public IpwhoInfo? Known { get; set; } // the last real answer

        public long ExpiresAt { get; set; }

        public Task<IpwhoInfo>? Pending { get; set; } // set while a lookup is running
    }

    private sealed record Outcome(IpwhoInfo Result, long KeepMilliseconds, bool Answered, IpwhoError? Error);
}
