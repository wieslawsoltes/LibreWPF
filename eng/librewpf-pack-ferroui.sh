#!/usr/bin/env bash
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
dotnet="${DOTNET_CMD:-${repo_root}/.dotnet/dotnet}"
if [[ ! -x "${dotnet}" ]]; then
  dotnet="dotnet"
fi

configuration="${LIBREWPF_CONFIGURATION:-Release}"
package_version="${LIBREWPF_PACKAGE_VERSION:-0.1.0-preview.74}"
package_output="${LIBREWPF_PACKAGE_OUTPUT:-${repo_root}/artifacts/packages/${configuration}}"

mkdir -p "${package_output}"

echo "Packing LibreWPF.Hosting ${package_version}..."
"${dotnet}" pack "${repo_root}/src/LibreWPF.Hosting/LibreWPF.Hosting.csproj" \
  --configuration "${configuration}" \
  --output "${package_output}" \
  --verbosity minimal \
  -p:Version="${package_version}" \
  -p:PackageVersion="${package_version}" \
  "$@"

echo "Packing LibreWPF.FerroUI ${package_version}..."
"${dotnet}" pack "${repo_root}/src/LibreWPF.FerroUI/LibreWPF.FerroUI.csproj" \
  --configuration "${configuration}" \
  --output "${package_output}" \
  --verbosity minimal \
  -p:Version="${package_version}" \
  -p:PackageVersion="${package_version}" \
  "$@"

echo "Packing LibreWPF.Sdk.WebAssembly ${package_version}..."
"${dotnet}" pack "${repo_root}/packaging/LibreWPF.Sdk.WebAssembly/LibreWPF.Sdk.WebAssembly.csproj" \
  --configuration "${configuration}" \
  --output "${package_output}" \
  --verbosity minimal \
  -p:Version="${package_version}" \
  -p:PackageVersion="${package_version}" \
  "$@"

echo "Packed LibreWPF.Hosting, LibreWPF.FerroUI, and LibreWPF.Sdk.WebAssembly into ${package_output}."
