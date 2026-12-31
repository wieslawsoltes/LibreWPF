#!/usr/bin/env bash
set -euo pipefail

# Package production is also needed during implementation, before application
# qualification. Keep this opt-in on the command line: CI's no-argument contract
# must never inherit a validation bypass from environment/deployment state.
build_packages_only=0
if (( $# > 1 )); then
  echo "Usage: $0 [--build-packages-only]" >&2
  exit 2
fi
case "${1:-}" in
  "") ;;
  --build-packages-only) build_packages_only=1 ;;
  *)
    echo "Usage: $0 [--build-packages-only]" >&2
    exit 2
    ;;
esac

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
export ProGpuSourceRoot="${repo_root}/external/ProGPU/"
export LibreWpfSourceRoot="${repo_root}/"
export LibreWinFormsSourceRoot="${repo_root}/external/LibreWinForms/"
python3 "${ProGpuSourceRoot}eng/progpu-prepare-framework-sources.py"
source "${repo_root}/eng/progpu-preview-package-list.sh"
dotnet="${repo_root}/.dotnet/dotnet"
if [[ ! -x "${dotnet}" ]]; then
  dotnet="dotnet"
fi

if [[ "${dotnet}" == "${repo_root}/.dotnet/dotnet" ]]; then
  export DOTNET_ROOT="${DOTNET_ROOT:-${repo_root}/.dotnet}"
fi

export DOTNET_ROLL_FORWARD="${DOTNET_ROLL_FORWARD:-Major}"
export DOTNET_ROLL_FORWARD_TO_PRERELEASE="${DOTNET_ROLL_FORWARD_TO_PRERELEASE:-1}"

# Packing and byte-for-byte auditing must consume the same Windows payload.
if [[ -n "${LibreWpfWindowsManagedPayloadDir:-}" && -n "${LIBREWPF_WINDOWS_MANAGED_PAYLOAD_DIR:-}" && "${LibreWpfWindowsManagedPayloadDir}" != "${LIBREWPF_WINDOWS_MANAGED_PAYLOAD_DIR}" ]]; then
  echo "Conflicting Windows managed payload directories were supplied." >&2
  exit 2
fi
export LibreWpfWindowsManagedPayloadDir="${LibreWpfWindowsManagedPayloadDir:-${LIBREWPF_WINDOWS_MANAGED_PAYLOAD_DIR:-${repo_root}/artifacts/windows-managed-runtime}}"
export LIBREWPF_WINDOWS_MANAGED_PAYLOAD_DIR="${LibreWpfWindowsManagedPayloadDir}"

# Keep the normal SDK lane unchanged, and allow the same package-mode applications
# to qualify the native renderer without modifying their project/source files.
export ProGpuWpfRendererMode="${PROGPU_WPF_SDK_CI_RENDERER_MODE:-ManagedPortable}"
case "${ProGpuWpfRendererMode}" in
  ManagedPortable|NativeMilWgpu) ;;
  *)
    echo "PROGPU_WPF_SDK_CI_RENDERER_MODE must be ManagedPortable or NativeMilWgpu." >&2
    exit 1
    ;;
esac
if [[ "${ProGpuWpfRendererMode}" == "NativeMilWgpu" ]]; then
  export PROGPU_WPF_SDK_CI_NATIVE_MIL_HOST=1
  # Native application qualification must exercise its own input index.
  export ProGpuWpfNativeMilHitTesting=true
else
  export ProGpuWpfNativeMilHitTesting=false
fi

if [[ "${build_packages_only}" == "0" ]]; then
  "${dotnet}" msbuild "${repo_root}/eng/sdk-runtime-copy/Run.proj" -nologo -v:minimal
  command -v python3 >/dev/null 2>&1 || {
    echo "python3 is required to verify the generated MIL protocol contract." >&2
    exit 1
  }
  python3 "${repo_root}/external/ProGPU/eng/progpu-generate-mil-protocol.py" \
    --wpf-root "${repo_root}" \
    --check
fi

"${repo_root}/eng/progpu-wpf-verify-librewinforms-cutover.sh"

resolve_dotnet_runtime_framework_version() {
  local runtime_version
  runtime_version="$("${dotnet}" --list-runtimes 2>/dev/null | awk '$1 == "Microsoft.NETCore.App" && $2 ~ /^11\./ { version = $2 } END { print version }')"
  if [[ -z "${runtime_version}" ]]; then
    runtime_version="$("${dotnet}" --list-runtimes 2>/dev/null | awk '$1 == "Microsoft.NETCore.App" { version = $2 } END { print version }')"
  fi
  printf '%s\n' "${runtime_version}"
}

if [[ -z "${ProGpuWpfRuntimeFrameworkVersion:-}" ]]; then
  validation_runtime_version="$(resolve_dotnet_runtime_framework_version)"
  if [[ -n "${validation_runtime_version}" ]]; then
    export ProGpuWpfRuntimeFrameworkVersion="${validation_runtime_version}"
    echo "Using ProGpuWpfRuntimeFrameworkVersion=${ProGpuWpfRuntimeFrameworkVersion} for SDK validation apphosts."
  fi
