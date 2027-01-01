#!/usr/bin/env bash
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
dotnet="${DOTNET_CMD:-${repo_root}/.dotnet/dotnet}"
if [[ ! -x "${dotnet}" ]]; then
  dotnet="dotnet"
fi

configuration="${LIBREWPF_CONFIGURATION:-Release}"
package_version="${LIBREWPF_PACKAGE_VERSION:-0.1.0-preview.81}"
progpu_package_version="${LIBREWPF_PROGPU_PACKAGE_VERSION:-0.1.0-preview.79}"
package_output="${LIBREWPF_PACKAGE_OUTPUT:-${repo_root}/artifacts/packages/${configuration}}"

mkdir -p "${package_output}"

echo "Packing LibreWPF.Interop ${progpu_package_version}..."
"${dotnet}" pack "${repo_root}/src/ProGPU.Wpf.Interop/ProGPU.Wpf.Interop.csproj" \
  --configuration "${configuration}" \
  --output "${package_output}" \
  --verbosity minimal \
  -p:Version="${progpu_package_version}" \
  -p:PackageVersion="${progpu_package_version}" \
  "$@"

echo "Packing LibreWPF.Hosting ${package_version} (ProGPU/Interop ${progpu_package_version})..."
"${dotnet}" pack "${repo_root}/src/LibreWPF.Hosting/LibreWPF.Hosting.csproj" \
  --configuration "${configuration}" \
  --output "${package_output}" \
  --verbosity minimal \
  -p:Version="${package_version}" \
  -p:PackageVersion="${package_version}" \
  -p:ProGpuPackageVersion="${progpu_package_version}" \
  -p:ProGpuRuntimePackageVersion="${progpu_package_version}" \
  -p:RestoreAdditionalProjectSources="${package_output}" \
  "$@"

echo "Packing LibreWPF.FerroUI ${package_version} (ProGPU/Interop ${progpu_package_version})..."
"${dotnet}" pack "${repo_root}/src/LibreWPF.FerroUI/LibreWPF.FerroUI.csproj" \
  --configuration "${configuration}" \
  --output "${package_output}" \
  --verbosity minimal \
  -p:Version="${package_version}" \
  -p:PackageVersion="${package_version}" \
  -p:ProGpuPackageVersion="${progpu_package_version}" \
  -p:ProGpuRuntimePackageVersion="${progpu_package_version}" \
  -p:RestoreAdditionalProjectSources="${package_output}" \
  "$@"

echo "Packing LibreWPF.Sdk.WebAssembly ${package_version} (ProGPU ${progpu_package_version})..."
"${dotnet}" pack "${repo_root}/packaging/LibreWPF.Sdk.WebAssembly/LibreWPF.Sdk.WebAssembly.csproj" \
  --configuration "${configuration}" \
  --output "${package_output}" \
  --verbosity minimal \
  -p:Version="${package_version}" \
  -p:PackageVersion="${package_version}" \
  -p:ProGpuPackageVersion="${progpu_package_version}" \
  -p:RestoreAdditionalProjectSources="${package_output}" \
  "$@"

echo "Packed LibreWPF.Interop, LibreWPF.Hosting, LibreWPF.FerroUI, and LibreWPF.Sdk.WebAssembly into ${package_output}."
