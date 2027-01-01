using System;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using Xunit;

namespace ProGPU.Wpf.Tests.Platform;

public sealed class BrowserWinFormsVectorHostTests
{
    private static readonly string s_repoRoot = ResolveRepositoryRoot();

    private static string ResolveRepositoryRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "eng", "progpu-wpf-verify-docs.sh")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Unable to locate LibreWPF repository root.");
    }

    [Fact]
    public void ResourceContainer_SkipsDynamicAssembliesBeforeCheckingReflectionOnly()
    {
        string sourcePath = Path.Combine(
            s_repoRoot,
            "src", "Microsoft.DotNet.Wpf", "src", "PresentationFramework",
            "MS", "Internal", "AppModel", "ResourceContainer.cs");
        string source = File.ReadAllText(sourcePath);

        Assert.Contains("if (!assembly.IsDynamic && !assembly.ReflectionOnly)", source, StringComparison.Ordinal);

        // Creating a dynamic assembly triggers AppDomain.AssemblyLoad; ensure it succeeds cleanly.
        AssemblyBuilder dynamicAsm = AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName("LibreWpfDynamicResourceContainerTest_" + Guid.NewGuid().ToString("N")),
            AssemblyBuilderAccess.Run);
        Assert.True(dynamicAsm.IsDynamic);
    }

    [Fact]
    public void WebAssemblySdkTargets_IncludeNonResxVfsAndCanonicalWinFormsWasmGuards()
    {
        string sdkTargets = File.ReadAllText(Path.Combine(
            s_repoRoot, "packaging", "LibreWPF.Sdk.WebAssembly", "Sdk", "Sdk.targets"));
        string bootstrap = File.ReadAllText(Path.Combine(
            s_repoRoot, "packaging", "ProGPU.Wpf.Sdk", "targets", "ProGPU.Wpf.Sdk.PortableBootstrap.cs"));

        Assert.Contains("<Type>Non-Resx</Type>", sdkTargets, StringComparison.Ordinal);
        Assert.Contains("_SuppressWinFormsTrimError", sdkTargets, StringComparison.Ordinal);
        Assert.Contains("_LibreWpfDeduplicateWasmSystemDrawing", sdkTargets, StringComparison.Ordinal);
        Assert.Contains("_LibreWpfExcludeWin32ComAssembliesFromManagedToNative", sdkTargets, StringComparison.Ordinal);
        Assert.Contains("_LibreWpfRestoreWin32ComAssembliesAfterManagedToNative", sdkTargets, StringComparison.Ordinal);
        Assert.Contains("string drawingFontsDir = \"/fonts\";", bootstrap, StringComparison.Ordinal);
    }

    [Fact]
    public void WindowsFormsIntegration_ProvidesZeroReadbackWpfVectorDrawSink()
    {
        string sinkSource = File.ReadAllText(Path.Combine(
            s_repoRoot,
            "src", "Microsoft.DotNet.Wpf", "src", "WindowsFormsIntegration",
            "System", "Windows", "Integration", "WpfVectorDrawSink.cs"));
        string hostSource = File.ReadAllText(Path.Combine(
            s_repoRoot,
            "src", "Microsoft.DotNet.Wpf", "src", "WindowsFormsIntegration",
            "System", "Windows", "Integration", "WindowsFormsHost.Portable.cs"));

        Assert.Contains("internal sealed class WpfVectorDrawSink : ILibreVectorDrawSink", sinkSource, StringComparison.Ordinal);
        Assert.Contains("LibrePortablePaintHost.TryPaintControl", hostSource, StringComparison.Ordinal);
        Assert.Contains("LibreVectorGraphicsBridge.TryCreateSession", hostSource, StringComparison.Ordinal);
        Assert.DoesNotContain("WgpuContext", sinkSource, StringComparison.Ordinal);
    }
}
