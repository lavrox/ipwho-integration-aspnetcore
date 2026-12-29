# Contributing to Lavrox.IPWho.AspNetCore

Notes for maintainers. To use the package, see the [README](README.md).

## Development

The .NET 10 and .NET 11 SDKs.

```bash
dotnet test test/Lavrox.IPWho.AspNetCore.Tests   # real apps on Kestrel against a stand-in API
bash scripts/check-package.sh                    # packs it, installs it into a new app and runs the example
```

CI (`.github/workflows/ci.yml`) runs the tests on ASP.NET Core 10 and 11 (built with the newest SDK), and the package check with the .NET 10 SDK. It has no API key and makes no calls to api.ipwho.org.

`test/Lavrox.IPWho.AspNetCore.Tests/reply-91.0.0.1.json` is a reply captured from the live API.

## The example

```bash
IPWHO_API_KEY=your-key dotnet run --project example
curl -H 'X-Forwarded-For: 91.0.0.1' http://localhost:5000/
```

The header stands in for a visitor's address because a proxy on the same machine is trusted by default. See "Behind a proxy" in the README.

## Publishing to NuGet

Once: an account on [nuget.org](https://www.nuget.org) for Lavrox, and either an API key limited to `Lavrox.*` or Trusted Publishing from this repository. Consider reserving the `Lavrox.` ID prefix.

For each release, from a fresh clone of `main`:

```bash
dotnet pack src/Lavrox.IPWho.AspNetCore -c Release -o out
dotnet nuget push out/Lavrox.IPWho.AspNetCore.0.1.0.nupkg --source https://api.nuget.org/v3/index.json --api-key "$NUGET_API_KEY"
```

Before the first release, replace the "It is not on NuGet yet" paragraph and its commands in the README with `dotnet add package Lavrox.IPWho.AspNetCore`.

The version is in the library's `.csproj`; one test expects it in the `User-Agent` header.

## Layout

`src/Lavrox.IPWho.AspNetCore/` (`IpwhoClient` does the lookups and caching, `IpwhoMiddleware` runs them on each request, `CountryRule` decides refusals, `IpwhoRouting` puts rules on endpoints) · `test/` · `example/` · `scripts/check-package.sh`.
