// One real lookup with the package's client and its own HTTP handler.
using Lavrox.IPWho.AspNetCore;

if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("IPWHO_API_KEY")))
{
    Console.WriteLine("LIVE FAIL IPWHO_API_KEY is empty");
    return 1;
}

try
{
    var builder = WebApplication.CreateBuilder(args);
    // The key is read from IPWHO_API_KEY. More time than a web request gets.
    builder.Services.AddIpwho(options =>
    {
        options.Timeout = TimeSpan.FromSeconds(10);
        options.OnError = _ => Task.CompletedTask;
    });
    await using var app = builder.Build();

    var info = await app.Services.GetRequiredService<IpwhoClient>().LookupAsync("91.0.0.1");

    var code = info.CountryCode;
    if (info.Error is not null
        || code is not { Length: 2 }
        || !code.All(char.IsAsciiLetterUpper)
        || info.Currency is null
        || info.TimeZone is null)
    {
        Console.WriteLine($"LIVE FAIL error={info.Error ?? "incomplete_answer"}");
        return 1;
    }

    Console.WriteLine($"LIVE OK country={code} currency={info.Currency} timezone={info.TimeZone}");
    return 0;
}
catch (Exception exception)
{
    Console.WriteLine($"LIVE FAIL {exception.GetType().Name}");
    return 1;
}
