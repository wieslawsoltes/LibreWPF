#nullable enable
namespace ProGPU.Wpf.Sdk;

internal static class ProGpuWpfSdkPortableBootstrap
{
    [global::System.Runtime.CompilerServices.ModuleInitializer]
    internal static void Initialize()
    {
        // An executable can also be a project reference of a server or test
        // host. Only the actual entry assembly owns automatic desktop startup.
        // On Android/iOS/Browser, Mono/NativeAOT may report GetEntryAssembly() == null
        // for the app assembly; allow initialization when entry is null on mobile/browser.
        if (global::System.Reflection.Assembly.GetEntryAssembly() != typeof(ProGpuWpfSdkPortableBootstrap).Assembly &&
            !(global::System.Reflection.Assembly.GetEntryAssembly() is null &&
              (global::System.OperatingSystem.IsAndroid() || global::System.OperatingSystem.IsIOS() || global::System.OperatingSystem.IsBrowser())))
            return;

#if LIBREWPF_BACKEND_FERROUI && PROGPU_WPF_BOOTSTRAP_WPF
        InitializeFerroUiWpf();
#elif PROGPU_WPF_BOOTSTRAP_WPF
        bool enableNativeModalSessions = ReadWpfStartupOptions();
#if !PROGPU_WPF_NATIVE_MIL
        if (global::System.OperatingSystem.IsWindows())
        {
            InitializeWindowsForms(enableNativeModalSessions);
            return;
        }
#endif
        InitializeWpf(enableNativeModalSessions);
#elif PROGPU_WPF_USE_CANONICAL_LIBREWINFORMS && !LIBREWPF_BACKEND_FERROUI
        InitializeFormsOnly();
#endif
    }

#if PROGPU_WPF_USE_LIBREWINFORMS || PROGPU_WPF_BOOTSTRAP_WPF
#if !LIBREWPF_BACKEND_FERROUI
    [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void InitializeWindowsForms(bool enableNativeModalSessions)
    {
#if PROGPU_WPF_USE_CANONICAL_LIBREWINFORMS
        if (enableNativeModalSessions)
            global::LibreWinForms.ProGPU.ProGpuPlatform.Register(enableNativeModalSessions: true);
        else
            global::LibreWinForms.ProGPU.ProGpuPlatform.Register();
#endif
#if PROGPU_WPF_BOOTSTRAP_WPF && PROGPU_WPF_USE_LIBREWINFORMS
        EnableWindowsFormsInterop();
#endif
    }
#endif
#endif

#if PROGPU_WPF_USE_CANONICAL_LIBREWINFORMS && !PROGPU_WPF_BOOTSTRAP_WPF && !LIBREWPF_BACKEND_FERROUI
    [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void InitializeFormsOnly()
    {
        var startup = global::LibreWinForms.ProGPU.ProGpuStartupOptions.ParseArguments(
            global::System.MemoryExtensions.AsSpan(global::System.Environment.GetCommandLineArgs(), 1));
        InitializeWindowsForms(startup.EnableNativeModalSessions);
    }
#endif

#if PROGPU_WPF_BOOTSTRAP_WPF && !LIBREWPF_BACKEND_FERROUI
    [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static bool ReadWpfStartupOptions()
        => global::System.Windows.Media.ProGPU.ProGpuWpfStartupOptions.ParseArguments(
            global::System.MemoryExtensions.AsSpan(global::System.Environment.GetCommandLineArgs(), 1)).EnableNativeModalSessions;

    // Keep all WPF type references behind the entry-assembly and Windows
    // checks. The JIT must not resolve these dependencies on the early return.
    [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void InitializeWpf(bool enableNativeModalSessions)
    {
#if PROGPU_WPF_NATIVE_MIL
        // Native desktop packages provide x64/ARM64 backends. In particular,
        // the transport's win-x86 payload supports Windows MIL, not native MIL.
        // Reject an unsupported process before selecting media or creating WPF objects.
        var architecture = global::System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture;
        if (architecture != global::System.Runtime.InteropServices.Architecture.X64 &&
            architecture != global::System.Runtime.InteropServices.Architecture.Arm64)
        {
            throw new global::System.PlatformNotSupportedException(
                "LibreWPF NativeMilWgpu requires an x64 or ARM64 desktop process and its matching ProGPU native payload.");
        }
        // Install lazy text/geometry providers as well as transport selection:
        // application constructors can measure content before the first host exists.
        global::System.Windows.Media.ProGPU.ProGpuWpfNativeMediaServices.Initialize();
#endif
#if PROGPU_WPF_USE_LIBREWINFORMS
        InitializeWindowsForms(enableNativeModalSessions);
#endif

        global::System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(
            typeof(global::System.Windows.Application).Module.ModuleHandle);
        global::System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(
            typeof(global::System.Windows.Clipboard).Module.ModuleHandle);
#if PROGPU_WPF_NATIVE_MIL
        bool registered = global::System.Windows.Media.ProGPU.WpfPortableWindowActivation.TryRegisterPresentationFrameworkActivation(
            window => new global::System.Windows.Media.ProGPU.ProGpuWpfWindowHost(
                global::System.Windows.Media.ProGPU.WpfPortableWindowActivation.CreateHostOptions(
                    window,
                    new global::System.Windows.Media.ProGPU.ProGpuWpfWindowOptions
                    {
                        RendererMode = global::System.Windows.Media.ProGPU.ProGpuWpfRendererMode.NativeMilWgpu,
                        EnableNativeModalSessions = enableNativeModalSessions,
#if PROGPU_WPF_DX12_DXC
                        Dx12CompilerOptions = new global::ProGPU.Backend.WgpuDx12CompilerOptions(global::ProGPU.Backend.WgpuDx12ShaderCompiler.Dxc),
#elif PROGPU_WPF_DX12_FXC
                        Dx12CompilerOptions = new global::ProGPU.Backend.WgpuDx12CompilerOptions(global::ProGPU.Backend.WgpuDx12ShaderCompiler.Fxc),
#endif
#if PROGPU_WPF_NATIVE_MIL_HIT_TESTING
                        EnableNativeMilHitTesting = true
#endif
                    })));
        if (!registered)
        {
            throw new global::System.InvalidOperationException(
                "LibreWPF NativeMilWgpu requires the source-built typed WPF activation service.");
        }
#else
        if (enableNativeModalSessions)
        {
            bool registered = global::System.Windows.Media.ProGPU.WpfPortableWindowActivation.TryRegisterPresentationFrameworkActivation(
                window => new global::System.Windows.Media.ProGPU.ProGpuWpfWindowHost(
                    global::System.Windows.Media.ProGPU.WpfPortableWindowActivation.CreateHostOptions(
                        window,
                        new global::System.Windows.Media.ProGPU.ProGpuWpfWindowOptions
                        {
                            EnableNativeModalSessions = enableNativeModalSessions
                        })));
            if (!registered)
                throw new global::System.InvalidOperationException(
                    "Explicit native modal startup requires the source-built typed WPF activation service.");
        }
        else
        {
            bool registered = global::System.Windows.Media.ProGPU.WpfPortableWindowActivation.TryRegisterPresentationFrameworkActivation();
            if (!registered)
                throw new global::System.InvalidOperationException(
                    "Portable WPF startup requires the source-built typed WPF activation service.");
        }
#endif
        global::System.Windows.Media.ProGPU.WpfPortableWindowActivation.TryRegisterPresentationCoreClipboardService();
    }
#endif

#if PROGPU_WPF_BOOTSTRAP_WPF && PROGPU_WPF_USE_LIBREWINFORMS
    [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void EnableWindowsFormsInterop()
        => global::System.Windows.Forms.Integration.WindowsFormsHost.EnableWindowsFormsInterop();
#endif

#if LIBREWPF_BACKEND_FERROUI && PROGPU_WPF_BOOTSTRAP_WPF
    [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void InitializeFerroUiWpf()
    {
        // FerroUI renders into its own compositor target rather than a Win32 DWM Mica surface;
        // ensure PresentationFramework.Fluent paints opaque WindowBackground on Windows 11.
        if (!global::System.AppContext.TryGetSwitch("Switch.System.Windows.Appearance.DisableFluentThemeWindowBackdrop", out _))
        {
            global::System.AppContext.SetSwitch("Switch.System.Windows.Appearance.DisableFluentThemeWindowBackdrop", true);
        }
#if __ANDROID__
        ExtractAndroidBundledFonts();
#endif
        if (global::System.OperatingSystem.IsBrowser())
        {
            ExtractBrowserBundledFonts();
            ExtractBrowserBundledContent();
        }
        bool isExternalPumpedHost = global::System.OperatingSystem.IsAndroid()
            || global::System.OperatingSystem.IsIOS()
            || global::System.OperatingSystem.IsBrowser();
        string? windowBackend = global::System.AppContext.GetData("LibreWPF.FerroUI.WindowBackend") as string;
        string? renderBackend = global::System.AppContext.GetData("LibreWPF.FerroUI.RenderBackend") as string;
        if (isExternalPumpedHost)
        {
            // Mobile and Browser hosts drive frames from Choreographer / CADisplayLink / requestAnimationFrame
            // and bind their OS surface via Host C-ABI v1.3 slot 65 (target_set_raw_handle).
            if (string.IsNullOrWhiteSpace(windowBackend) || string.Equals(windowBackend, "Auto", global::System.StringComparison.OrdinalIgnoreCase)
                || string.Equals(windowBackend, "Android", global::System.StringComparison.OrdinalIgnoreCase)
                || string.Equals(windowBackend, "IOS", global::System.StringComparison.OrdinalIgnoreCase)
                || string.Equals(windowBackend, "Browser", global::System.StringComparison.OrdinalIgnoreCase))
            {
                windowBackend = "Headless";
            }
            if (string.IsNullOrWhiteSpace(renderBackend) || string.Equals(renderBackend, "Auto", global::System.StringComparison.OrdinalIgnoreCase))
            {
                renderBackend = global::System.OperatingSystem.IsBrowser() ? "ProGpu" : "VelloCpu";
            }
        }
        global::LibreWPF.FerroUI.FerroWpfPlatform.Bootstrap(windowBackend, renderBackend);
        RunFerroUiDesktopModuleConstructors();
        global::LibreWPF.FerroUI.FerroWpfPlatform.ActivatePortableServices();
#if PROGPU_WPF_USE_LIBREWINFORMS
        EnableWindowsFormsInterop();
#endif
        if (isExternalPumpedHost && global::LibreWPF.FerroUI.FerroWpfPlatform.CurrentProvider?.ActivePortableServices is { } services)
        {
            services.WindowActivation.IsExternalPumped = true;
        }
    }

#if __ANDROID__
    [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void ExtractAndroidBundledFonts()
    {
        try
        {
            global::Android.Content.Res.AssetManager? assets = global::Android.App.Application.Context?.Assets;
            if (assets is null)
            {
                return;
            }

            string localAppData = global::System.Environment.GetFolderPath(
                global::System.Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(localAppData))
            {
                return;
            }

            string targetDir = global::System.IO.Path.Combine(localAppData, "LibreWPF", "Fonts");
            global::System.IO.Directory.CreateDirectory(targetDir);

            string[]? files = assets.List("LibreWPF/Fonts");
            if (files is null || files.Length == 0)
            {
                files = new[] { "LibreWPF.FluentSymbols.ttf" };
            }

            for (int i = 0; i < files.Length; i++)
            {
                string fileName = files[i];
                if (string.IsNullOrEmpty(fileName))
                {
                    continue;
                }

                string destPath = global::System.IO.Path.Combine(targetDir, fileName);
                if (global::System.IO.File.Exists(destPath) && new global::System.IO.FileInfo(destPath).Length > 0)
                {
                    continue;
                }

                using global::System.IO.Stream src = assets.Open("LibreWPF/Fonts/" + fileName);
                using global::System.IO.FileStream dst = global::System.IO.File.Create(destPath);
                src.CopyTo(dst);
            }
        }
        catch
        {
        }
    }

    [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void ExtractBrowserBundledContent()
    {
        try
        {
            const string prefix = "LibreWPF.VfsContent.";
            global::System.Reflection.Assembly asm = typeof(ProGpuWpfSdkPortableBootstrap).Assembly;
            string[] names = asm.GetManifestResourceNames();
            if (names.Length == 0)
            {
                return;
            }

            string baseDir = global::System.Environment.CurrentDirectory;
            if (string.IsNullOrEmpty(baseDir))
            {
                baseDir = "/";
            }

            for (int i = 0; i < names.Length; i++)
            {
                string resName = names[i];
                if (!resName.StartsWith(prefix, global::System.StringComparison.Ordinal))
                {
                    continue;
                }

                string relPath = resName.Substring(prefix.Length).TrimStart('/', '\\');
                if (string.IsNullOrEmpty(relPath))
                {
                    continue;
                }

                string destPath = global::System.IO.Path.Combine(baseDir, relPath.Replace('\\', '/'));
                string? destDir = global::System.IO.Path.GetDirectoryName(destPath);
                if (!string.IsNullOrEmpty(destDir))
                {
                    global::System.IO.Directory.CreateDirectory(destDir);
                }

                if (global::System.IO.File.Exists(destPath) && new global::System.IO.FileInfo(destPath).Length > 0)
                {
                    continue;
                }

                using global::System.IO.Stream? src = asm.GetManifestResourceStream(resName);
                if (src is null)
                {
                    continue;
                }

                using global::System.IO.FileStream dst = global::System.IO.File.Create(destPath);
                src.CopyTo(dst);
            }
        }
        catch
        {
        }
    }
#endif

    [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void ExtractBrowserBundledFonts()
    {
        try
        {
            const string prefix = "LibreWPF.Fonts.";
            global::System.Reflection.Assembly asm = typeof(ProGpuWpfSdkPortableBootstrap).Assembly;
            string[] names = asm.GetManifestResourceNames();
            if (names.Length == 0)
            {
                return;
            }

            string targetDir = "/LibreWPF/Fonts";
            string drawingFontsDir = "/fonts";
            global::System.IO.Directory.CreateDirectory(targetDir);
            global::System.IO.Directory.CreateDirectory(drawingFontsDir);
            for (int i = 0; i < names.Length; i++)
            {
                string resName = names[i];
                if (!resName.StartsWith(prefix, global::System.StringComparison.Ordinal))
                {
                    continue;
                }

                string fileName = resName.Substring(prefix.Length);
                if (string.IsNullOrEmpty(fileName))
                {
                    continue;
                }

                string destPath = global::System.IO.Path.Combine(targetDir, fileName);
                if (!global::System.IO.File.Exists(destPath) || new global::System.IO.FileInfo(destPath).Length == 0)
                {
                    using global::System.IO.Stream? src = asm.GetManifestResourceStream(resName);
                    if (src is null)
                    {
                        continue;
                    }

                    using global::System.IO.FileStream dst = global::System.IO.File.Create(destPath);
                    src.CopyTo(dst);
                }

                // Also mirror non-symbol UI fonts into /fonts so ProGPU.Text / System.Drawing
                // SystemFonts.DefaultFont resolves them automatically on Browser WASM.
                if (fileName.EndsWith(".ttf", global::System.StringComparison.OrdinalIgnoreCase) &&
                    fileName.IndexOf("Symbols", global::System.StringComparison.OrdinalIgnoreCase) < 0)
                {
                    string drawingDest = global::System.IO.Path.Combine(drawingFontsDir, fileName);
                    if (!global::System.IO.File.Exists(drawingDest) || new global::System.IO.FileInfo(drawingDest).Length == 0)
                    {
                        global::System.IO.File.Copy(destPath, drawingDest, overwrite: true);
                    }
                }
            }
        }
        catch
        {
        }
    }

    [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void ExtractBrowserBundledContent()
    {
        try
        {
            const string prefix = "LibreWPF.VfsContent.";
            global::System.Reflection.Assembly asm = typeof(ProGpuWpfSdkPortableBootstrap).Assembly;
            string[] names = asm.GetManifestResourceNames();
            if (names.Length == 0)
            {
                return;
            }

            string baseDir = global::System.Environment.CurrentDirectory;
            if (string.IsNullOrEmpty(baseDir))
            {
                baseDir = "/";
            }

            for (int i = 0; i < names.Length; i++)
            {
                string resName = names[i];
                if (!resName.StartsWith(prefix, global::System.StringComparison.Ordinal))
                {
                    continue;
                }

                string relPath = resName.Substring(prefix.Length).TrimStart('/', '\\');
                if (string.IsNullOrEmpty(relPath))
                {
                    continue;
                }

                string destPath = global::System.IO.Path.Combine(baseDir, relPath.Replace('\\', '/'));
                string? destDir = global::System.IO.Path.GetDirectoryName(destPath);
                if (!string.IsNullOrEmpty(destDir))
                {
                    global::System.IO.Directory.CreateDirectory(destDir);
                }

                if (global::System.IO.File.Exists(destPath) && new global::System.IO.FileInfo(destPath).Length > 0)
                {
                    continue;
                }

                using global::System.IO.Stream? src = asm.GetManifestResourceStream(resName);
                if (src is null)
                {
                    continue;
                }

                using global::System.IO.FileStream dst = global::System.IO.File.Create(destPath);
                src.CopyTo(dst);
            }
        }
        catch
        {
        }
    }

    [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void RunFerroUiDesktopModuleConstructors()
    {
        global::System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(
            typeof(global::System.Windows.Application).Module.ModuleHandle);
        global::System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(
            typeof(global::System.Windows.Clipboard).Module.ModuleHandle);
        // On Android/iOS/Browser, Assembly.GetEntryAssembly() may be null; bind ResourceAssembly
        // to the application assembly so pack://application:,,,/ URIs resolve automatically.
        if (global::System.Windows.Application.ResourceAssembly is null)
        {
            global::System.Windows.Application.ResourceAssembly = typeof(ProGpuWpfSdkPortableBootstrap).Assembly;
        }
    }
#endif
}
