#!/usr/bin/env python3
"""Verify pluggable FerroUI backend SDK evaluation, package isolation, and bootstrap behavior."""

import argparse
import json
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest
from xml.sax.saxutils import escape

REPO = Path(__file__).resolve().parents[2]
SDK = REPO / "packaging/ProGPU.Wpf.Sdk"
DOTNET = shutil.which("dotnet")


def write(path, text):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(text, encoding="utf-8")


def run(root, *args):
    result = subprocess.run(
        [DOTNET, *args],
        cwd=root,
        text=True,
        stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT,
        timeout=120,
    )
    if result.returncode:
        raise AssertionError(f"{args}:\n{result.stdout}")
    return result.stdout


class FerroUiSdkTests(unittest.TestCase):
    def evaluate(self, root, extra_props, target="_ProGpuWpfSdkValidateRendererMode"):
        write(
            root / "Consumer.csproj",
            f'''<Project>
  <Import Project="{escape(str(SDK / 'Sdk/Sdk.props'))}" />
  <PropertyGroup>
    <TargetFramework>net10.0-windows</TargetFramework>
    <OutputType>Exe</OutputType>
    <UseWPF>true</UseWPF>
    <ProGpuWpfUseCurrentRuntimeIdentifier>false</ProGpuWpfUseCurrentRuntimeIdentifier>
    {extra_props}
  </PropertyGroup>
  <Import Project="{escape(str(SDK / 'Sdk/Sdk.targets'))}" />
</Project>''',
        )
        result_file = root / "evaluation.json"
        result_file.unlink(missing_ok=True)
        result = subprocess.run(
            [
                DOTNET,
                "msbuild",
                "Consumer.csproj",
                "-nologo",
                "-nodeReuse:false",
                f"-t:{target}",
                "-getItem:PackageReference,ProjectReference,Compile,RuntimeHostConfigurationOption",
                "-getProperty:DefineConstants,LibreWpfBackend,LibreWpfWindowBackend,LibreWpfRenderBackend,_LibreWpfResolvedBackend,_LibreWpfIsFerroUiBackend",
                f"-getResultOutputFile:{result_file}",
            ],
            cwd=root,
            text=True,
            stdout=subprocess.PIPE,
            stderr=subprocess.STDOUT,
            timeout=120,
        )
        data = json.loads(result_file.read_text(encoding="utf-8-sig")) if result.returncode == 0 else None
        return result, data

    def test_default_backend_preserves_progpu_silknet_packages(self):
        with tempfile.TemporaryDirectory(prefix="librewpf-ferroui-default-") as temporary:
            root = Path(temporary).resolve()
            result, data = self.evaluate(root, "")
            self.assertEqual(0, result.returncode, result.stdout)
            self.assertEqual("ProGPU", data["Properties"]["_LibreWpfResolvedBackend"])
            self.assertEqual("false", data["Properties"]["_LibreWpfIsFerroUiBackend"])
            constants = data["Properties"]["DefineConstants"].split(";")
            self.assertNotIn("LIBREWPF_BACKEND_FERROUI", constants)
            packages = {p["Identity"] for p in data["Items"]["PackageReference"]}
            self.assertIn("LibreWPF.ProGPU", packages)
            self.assertIn("Silk.NET.Windowing", packages)
            self.assertNotIn("LibreWPF.FerroUI", packages)
            self.assertNotIn("LibreWPF.Hosting", packages)

    def test_ferroui_backend_omits_progpu_and_silknet_packages(self):
        selectors = (
            ("LibreWpfBackend", "<LibreWpfBackend>FerroUI</LibreWpfBackend>"),
            ("ProGpuWpfPlatform", "<ProGpuWpfPlatform>FerroUI</ProGpuWpfPlatform>"),
            ("ProGpuWpfRenderingBackend", "<ProGpuWpfRenderingBackend>FerroUI</ProGpuWpfRenderingBackend>"),
        )
        with tempfile.TemporaryDirectory(prefix="librewpf-ferroui-pkg-") as temporary:
            root = Path(temporary).resolve()
            for label, selector in selectors:
                for central in (False, True):
                    with self.subTest(selector=label, central=central):
                        props = f"""
                            {selector}
                            <LibreWpfWindowBackend>Wayland</LibreWpfWindowBackend>
                            <LibreWpfRenderBackend>VelloGpu</LibreWpfRenderBackend>
                            <ManagePackageVersionsCentrally>{str(central).lower()}</ManagePackageVersionsCentrally>
                        """
                        result, data = self.evaluate(root, props)
                        self.assertEqual(0, result.returncode, result.stdout)
                        self.assertEqual("FerroUI", data["Properties"]["_LibreWpfResolvedBackend"])
                        self.assertEqual("true", data["Properties"]["_LibreWpfIsFerroUiBackend"])
                        constants = data["Properties"]["DefineConstants"].split(";")
                        self.assertIn("PROGPU_WPF_BOOTSTRAP_WPF", constants)
                        self.assertIn("LIBREWPF_BACKEND_FERROUI", constants)

                        packages = {p["Identity"]: p for p in data["Items"]["PackageReference"]}
                        self.assertIn("LibreWPF.Transport", packages)
                        self.assertIn("LibreWPF.FerroUI", packages)
                        self.assertIn("LibreWPF.Hosting", packages)
                        self.assertIn("LibreWPF.Interop", packages)
                        version_attr = "VersionOverride" if central else "Version"
                        self.assertTrue(packages["LibreWPF.FerroUI"][version_attr])
                        self.assertTrue(packages["LibreWPF.Hosting"][version_attr])

                        forbidden = [
                            name
                            for name in packages
                            if name.startswith("Silk.NET.")
                            or (name.startswith("ProGPU.") and not name.startswith("ProGPU.FerroUI.Runtime."))
                            or name in ("LibreWPF.ProGPU", "OpenFontSharp")
                        ]
                        self.assertEqual([], forbidden, f"Unexpected non-FerroUI packages: {forbidden}")

                        host_opts = {
                            o["Identity"]: o["Value"]
                            for o in data["Items"]["RuntimeHostConfigurationOption"]
                        }
                        self.assertEqual("FerroUI", host_opts.get("LibreWPF.Backend"))
                        self.assertEqual("Wayland", host_opts.get("LibreWPF.FerroUI.WindowBackend"))
                        self.assertEqual("VelloGpu", host_opts.get("LibreWPF.FerroUI.RenderBackend"))

    def test_ferroui_accepts_skia_graphite_and_all_six_platform_window_backends(self):
        matrix = (
            ("Win32", "SkiaGraphite"),
            ("MacOS", "SkiaGraphite"),
            ("Wayland", "SkiaGraphite"),
            ("X11", "ProGpuRust"),
            ("LinuxFb", "VelloHybrid"),
            ("Android", "SkiaGraphite"),
            ("IOS", "SkiaGraphite"),
            ("Browser", "ProGpu"),
            ("Browser", "ProGPU"),
            ("Browser", "ProGPURust"),
            ("Browser", "VelloCpu"),
        )
        with tempfile.TemporaryDirectory(prefix="librewpf-ferroui-matrix-") as temporary:
            root = Path(temporary).resolve()
            for win_backend, ren_backend in matrix:
                with self.subTest(window=win_backend, render=ren_backend):
                    props = f"""
                        <LibreWpfBackend>FerroUI</LibreWpfBackend>
                        <LibreWpfWindowBackend>{win_backend}</LibreWpfWindowBackend>
                        <LibreWpfRenderBackend>{ren_backend}</LibreWpfRenderBackend>
                    """
                    result, data = self.evaluate(root, props)
                    self.assertEqual(0, result.returncode, result.stdout)
                    host_opts = {
                        o["Identity"]: o["Value"]
                        for o in data["Items"]["RuntimeHostConfigurationOption"]
                    }
                    self.assertEqual(win_backend, host_opts.get("LibreWPF.FerroUI.WindowBackend"))
                    self.assertEqual(ren_backend, host_opts.get("LibreWPF.FerroUI.RenderBackend"))

    def test_ferroui_project_mode_uses_project_reference(self):
        with tempfile.TemporaryDirectory(prefix="librewpf-ferroui-proj-") as temporary:
            root = Path(temporary).resolve()
            ferro_proj = REPO / "src/LibreWPF.FerroUI/LibreWPF.FerroUI.csproj"
            props = f"""
                <LibreWpfBackend>FerroUI</LibreWpfBackend>
                <LibreWpfWindowBackend>Headless</LibreWpfWindowBackend>
                <LibreWpfRenderBackend>Skia</LibreWpfRenderBackend>
                <LibreWpfFerroUiProjectPath>{escape(str(ferro_proj))}</LibreWpfFerroUiProjectPath>
            """
            result, data = self.evaluate(root, props)
            self.assertEqual(0, result.returncode, result.stdout)
            proj_refs = [p["Identity"] for p in data["Items"]["ProjectReference"]]
            self.assertIn(str(ferro_proj), proj_refs)
            packages = {p["Identity"] for p in data["Items"]["PackageReference"]}
            self.assertNotIn("LibreWPF.FerroUI", packages)
            self.assertNotIn("LibreWPF.Hosting", packages)
            self.assertNotIn("LibreWPF.Interop", packages)

    def test_invalid_ferroui_backend_properties_are_rejected(self):
        invalid_cases = (
            ("<LibreWpfBackend>UnknownBackend</LibreWpfBackend>", "LibreWpfBackend"),
            ("<LibreWpfBackend>FerroUI</LibreWpfBackend><LibreWpfWindowBackend>BogusWin</LibreWpfWindowBackend>", "LibreWpfWindowBackend"),
            ("<LibreWpfBackend>FerroUI</LibreWpfBackend><LibreWpfRenderBackend>BogusRen</LibreWpfRenderBackend>", "LibreWpfRenderBackend"),
        )
        with tempfile.TemporaryDirectory(prefix="librewpf-ferroui-invalid-") as temporary:
            root = Path(temporary).resolve()
            for props, expected_text in invalid_cases:
                with self.subTest(expected_text=expected_text):
                    result, _ = self.evaluate(root, props)
                    self.assertNotEqual(0, result.returncode)
                    self.assertIn(expected_text, result.stdout)

    def test_ferroui_bootstrap_compiles_and_isolates_without_progpu_or_silknet(self):
        with tempfile.TemporaryDirectory(prefix="librewpf-ferroui-bootstrap-") as temporary:
            root = Path(temporary).resolve()
            write(
                root / "global.json",
                json.dumps(
                    {
                        "sdk": {
                            "version": "10.0.100",
                            "rollForward": "latestFeature",
                            "allowPrerelease": False,
                        }
                    }
                ),
            )
            write(root / "NuGet.Config", "<configuration><packageSources><clear /></packageSources></configuration>")

            def make_project(name, code, references=(), items="", constants="", executable=False, host_opts=""):
                refs_xml = "".join(f'<ProjectReference Include="../{r}/{r}.csproj" />' for r in references)
                write(
                    root / name / (name + ".csproj"),
                    f'''<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <OutputType>{"Exe" if executable else "Library"}</OutputType>
    <DefineConstants>{constants}</DefineConstants>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <UseAppHost>false</UseAppHost>
    <NuGetAudit>false</NuGetAudit>
  </PropertyGroup>
  <ItemGroup>{refs_xml}{items}{host_opts}</ItemGroup>
</Project>''',
                )
                write(root / name / "Code.cs", code)

            make_project(
                "TestDesktopTypes",
                """namespace System.Windows {
public static class DesktopModuleInit {
    [global::System.Runtime.CompilerServices.ModuleInitializer]
    internal static void Init() => Console.WriteLine("DESKTOP_MODULE_INIT");
}
public class Application {
    public static System.Reflection.Assembly? ResourceAssembly { get; set; }
}
public class Clipboard { }
}""",
            )
            make_project(
                "TestFerroPlatform",
                """namespace LibreWPF.FerroUI;
public sealed class FerroMockWindowActivation { public bool IsExternalPumped { get; set; } }
public sealed class FerroMockServices { public FerroMockWindowActivation WindowActivation { get; } = new(); }
public sealed class FerroMockProvider { public FerroMockServices? ActivePortableServices => null; }
public static class FerroWpfPlatform {
    public static FerroMockProvider? CurrentProvider => null;
    public static void Bootstrap(string? windowBackend, string? renderBackend)
        => Console.WriteLine($"FERRO_BOOTSTRAP:{windowBackend}:{renderBackend}");
    public static void ActivatePortableServices()
        => Console.WriteLine("FERRO_ACTIVATE");
}""",
            )

            bootstrap = f'<Compile Include="{escape(str(SDK / "targets/ProGPU.Wpf.Sdk.PortableBootstrap.cs"))}" />'
            host_opts = (
                '<RuntimeHostConfigurationOption Include="LibreWPF.FerroUI.WindowBackend" Value="Headless" />'
                '<RuntimeHostConfigurationOption Include="LibreWPF.FerroUI.RenderBackend" Value="Skia" />'
            )
            make_project(
                "FerroApp",
                """public static class AppApi {
    public static int Value() => 99;
    public static void Main() => Console.WriteLine("FERRO_MAIN");
}""",
                ("TestDesktopTypes", "TestFerroPlatform"),
                bootstrap,
                "PROGPU_WPF_BOOTSTRAP_WPF;LIBREWPF_BACKEND_FERROUI",
                executable=True,
                host_opts=host_opts,
            )
            make_project(
                "RefHost",
                "Console.WriteLine(AppApi.Value());",
                ("FerroApp",),
                executable=True,
            )

            run(root, "build", "RefHost/RefHost.csproj", "-c", "Release", "-v:q", "-nodeReuse:false")

            app_out = root / "FerroApp/bin/Release/net10.0"
            lines = run(root, str(app_out / "FerroApp.dll")).splitlines()
            self.assertEqual(
                ["FERRO_BOOTSTRAP:Headless:Skia", "DESKTOP_MODULE_INIT", "FERRO_ACTIVATE", "FERRO_MAIN"],
                lines,
            )

            # When FerroApp is referenced by another executable, bootstrap must NOT execute or load FerroPlatform.
            host_out = root / "RefHost/bin/Release/net10.0"
            for dep in host_out.glob("Test*.dll"):
                dep.unlink()
            self.assertEqual("99", run(root, str(host_out / "RefHost.dll")).strip())


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dotnet", default=DOTNET)
    parser.add_argument("--sdk-root", type=Path, default=SDK)
    args, remaining = parser.parse_known_args()
    DOTNET, SDK = args.dotnet, args.sdk_root.resolve()
    if not DOTNET:
        parser.error("dotnet is required")
    unittest.main(argv=[__file__, *remaining])