fi

package_output="${PROGPU_WPF_PACKAGE_OUTPUT:-${repo_root}/artifacts/packages/Release/NonShipping}"
dev_package_version="${PROGPU_WPF_DEV_PACKAGE_VERSION:-0.1.0-preview.77}"
progpu_package_version="${PROGPU_WPF_PROGPU_PACKAGE_VERSION:-0.1.0-preview.77}"
prepackaged_progpu_dir="${PROGPU_WPF_PREPACKAGED_PROGPU_DIR:-}"
# Keep the original package source after snapshot_staged_progpu_packages exports
# its exact package directory for downstream consumers.
if [[ -z "${prepackaged_progpu_dir}" ]]; then
  export PROGPU_WPF_REPACKED_FRAMEWORK_PACKAGES=1
else
  export PROGPU_WPF_REPACKED_FRAMEWORK_PACKAGES=0
fi
canonical_librewinforms_package_dir="${PROGPU_WPF_CANONICAL_WINFORMS_PACKAGE_DIR:-${repo_root}/artifacts/packages/CanonicalWinForms}"
progpu_package_snapshot_dir="${repo_root}/artifacts/progpu-wpf-sdk-smoke/exact-progpu-packages"
sdk_sample_target_framework="${PROGPU_WPF_SDK_SAMPLE_TARGET_FRAMEWORK:-net10.0-windows}"
mkdir -p "${package_output}"

# Keep package metadata and SDK consumer defaults on the same ProGPU closure
# selected by the outer workflow. Environment properties are visible to every
# MSBuild invocation below, including the LibreWPF.ProGPU and SDK pack steps.
export ProGpuRuntimePackageVersion="${progpu_package_version}"
export ProGpuPackageVersion="${progpu_package_version}"
export PROGPU_WPF_DEV_PACKAGE_VERSION="${dev_package_version}"
export PROGPU_WPF_PROGPU_PACKAGE_VERSION="${progpu_package_version}"

