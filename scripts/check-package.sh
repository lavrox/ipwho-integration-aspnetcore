#!/usr/bin/env bash
# Packs the library, installs it into a new web app from a local folder, as a user would,
# and runs the example. No public address is sent, so the API is never called.
set -euo pipefail

root=$(cd "$(dirname "$0")/.." && pwd)
work=$(mktemp -d)
pid=
cleanup() {
  if [ -n "$pid" ]; then kill "$pid" 2>/dev/null || true; fi
  rm -rf "$work"
}
trap cleanup EXIT

# CHECK_SDK=10.0 uses the .NET 10 SDK even where a newer one is installed, as for most users.
if [ -n "${CHECK_SDK:-}" ]; then
  printf '{"sdk":{"version":"%s.100","rollForward":"latestFeature"}}\n' "$CHECK_SDK" >"$work/global.json"
fi
cd "$work"
echo "SDK $(dotnet --version)"

dotnet pack "$root/src/Lavrox.IPWho.AspNetCore" -c Release -o "$work/feed"
package=$(ls "$work"/feed/Lavrox.IPWho.AspNetCore.*.nupkg)
version=$(basename "$package" .nupkg)
version=${version#Lavrox.IPWho.AspNetCore.}

contents=$(unzip -Z1 "$package")
for file in README.md lib/net10.0/Lavrox.IPWho.AspNetCore.dll lib/net10.0/Lavrox.IPWho.AspNetCore.xml; do
  grep -qx "$file" <<<"$contents" || { echo "missing from the package: $file"; exit 1; }
done
unzip -p "$package" Lavrox.IPWho.AspNetCore.nuspec

export NUGET_PACKAGES="$work/packages"
mkdir "$work/app"
cp "$root/example/Program.cs" "$work/app/"
cat > "$work/app/App.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk.Web">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
</Project>
XML

# The README's install until the first release: a clone beside the app, referenced as a project.
clone="$work/ipwho-integration-aspnetcore"
mkdir -p "$clone/src/Lavrox.IPWho.AspNetCore" "$work/beside"
cp "$root/README.md" "$clone/"
cp "$root"/src/Lavrox.IPWho.AspNetCore/*.cs "$root"/src/Lavrox.IPWho.AspNetCore/*.csproj "$clone/src/Lavrox.IPWho.AspNetCore/"
cp "$work/app/App.csproj" "$work/app/Program.cs" "$work/beside/"
cd "$work/beside"
dotnet add App.csproj reference ../ipwho-integration-aspnetcore/src/Lavrox.IPWho.AspNetCore/Lavrox.IPWho.AspNetCore.csproj
dotnet build -c Release

cd "$work/app"
dotnet add App.csproj package Lavrox.IPWho.AspNetCore --version "$version" --source "$work/feed"
dotnet build -c Release

# Without a key the app must not start.
if env -u IPWHO_API_KEY timeout 60 dotnet bin/Release/net10.0/App.dll --urls http://127.0.0.1:5081 >no-key.log 2>&1; then
  echo "started without a key"; exit 1
fi
grep -q "set IPWHO_API_KEY" no-key.log || { cat no-key.log; exit 1; }

IPWHO_API_KEY=not-a-real-key dotnet bin/Release/net10.0/App.dll --urls http://127.0.0.1:5080 >app.log 2>&1 &
pid=$!
home=$(curl -sS --fail --retry 30 --retry-delay 1 --retry-connrefused http://127.0.0.1:5080/) || { cat app.log; exit 1; }
echo "$home"
grep -q '"error":"no_public_ip"' <<<"$home" || { echo "unexpected reply"; cat app.log; exit 1; }
shop=$(curl -sS --fail -H 'X-Forwarded-For: 10.1.2.3' http://127.0.0.1:5080/shop)
[ "$shop" = "Shop open" ] || { echo "unexpected reply: $shop"; cat app.log; exit 1; }
echo "package check passed"
