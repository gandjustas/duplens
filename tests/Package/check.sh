#!/usr/bin/env bash
# Installs the packed tool as a local one and tries it on a copy of SampleCorp with every settings file of examples/.
# bash tests/Package/check.sh <folder with the package>
set -euo pipefail

packages=$(cd "$1" && pwd)
package=("$packages"/DupLens.*.nupkg)
if [ "${#package[@]}" -ne 1 ] || [ ! -f "${package[0]}" ]; then
  echo "One package is expected in $packages, found: ${package[*]}"
  exit 1
fi
version=$(basename "${package[0]}" .nupkg)
version=${version#DupLens.}
root=$(cd "$(dirname "$0")/../.." && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
# An earlier package of the same version must not be used, so the folders of NuGet and of the .NET CLI are new.
export NUGET_PACKAGES="$work/packages" DOTNET_CLI_HOME="$work/home" DOTNET_NOLOGO=1 DOTNET_CLI_TELEMETRY_OPTOUT=1

cp -r "$root/tests/corpus/SampleCorp" "$work/app"
cd "$work/app"
find . -type d \( -name bin -o -name obj -o -name .duplens \) -prune -exec rm -rf {} +
# In the repository this setting comes from its Directory.Build.props.
echo '<Project><PropertyGroup><ImplicitUsings>enable</ImplicitUsings></PropertyGroup></Project>' > Directory.Build.props

expect() {
  local expected=$1 code=0
  shift
  echo "> duplens $*"
  dotnet duplens "$@" > "$work/output.txt" 2>&1 || code=$?
  if [ "$code" -ne "$expected" ]; then
    cat "$work/output.txt"
    echo "Expected exit code $expected, got $code"
    exit 1
  fi
}

dotnet new tool-manifest > /dev/null
dotnet tool install DupLens --version "$version" --source "$packages"
dotnet restore SampleCorp.slnx

expect 0 --version
grep -F "$version" "$work/output.txt"
expect 0 --lang ru
grep -q "Находит дублирование" "$work/output.txt" # the Russian resources are in the package

for example in "$root"/examples/duplens*.json; do
  echo "== $(basename "$example")"
  rm -rf .duplens duplens.baseline.json
  cp "$example" duplens.json
  expect 0 config
  expect 0 .
  for report in txt html json; do test -s ".duplens/report/duplens-report.$report"; done
  expect 1 ci # SampleCorp has exact copies
  expect 0 ci baseline
  expect 0 ci
done
echo "The package works."