clean_preview_package_output() {
  rm -f \
    "${package_output}"/*.nupkg \
    "${package_output}"/*.snupkg \
    "${package_output}"/*-preview-*.tar.gz \
    "${package_output}"/*-preview-*.tar.gz.sha256 \
    "${package_output}"/*-preview-packages-*.json \
    "${package_output}/README.md" \
    "${package_output}/NuGet.config"
}

pack_project() {
  local project="$1"
  local package_id="$2"
  local package_version="${3:-${dev_package_version}}"
  rm -f \
    "${package_output}/${package_id}.${package_version}.nupkg" \
    "${package_output}/${package_id}.${package_version}.snupkg"
  run_dotnet pack "${repo_root}/${project}" \
    -c Release \
    -o "${package_output}" \
    -v:minimal \
    -p:Version="${package_version}" \
    -p:PackageVersion="${package_version}" \
    -p:ProGpuSourceRoot="${ProGpuSourceRoot}" \
    -p:ProGpuRuntimePackageVersion="${progpu_package_version}" \
    -p:ProGpuPackageVersion="${progpu_package_version}" \
    -p:RestoreAdditionalProjectSources="${package_output}"
}

pack_wpf_projects() {
  echo "Packing LibreWPF transport, ProGPU bridge, and custom SDK..."
  pack_project "packaging/Microsoft.DotNet.Wpf.GitHub/Microsoft.DotNet.Wpf.GitHub.ArchNeutral.csproj" "LibreWPF.Transport"
  pack_project "src/ProGPU.Wpf/ProGPU.Wpf.csproj" "LibreWPF.ProGPU"
  pack_project "packaging/ProGPU.Wpf.Sdk/ProGPU.Wpf.Sdk.ArchNeutral.csproj" "LibreWPF.Sdk"
}

resolve_single_package_version() {
  local package_dir="$1"
  local package_id="$2"
  local package_name
  local -a candidates=()

  shopt -s nullglob
  # A NuGet version starts with a digit. Without this boundary, ProGPU.Backend
  # also matches ProGPU.Backend.Dawn and ProGPU.Backend.Native packages.
  candidates=("${package_dir}/${package_id}."[0-9]*.nupkg)
  shopt -u nullglob
  if [[ "${#candidates[@]}" != "1" ]]; then
    echo "Expected one ${package_id} package in ${package_dir}, found ${#candidates[@]}." >&2
    exit 1
  fi

  package_name="$(basename "${candidates[0]}")"
  package_name="${package_name#${package_id}.}"
  printf '%s\n' "${package_name%.nupkg}"
}

stage_or_pack_progpu_project() {
  local project="$1"
  local package_id="$2"

  if [[ -z "${prepackaged_progpu_dir}" ]]; then
    pack_project "${project}" "${package_id}" "${progpu_package_version}"
    return
  fi

  local source_package="${prepackaged_progpu_dir}/${package_id}.${progpu_package_version}.nupkg"
  local destination_package="${package_output}/${package_id}.${progpu_package_version}.nupkg"
  if [[ ! -f "${source_package}" ]]; then
    echo "Missing exact ProGPU release package ${source_package}." >&2
    exit 1
  fi

  cp "${source_package}" "${destination_package}"
  cmp "${source_package}" "${destination_package}"
}

snapshot_staged_progpu_packages() {
  local package_id
  local source_package
  local snapshot_package

  rm -rf "${progpu_package_snapshot_dir}"
  mkdir -p "${progpu_package_snapshot_dir}"

  for package_id in "${progpu_preview_runtime_package_ids[@]}"
  do
    source_package="${package_output}/${package_id}.${progpu_package_version}.nupkg"
    snapshot_package="${progpu_package_snapshot_dir}/${package_id}.${progpu_package_version}.nupkg"
    if [[ ! -f "${source_package}" ]]; then
      echo "Missing staged ProGPU package ${source_package}." >&2
      exit 1
    fi

    cp "${source_package}" "${snapshot_package}"
    cmp "${source_package}" "${snapshot_package}"
  done

  export PROGPU_WPF_PREPACKAGED_PROGPU_DIR="${progpu_package_snapshot_dir}"
}

run_dotnet() {
  local command="$1"
  shift
  if [[ "${build_packages_only}" == "1" ]]; then
    case "${command}" in
      msbuild|build|pack) ;;
      *)
        echo "The package-production lane cannot execute dotnet ${command}." >&2
        return 2
        ;;
    esac
  fi
  case "${command}" in
    msbuild|build|pack)
      if [[ "${PROGPU_WPF_SERIAL_BUILD:-0}" == "1" ]]; then
        "${dotnet}" "${command}" -m:1 -p:UseSharedCompilation=false "$@"
      else
        "${dotnet}" "${command}" "$@"
      fi
      ;;
    run)
      "${dotnet}" "${command}" "$@"
      ;;
    *)
      "${dotnet}" "${command}" "$@"
      ;;
  esac
}

has_env_or_launchctl() {
  local name="$1"
  if [[ -n "${!name:-}" ]]; then
    return 0
  fi

  if command -v launchctl >/dev/null 2>&1 && [[ -n "$(launchctl getenv "${name}" 2>/dev/null || true)" ]]; then
    return 0
  fi

  return 1
}

apphost_name() {
  local assembly_name="$1"
  case "$(uname -s 2>/dev/null || echo unknown)" in
    MINGW*|MSYS*|CYGWIN*)
      echo "${assembly_name}.exe"
      ;;
    *)
      echo "${assembly_name}"
      ;;
  esac
}

clean_sdk_smoke_outputs() {
  local project
  for project in \
    "ProGPU.Wpf.SdkSwitchLibrary" \
    "ProGPU.Wpf.SdkSwitchSmoke" \
    "ProGPU.Wpf.SdkMixedDesktopSmoke" \
    "ProGPU.Wpf.SdkSwitchRuntimeHarness" \
    "ProGPU.Wpf.SdkExternalSmokeHarness" \
    "ProGPU.Wpf.HelloApp" \
    "ProGPU.Wpf.ShowcaseApp" \
    "ProGPU.Wpf.ToolkitApp" \
    "ProGPU.Wpf.XceedPaidApp" \
    "ProGPU.Wpf.SciChartApp"
  do
    rm -rf \
      "${repo_root}/artifacts/bin/${project}" \
      "${repo_root}/artifacts/obj/${project}"
  done

  rm -rf \
    "${repo_root}/artifacts/nuget/ProGPU.Wpf.SdkSwitchSmoke" \
    "${repo_root}/artifacts/nuget/ProGPU.Wpf.HelloApp" \
    "${repo_root}/artifacts/nuget/ProGPU.Wpf.ShowcaseApp" \
    "${repo_root}/artifacts/nuget/ProGPU.Wpf.ToolkitApp" \
    "${repo_root}/artifacts/nuget/ProGPU.Wpf.XceedPaidApp" \
    "${repo_root}/artifacts/nuget/ProGPU.Wpf.SciChartApp"
}

clean_preview_package_output

# Managed WPF projects aggregate their package payload into one shared staging
# directory. Clear that directory before the first project builds so a prior
# target framework or a removed assembly cannot leak into this package run.
rm -rf "${repo_root}/artifacts/packaging/Release/LibreWPF.Transport"

echo "Staging exact ProGPU packages for the LibreWPF.Sdk feed..."
stage_or_pack_progpu_project "external/ProGPU/src/ProGPU.Windowing.Abstractions/ProGPU.Windowing.Abstractions.csproj" "ProGPU.Windowing.Abstractions"
stage_or_pack_progpu_project "external/ProGPU/src/ProGPU.Rendering.Abstractions/ProGPU.Rendering.Abstractions.csproj" "ProGPU.Rendering.Abstractions"
stage_or_pack_progpu_project "external/ProGPU/src/ProGPU.Backend/ProGPU.Backend.csproj" "ProGPU.Backend"
stage_or_pack_progpu_project "external/ProGPU/src/ProGPU.Backend.Dawn/ProGPU.Backend.Dawn.csproj" "ProGPU.Backend.Dawn"
stage_or_pack_progpu_project "external/ProGPU/src/ProGPU.Native.Sdk/ProGPU.Native.Sdk.csproj" "ProGPU.Native.Sdk"
stage_or_pack_progpu_project "external/ProGPU/src/ProGPU.Backend.Native/ProGPU.Backend.Native.csproj" "ProGPU.Backend.Native"
stage_or_pack_progpu_project "external/ProGPU/src/ProGPU.Backend.Dx12/ProGPU.Backend.Dx12.csproj" "ProGPU.Backend.Dx12"
stage_or_pack_progpu_project "external/ProGPU/src/ProGPU.Text.Shaping/ProGPU.Text.Shaping.csproj" "ProGPU.Text.Shaping"
stage_or_pack_progpu_project "external/ProGPU/src/ProGPU.DirectX/ProGPU.DirectX.csproj" "ProGPU.DirectX"
stage_or_pack_progpu_project "external/ProGPU/src/ProGPU.Transpiler/ProGPU.Transpiler.csproj" "ProGPU.Transpiler"
stage_or_pack_progpu_project "external/ProGPU/src/ProGPU.Compute/ProGPU.Compute.csproj" "ProGPU.Compute"
stage_or_pack_progpu_project "external/ProGPU/src/ProGPU.Vector/ProGPU.Vector.csproj" "ProGPU.Vector"
stage_or_pack_progpu_project "external/ProGPU/src/ProGPU.Text/ProGPU.Text.csproj" "ProGPU.Text"
stage_or_pack_progpu_project "external/ProGPU/src/ProGPU.RichText/ProGPU.RichText.csproj" "ProGPU.RichText"
stage_or_pack_progpu_project "external/ProGPU/src/ProGPU.Fonts.Inter/ProGPU.Fonts.Inter.csproj" "ProGPU.Fonts.Inter"
stage_or_pack_progpu_project "external/ProGPU/src/ProGPU.Scene/ProGPU.Scene.csproj" "ProGPU.Scene"
stage_or_pack_progpu_project "external/ProGPU/src/ProGPU.Scene.Native/ProGPU.Scene.Native.csproj" "ProGPU.Scene.Native"
stage_or_pack_progpu_project "external/ProGPU/src/ProGPU.Layout/ProGPU.Layout.csproj" "ProGPU.Layout"
stage_or_pack_progpu_project "external/ProGPU/src/ProGPU.Virtualization/ProGPU.Virtualization.csproj" "ProGPU.Virtualization"
stage_or_pack_progpu_project "external/ProGPU/src/ProGPU.WinRT/ProGPU.WinRT.csproj" "ProGPU.WinRT"
stage_or_pack_progpu_project "external/ProGPU/src/ProGPU.Media/ProGPU.Media.csproj" "ProGPU.Media"
stage_or_pack_progpu_project "external/ProGPU/src/ProGPU.Media.Scene/ProGPU.Media.Scene.csproj" "ProGPU.Media.Scene"
stage_or_pack_progpu_project "external/ProGPU/src/ProGPU.WinUI/ProGPU.WinUI.csproj" "ProGPU.WinUI"
stage_or_pack_progpu_project "external/ProGPU/src/ProGPU.Avalonia/ProGPU.Avalonia.csproj" "ProGPU.Avalonia"
stage_or_pack_progpu_project "external/ProGPU/src/SkiaSharp/SkiaSharp.csproj" "ProGPU.SkiaSharp"
stage_or_pack_progpu_project "external/LibreWinForms/src/ProGPU.Drawing/System.Drawing.Common/System.Drawing.Common.csproj" "ProGPU.System.Drawing.Common"
stage_or_pack_progpu_project "src/ProGPU.Wpf.Interop/ProGPU.Wpf.Interop.csproj" "LibreWPF.Interop"
snapshot_staged_progpu_packages

if [[ "${build_packages_only}" == "0" ]]; then
  echo "Running ProGPU Avalonia package consumer smoke..."
  "${repo_root}/eng/progpu-avalonia-package-smoke.sh"
fi

echo "Building managed WPF transport payload..."
run_dotnet msbuild \
  "${repo_root}/eng/ProGPU.Wpf.ValidationGraphs.proj" \
  -target:RestoreManagedTransport \
  -property:Configuration=Release \
  -verbosity:minimal
run_dotnet msbuild \
  "${repo_root}/eng/ProGPU.Wpf.ValidationGraphs.proj" \
  -target:BuildManagedTransport \
  -property:Configuration=Release \
  -verbosity:minimal
run_dotnet msbuild \
  "${repo_root}/eng/ProGPU.Wpf.ValidationGraphs.proj" \
  -target:RestoreThemes \
  -property:Configuration=Release \
  -verbosity:minimal
run_dotnet msbuild \
  "${repo_root}/eng/ProGPU.Wpf.ValidationGraphs.proj" \
  -target:BuildThemes \
  -property:Configuration=Release \
  -verbosity:minimal

echo "Building real WPF validation harnesses..."
run_dotnet msbuild \
  "${repo_root}/eng/ProGPU.Wpf.ValidationGraphs.proj" \
  -target:RestoreHarnesses \
  -property:Configuration=Release \
  -verbosity:minimal
run_dotnet msbuild \
  "${repo_root}/eng/ProGPU.Wpf.ValidationGraphs.proj" \
  -target:BuildHarnesses \
  -property:Configuration=Release \
  -verbosity:minimal

if [[ "${build_packages_only}" == "1" ]]; then
  pack_wpf_projects
  echo "LibreWPF package production completed; application, protocol, artifact, GPU, test and CI qualification did not run."
  echo "These are unqualified development packages, not a release bundle. Run the normal SDK gate after feature freeze."
  exit 0
fi

native_mil_host_gate="${PROGPU_WPF_SDK_CI_NATIVE_MIL_HOST:-auto}"
run_native_mil_host_gate=0
case "${native_mil_host_gate}" in
  1)
    run_native_mil_host_gate=1
    ;;
  0)
    ;;
  auto)
    native_platform="$(uname -s 2>/dev/null || echo unknown)"
    native_architecture="$(uname -m 2>/dev/null || echo unknown)"
    case "${native_platform}" in
      Darwin)
        native_mil_library="${PROGPU_NATIVE_BUILD_DIR:-${repo_root}/external/ProGPU/artifacts/progpu-native/build}/libprogpu_native.dylib"
        [[ -f "${native_mil_library}" ]] && run_native_mil_host_gate=1
        ;;
      Linux)
        native_mil_library="${PROGPU_NATIVE_BUILD_DIR:-${repo_root}/external/ProGPU/artifacts/progpu-native/build}/libprogpu_native.so"
        if [[ -f "${native_mil_library}" && ( -n "${DISPLAY:-}" || -n "${WAYLAND_DISPLAY:-}" ) ]]; then
          run_native_mil_host_gate=1
        fi
        ;;
      MINGW*|MSYS*|CYGWIN*)
        case "${native_architecture}" in
          arm64|aarch64) native_mil_rid="win-arm64" ;;
          *) native_mil_rid="win-x64" ;;
        esac
        native_mil_library="${PROGPU_NATIVE_BUILD_DIR:-${repo_root}/external/ProGPU/artifacts/progpu-native/build-${native_mil_rid}}/progpu_native.dll"
        [[ -f "${native_mil_library}" ]] && run_native_mil_host_gate=1
        ;;
    esac
    ;;
  *)
    echo "Invalid PROGPU_WPF_SDK_CI_NATIVE_MIL_HOST value '${native_mil_host_gate}'. Expected 0, 1, or auto." >&2
    exit 1
    ;;
esac

if [[ "${run_native_mil_host_gate}" == "1" ]]; then
  echo "Running real WPF native MIL host validation..."
  PROGPU_WPF_NATIVE_MIL_HOST_CONFIGURATION=Release \
    "${repo_root}/eng/progpu-wpf-native-mil-host-smoke.sh"
else
  echo "Skipping native MIL host validation because its native runtime or graphical session is unavailable."
fi

# Source-built harnesses use the native text/document provider in both renderer
# modes. Scope the development loader paths to these harnesses only: subsequent
# package consumers must resolve their own packaged runtime assets.
(
case "$(uname -m)" in
  arm64|aarch64) source_native_arch=arm64 ;;
  *) source_native_arch=x64 ;;
esac
source_native_root="${ProGpuNativeRuntimeRoot:-${repo_root}/external/ProGPU/artifacts/progpu-native/package}"
case "$(uname -s)" in
  Darwin)
    export DYLD_LIBRARY_PATH="${PROGPU_NATIVE_BUILD_DIR:-${repo_root}/external/ProGPU/artifacts/progpu-native/build}:${PROGPU_NATIVE_RUNTIME_DIR:-${repo_root}/external/ProGPU/artifacts/progpu-native/runtime}:${source_native_root}/runtimes/osx-${source_native_arch}/native${DYLD_LIBRARY_PATH:+:${DYLD_LIBRARY_PATH}}"
    ;;
  Linux)
    export LD_LIBRARY_PATH="${PROGPU_NATIVE_BUILD_DIR:-${repo_root}/external/ProGPU/artifacts/progpu-native/build}:${PROGPU_NATIVE_RUNTIME_DIR:-${repo_root}/external/ProGPU/artifacts/progpu-native/runtime}:${source_native_root}/runtimes/linux-${source_native_arch}/native${LD_LIBRARY_PATH:+:${LD_LIBRARY_PATH}}"
    ;;
  MINGW*|MSYS*|CYGWIN*)
    case "$(uname -m)" in
      arm64|aarch64) source_native_rid=win-arm64 ;;
      *) source_native_rid=win-x64 ;;
    esac
    export PATH="${PROGPU_NATIVE_BUILD_DIR:-${repo_root}/external/ProGPU/artifacts/progpu-native/build-${source_native_rid}}:${PROGPU_NATIVE_RUNTIME_DIR:-${repo_root}/external/ProGPU/artifacts/progpu-native/runtime-${source_native_rid}}:${source_native_root}/runtimes/${source_native_rid}/native:${PATH}"
    ;;
esac

echo "Running real WPF XAML runtime harness..."
run_dotnet run --no-build --project "${repo_root}/src/ProGPU.Wpf.RealXamlRuntimeHarness/ProGPU.Wpf.RealXamlRuntimeHarness.csproj" -c Release -v:minimal

echo "Running real WPF Application.Run harness..."
run_dotnet run --no-build --project "${repo_root}/src/ProGPU.Wpf.RealApplicationRunHarness/ProGPU.Wpf.RealApplicationRunHarness.csproj" -c Release -v:minimal

for lifetime_scenario in last-window main-window explicit dispatcher-context; do
  echo "Running real WPF application lifetime scenario: ${lifetime_scenario}..."
  run_dotnet run --no-build --project "${repo_root}/src/ProGPU.Wpf.RealApplicationRunHarness/ProGPU.Wpf.RealApplicationRunHarness.csproj" -c Release -v:minimal -- --portable-application-lifetime-only "${lifetime_scenario}"
done

echo "Running real WPF Fluent theme runtime harness..."
run_dotnet run --no-build --project "${repo_root}/src/ProGPU.Wpf.RealThemeRuntimeHarness/ProGPU.Wpf.RealThemeRuntimeHarness.csproj" -c Release -v:minimal
)

pack_wpf_projects

echo "Auditing preview package artifacts..."
"${repo_root}/eng/progpu-preview-package-audit.sh"

echo "Writing preview package manifest..."
"${repo_root}/eng/progpu-preview-package-manifest.sh"

echo "Writing preview release bundle..."
"${repo_root}/eng/progpu-preview-release-bundle.sh"

echo "Verifying preview release bundle..."
"${repo_root}/eng/progpu-preview-release-verify.sh"

echo "Running preview release bundle SDK smoke..."
"${repo_root}/eng/progpu-preview-release-sdk-smoke.sh"

canonical_librewinforms_package_version="$(resolve_single_package_version \
  "${canonical_librewinforms_package_dir}" \
  "LibreWinForms.System.Windows.Forms")"
canonical_progpu_package_version="$(resolve_single_package_version \
  "${canonical_librewinforms_package_dir}" \
  "ProGPU.Backend")"
echo "Using canonical LibreWinForms ${canonical_librewinforms_package_version} and exact ProGPU ${canonical_progpu_package_version} for mixed-desktop smoke..."

echo "Cleaning package-mode SDK smoke outputs..."
clean_sdk_smoke_outputs

echo "Building package-mode SDK switch smoke..."
run_dotnet build "${repo_root}/src/ProGPU.Wpf.SdkSwitchSmoke/ProGPU.Wpf.SdkSwitchSmoke.csproj" -v:minimal

echo "Building and running mixed WPF/WinForms SDK smoke app..."
(
  export ProGpuWpfUseCanonicalLibreWinForms=true
  export ProGpuWpfLibreWinFormsPackageVersion="${canonical_librewinforms_package_version}"
  export ProGpuWpfLibreWinFormsBackendPackageVersion="${canonical_librewinforms_package_version}"
  export ProGpuPackageVersion="${canonical_progpu_package_version}"
  export RestoreAdditionalProjectSources="${package_output};${canonical_librewinforms_package_dir}"
  run_dotnet build "${repo_root}/src/ProGPU.Wpf.SdkSwitchSmoke/MixedDesktop/ProGPU.Wpf.SdkMixedDesktopSmoke.csproj" -v:minimal
  mixed_desktop_output="${repo_root}/artifacts/bin/ProGPU.Wpf.SdkMixedDesktopSmoke/Debug/${sdk_sample_target_framework}"
  mixed_desktop_deps="${mixed_desktop_output}/ProGPU.Wpf.SdkMixedDesktopSmoke.deps.json"
  for required_runtime in \
    System.Windows.Forms.dll \
    LibreWinForms.Platform.dll \
    LibreWinForms.ProGPU.dll \
    WindowsFormsIntegration.dll
  do
    if [[ ! -f "${mixed_desktop_output}/${required_runtime}" ]]; then
      echo "Mixed WPF/WinForms SDK smoke is missing canonical runtime asset ${required_runtime}." >&2
      exit 1
    fi
  done
  if [[ ! -f "${mixed_desktop_deps}" ]] || ! grep -Fq 'LibreWinForms.Platform.dll' "${mixed_desktop_deps}"; then
    echo "Mixed WPF/WinForms SDK smoke dependency manifest is missing LibreWinForms.Platform.dll." >&2
    exit 1
  fi
  run_dotnet run --no-build --project "${repo_root}/src/ProGPU.Wpf.SdkSwitchSmoke/MixedDesktop/ProGPU.Wpf.SdkMixedDesktopSmoke.csproj" -v:minimal
)

echo "Running SDK switch runtime smoke..."
run_dotnet build "${repo_root}/src/ProGPU.Wpf.SdkSwitchRuntimeHarness/ProGPU.Wpf.SdkSwitchRuntimeHarness.csproj" -v:minimal
run_dotnet run --no-build --project "${repo_root}/src/ProGPU.Wpf.SdkSwitchRuntimeHarness/ProGPU.Wpf.SdkSwitchRuntimeHarness.csproj" -v:minimal

echo "Running external no-source-change SDK smoke..."
run_dotnet build "${repo_root}/src/ProGPU.Wpf.SdkExternalSmokeHarness/ProGPU.Wpf.SdkExternalSmokeHarness.csproj" -v:minimal
run_dotnet run --no-build --project "${repo_root}/src/ProGPU.Wpf.SdkExternalSmokeHarness/ProGPU.Wpf.SdkExternalSmokeHarness.csproj" -v:minimal

echo "Building Hello SDK app..."
run_dotnet build "${repo_root}/samples/ProGPU.Wpf.HelloApp/ProGPU.Wpf.HelloApp.csproj" -v:minimal

hello_output="${repo_root}/artifacts/bin/ProGPU.Wpf.HelloApp/Debug/${sdk_sample_target_framework}"
hello_apphost_name="$(apphost_name "ProGPU.Wpf.HelloApp")"
if [[ ! -x "${hello_output}/${hello_apphost_name}" ]]; then
  echo "Expected Hello SDK apphost at ${hello_output}/${hello_apphost_name}" >&2
  exit 1
fi

echo "Running Hello SDK app apphost Application.Run validation..."
(
  cd "${hello_output}"
  PROGPU_WPF_HELLO_RUN_VALIDATE=1 \
  PROGPU_WPF_HELLO_LIVE_VALIDATE=0 \
    "./${hello_apphost_name}" "hello-alpha" "hello beta"
)

echo "Running Hello SDK app live geometry validation..."
PROGPU_WPF_HELLO_REBUILD_PACKAGES=0 \
PROGPU_WPF_HELLO_SKIP_BUILD=1 \
PROGPU_WPF_HELLO_RUN_VALIDATE=0 \
PROGPU_WPF_HELLO_LIVE_VALIDATE=1 \
  "${repo_root}/eng/run-progpu-wpf-hello.sh"

echo "Building Showcase SDK app..."
run_dotnet build "${repo_root}/samples/ProGPU.Wpf.ShowcaseApp/ProGPU.Wpf.ShowcaseApp.csproj" -v:minimal
showcase_symbol_font="${repo_root}/artifacts/bin/ProGPU.Wpf.ShowcaseApp/Debug/${sdk_sample_target_framework}/LibreWPF/Fonts/LibreWPF.FluentSymbols.ttf"
if [[ ! -s "${showcase_symbol_font}" ]]; then
  echo "The packaged Showcase app did not copy its portable Fluent symbol font: ${showcase_symbol_font}" >&2
  exit 1
fi

echo "Running Showcase SDK app validation..."
PROGPU_WPF_SHOWCASE_VALIDATE=1 \
PROGPU_WPF_SHOWCASE_RUN_VALIDATE=0 \
PROGPU_WPF_SHOWCASE_LIVE_VALIDATE=0 \
  run_dotnet run --no-build --project "${repo_root}/samples/ProGPU.Wpf.ShowcaseApp/ProGPU.Wpf.ShowcaseApp.csproj" -v:minimal

echo "Running Showcase SDK app Application.Run validation..."
PROGPU_WPF_SHOWCASE_VALIDATE=0 \
PROGPU_WPF_SHOWCASE_RUN_VALIDATE=1 \
PROGPU_WPF_SHOWCASE_LIVE_VALIDATE=0 \
  python3 "${repo_root}/eng/progpu-wpf-run-bounded.py" 180 \
    "Showcase SDK Application.Run validation" \
    "${dotnet}" run --no-build \
    --project "${repo_root}/samples/ProGPU.Wpf.ShowcaseApp/ProGPU.Wpf.ShowcaseApp.csproj" -v:minimal

showcase_output="${repo_root}/artifacts/bin/ProGPU.Wpf.ShowcaseApp/Debug/${sdk_sample_target_framework}"
showcase_apphost_name="$(apphost_name "ProGPU.Wpf.ShowcaseApp")"
if [[ ! -x "${showcase_output}/${showcase_apphost_name}" ]]; then
  echo "Expected Showcase SDK apphost at ${showcase_output}/${showcase_apphost_name}" >&2
  exit 1
fi

echo "Running Showcase SDK app apphost Application.Run validation..."
(
  cd "${showcase_output}"
  PROGPU_WPF_SHOWCASE_VALIDATE=0 \
  PROGPU_WPF_SHOWCASE_RUN_VALIDATE=1 \
  PROGPU_WPF_SHOWCASE_LIVE_VALIDATE=0 \
    python3 "${repo_root}/eng/progpu-wpf-run-bounded.py" 180 \
      "Showcase apphost Application.Run validation" \
      "./${showcase_apphost_name}"
)

echo "Running Showcase SDK app live geometry validation..."
PROGPU_WPF_SHOWCASE_REBUILD_PACKAGES=0 \
PROGPU_WPF_SHOWCASE_SKIP_BUILD=1 \
PROGPU_WPF_SHOWCASE_VALIDATE=0 \
PROGPU_WPF_SHOWCASE_RUN_VALIDATE=0 \
PROGPU_WPF_SHOWCASE_LIVE_VALIDATE=1 \
PROGPU_WPF_SHOWCASE_PERFORMANCE_VALIDATE=1 \
  "${repo_root}/eng/run-progpu-wpf-showcase.sh"

echo "Running Toolkit SDK app live validation..."
PROGPU_WPF_TOOLKIT_REBUILD_PACKAGES=0 \
PROGPU_WPF_TOOLKIT_VALIDATE=0 \
PROGPU_WPF_TOOLKIT_RUN_VALIDATE=0 \
PROGPU_WPF_TOOLKIT_LIVE_VALIDATE=1 \
  "${repo_root}/eng/run-progpu-wpf-toolkit.sh"

xceed_paid_gate="${PROGPU_WPF_SDK_CI_INCLUDE_XCEED_PAID:-auto}"
if [[ "${xceed_paid_gate}" == "1" ]] || \
   [[ "${xceed_paid_gate}" == "auto" && \
      "$(has_env_or_launchctl XCEED_TOOLKIT_LICENSE_KEY && echo 1 || echo 0)" == "1" && \
      "$(has_env_or_launchctl XCEED_DATAGRID_LICENSE_KEY && echo 1 || echo 0)" == "1" ]]; then
  echo "Running paid Xceed SDK app live validation..."
  PROGPU_WPF_XCEED_PAID_SKIP_REBUILD_PACKAGES=1 \
  PROGPU_WPF_XCEED_PAID_VALIDATE=0 \
  PROGPU_WPF_XCEED_PAID_RUN_VALIDATE=0 \
  PROGPU_WPF_XCEED_PAID_LIVE_VALIDATE=1 \
    "${repo_root}/eng/run-progpu-wpf-xceed-paid.sh"
elif [[ "${xceed_paid_gate}" == "0" || "${xceed_paid_gate}" == "auto" ]]; then
  echo "Skipping paid Xceed SDK app validation because paid license environment is unavailable."
else
  echo "Invalid PROGPU_WPF_SDK_CI_INCLUDE_XCEED_PAID value '${xceed_paid_gate}'. Expected 0, 1, or auto." >&2
  exit 1
fi

echo "Building SciChart Showcase SDK app..."
run_dotnet build "${repo_root}/samples/ProGPU.Wpf.SciChartApp/ProGPU.Wpf.SciChartApp.csproj" -v:minimal

echo "Running SciChart Showcase SDK app renderer validation..."
PROGPU_WPF_SCICHART_VALIDATE=1 \
PROGPU_WPF_SCICHART_RUN_VALIDATE=0 \
  run_dotnet run --no-build --project "${repo_root}/samples/ProGPU.Wpf.SciChartApp/ProGPU.Wpf.SciChartApp.csproj" -v:minimal

echo "Running SciChart Showcase SDK app Application.Run validation..."
PROGPU_WPF_SCICHART_VALIDATE=0 \
PROGPU_WPF_SCICHART_RUN_VALIDATE=1 \
  run_dotnet run --no-build --project "${repo_root}/samples/ProGPU.Wpf.SciChartApp/ProGPU.Wpf.SciChartApp.csproj" -v:minimal

echo "Building focused WPF graph tests..."
run_dotnet build "${repo_root}/src/ProGPU.Wpf.Tests/ProGPU.Wpf.Tests.csproj" -v:minimal

echo "Running focused SDK graph guard..."
run_dotnet vstest \
  "${repo_root}/src/ProGPU.Wpf.Tests/bin/Debug/net10.0/ProGPU.Wpf.Tests.dll" \
  --Tests:ProGPU.Wpf.Tests.Composition.WpfManagedProjectGraphTests.ProGpuWpfSdkProvidesSwitchOnlyPackagingSurface
