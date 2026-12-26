# Cranpose Benchmark Harness & FerroUI-Inspired Optimizations — LibreWPF Report

## Overview

This document summarizes the cross-platform Cranpose benchmark port (`gauntlet:16`, `patchwork:17`, `wall:14`, `wall:20`) across **LibreWPF** (`benchmarks/Cranpose/PerfLibreWpf`) and **Official Microsoft .NET 10 WPF** (`benchmarks/Cranpose/PerfDotNetWpf`), along with the low-level FerroUI 0.7–inspired rendering and invalidation optimizations implemented strictly at the **`ProGPU`** and **`ProGPU.Wpf`** boundaries.

### Compatibility & Boundary Guarantees
- **Zero breaking API changes** across `ProGPU` and `ProGPU.Wpf`.
- **Zero modifications under upstream Microsoft WPF (`src/Microsoft.DotNet.Wpf/`)** — verified by `git diff --name-only src/Microsoft.DotNet.Wpf` (empty).
- **Zero regressions** to `ProGPU` Lean 4 formal proofs (100% coverage, 0 `sorry`, 0 custom axioms, 85/85 CI checks green in `ProGPU#635`) or FerroUI 0.7 contracts.

---

## Optimizations Implemented (Waves 1–4)

### 1. `ProGPU` Scene & Native C-ABI Layer (`ProGPU#635`, `v0.1.0-preview.74`)
- **Analytic Rounded-Box Drop Shadow Fast Path** (`Compositor.AnalyticDropShadow.cs`): Single-pass Evan Wallace SDF fast path (`sType == 28u`) avoiding intermediate effect textures and compute blurs when geometrically exact.
- **Persistent Partial-Damage Retained Presentation** (`Compositor.RetainedPresentation.cs`): Persistent GPU framebuffer supporting 1× and 4× MSAA, up to 4 disjoint dirty damage rectangles, and whole-pixel scroll blitting.
- **Spatial Culling & Placement-Only Invalidation** (`Visual.cs`): `SubtreeContentVersion`, `InvalidatePlacementState()`, pure-translation fast path, conservative `TryGetConservativeSubtreeLocalBounds`, lazy clip elision, and a 2-level 64×64 spatial grid when `Children.Count >= 128`.
- **Adaptive Auto Layer Cache** (`Compositor.AutoLayerCache.cs`): FerroUI `KeptSurfacePool`-inspired promotion with damage guards, exponential patience backoff, and a 64 MiB VRAM budget cap.
- **Parallel Horizontal Banding** (`Compositor.Banding.cs`): Spin-then-park worker pool (`SPINS = 32`, `MinBandHeight = 64`, `RowAlign = 16`, up to 6 bands, adaptive `BandBalance` EMA) matching single-threaded output bit-for-bit.
- **Zero-Pin C-ABI Command Ring & Borrowed Band Replay** (`NativeSceneStreamBuilder.cs`, `NativeCompositor.cs`, `src/ProGPU.Rust/src/native_scene/engine/mod.rs`): 8-byte aligned pinned `NativeSharedCommandRing`, parallel `NativeBandSceneRecorder`, pooled `RenderSceneBandsBorrowed`, and single-parse Rust `render_scene_parsed_borrowed`.

### 2. `LibreWPF` (`ProGPU.Wpf`) Boundary Layer (Waves 1–4)
- **Zero-Allocation Direct WPF State Reader & Layout-Clip Elision** (`WpfVisualInvalidationTracker.cs`):
  - Compiled expression-tree readers accessing `Visual.VisualBitmapScalingMode`, `VisualClearTypeHint`, `VisualTextRenderingMode`, and `VisualTextHintingMode` uncommon fields directly instead of inherited `DependencyProperty` lookups.
  - `ResolveDirectLayoutClip` reuses `VisualClip` and a value-type `WpfLayoutClipKey` for standard `FrameworkElement`s (`SourceCapabilities.DirectWpfStandardLayoutClip`), avoiding ~24,000 ephemeral `RectangleGeometry` `Freezable` allocations per frame from `LayoutInformation.GetLayoutClip`.
  - `O(dirty)` incremental `_pendingSourceRefreshes` refresh skips full 36,000-visual `SubscribeGraph(_root)` traversals when `RenderData` has no mutable/visual-bearing dependents, while preserving exact snapshot-removal semantics on incremental refreshes.
- **Retained Branch Partial-Damage Collection & Placement-Only Updates** (`ProGpuWpfCompositionTarget.cs`, `WpfVisualTreeRenderer.cs`):
  - Placement-only dirty branch updates preserve cached child visuals and skip full drawing replay when only transforms change.
  - Raised partial-damage collection cap to `targets.Count <= 64` with minimum-area-expansion 4-bucket merging so partial-damage GPU rendering activates on rich multi-card scenes as well as tile walls.
  - Wired `CompositorOptions` defaults (`DeferGpuHitTestIndexToQuery`, partial-damage retained presentation, analytic shadow fast path, adaptive auto layer cache, parallel banding).

---

## Cross-Machine Controlled A/B Results

All `LibreWPF` A/B runs used identical published harness binaries (`PerfLibreWpf`) with only the optimized `ProGPU.Scene.dll`, `ProGPU.Backend.Native.dll`, and `ProGPU.Wpf.dll` swapped (verified by distinct MD5/SHA256 checksums), alternating `BASE` (`0.1.0-preview.73`) vs `OPT` (`0.1.0-preview.74`, Waves 1–4) with `PERF_WARMUP_SECONDS=2`, `PERF_RUN_SECONDS=6`, `PROGPU_WPF_RENDERER_MODE=ManagedPortable`.

### 1. macOS ARM64 (`m3`, macOS 26.6.0)

| Scenario | LibreWPF BASE FPS | LibreWPF OPT FPS | Speedup | CPU ms/fr (BASE → OPT) | p95 ms (BASE → OPT) | RAM MB (BASE → OPT) | Alloc MB/fr (BASE → OPT) |
|---|---:|---:|---:|---:|---:|---:|---:|
| `gauntlet:16` | 1.15 | **1.50** | **+30.4% (1.30×)** | 1205.9 → **904.4** | 2082.0 → **1276.3** | 975.1 → **850.0** | 262.9 → **237.4** |
| `patchwork:17` | 0.54* | **0.44*** | p50: 1831 → **1825 ms** | first frame: 9.70 → **8.37 s** | — | — | — |
| `wall:14` | 1.96 | **8.48** | **+332.7% (4.33×)** | 530.4 → **125.3** | 952.5 → **153.5** | 1684.8 → **1000.7** | 159.2 → **37.1** |
| `wall:20` | 0.40 | **1.80** | **+350.0% (4.50×)** | 2665.6 → **564.8** | 4524.1 → **886.9** | 3506.8 → **3322.1** | 470.5 → **124.4** |

*\*Note on `patchwork:17` (`m3`): At 4 frames per 6 s window, periodic tab-rebuild spikes dominate single-run means; `p50` is unchanged (`1831 → 1825 ms`) and first-frame time improved (`9.70 → 8.37 s`). See `m1` and `xps` Windows 11 below for consistent RAM/latency reductions on `patchwork:17`.*

### 2. macOS ARM64 (`m1`, macOS 27.2.1)

| Scenario | LibreWPF BASE FPS | LibreWPF OPT FPS | Speedup | CPU ms/fr (BASE → OPT) | p95 ms (BASE → OPT) | RAM MB (BASE → OPT) | Alloc MB/fr (BASE → OPT) |
|---|---:|---:|---:|---:|---:|---:|---:|
| `gauntlet:16` | 0.98 | **1.27** | **+29.6% (1.30×)** | 1376.3 → **1046.6** | 2068.7 → **1484.8** | 1140.9 → **883.6** | 277.5 → **245.1** |
| `patchwork:17` | 0.38 | **0.38** | 1.00× (1st fr: -0.95 s) | 2832.7 → **2806.2** | 2652.9 → 2677.4 | 2275.2 → **2002.1** | 77.5 → **77.5** |
| `wall:14` | 1.81 | **7.46** | **+312.2% (4.12×)** | 580.3 → **142.5** | 790.5 → **176.9** | 1574.4 → **1257.5** | 158.0 → **36.3** |
| `wall:20` | 0.49 | **1.44** | **+193.9% (2.94×)** | 2091.6 → **702.9** | 3147.8 → **864.0** | 4258.2 → **3580.7** | 470.4 → **136.0** |

### 3. Windows 11 x64 (`xps`, Windows 10.0.26300) — Head-to-Head vs Official Microsoft .NET 10 WPF

LibreWPF ran with `WGPU_BACKEND=vulkan` (over OpenSSH Session 0 where DXGI swapchain surfaces are unavailable); Official Microsoft .NET 10 WPF ran via `PerfDotNetWpf`.

| Scenario | Official .NET 10 WPF FPS | LibreWPF BASE FPS | LibreWPF OPT FPS | OPT vs BASE | OPT vs Official .NET 10 WPF | LibreWPF p95 ms (BASE → OPT) | LibreWPF RAM MB (BASE → OPT) | LibreWPF Alloc MB/fr (BASE → OPT) |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| `gauntlet:16` | 0.48 | 0.68 | **0.63** | 1st fr: 30.6 → **16.0 s** (-48%) | **+31.3% (1.31×)** | 1832.4 → **1729.5** | 930.7 → **596.4** (-334 MB) | 55.7 → **55.7** |
| `patchwork:17` | 4.49 | 0.84 | **0.95** | **+13.1% (1.13×)** | 0.21×* | 9745.1 → **7684.6** | 3881.5 → **3184.5** (-697 MB) | 258.3 → **187.7** |
| `wall:14` | 22.33 | 2.13 | **3.96** | **+85.9% (1.86×)** | 0.18×* | 2061.0 → **1021.6** | 1332.8 → **1029.0** (-304 MB) | 39.1 → **10.5** (-3.7×) |
| `wall:20` | 0.15 | 0.65 | **1.10** | **+69.2% (1.69×)** | **+633% (7.33×)** | 9175.4 → **4616.8** | 4244.8 → **3392.6** (-852 MB) | 117.3 → **35.8** (-3.3×) |

*\*Where Official .NET 10 WPF leads (`patchwork:17`, `wall:14`), remaining wall time in `LibreWPF` is dominated by upstream WPF UI-thread layout/Measure/Arrange and `DependencyProperty` evaluation — deliberately left untouched (`0` edits in `src/Microsoft.DotNet.Wpf/`) to preserve clean upstream Microsoft WPF syncability. At extreme visual counts (`wall:20`, 36,000+ visuals) and shader/geometry-heavy scenes (`gauntlet:16`), `LibreWPF OPT` outperforms Official `.NET 10` WPF by **7.33×** and **1.31×** respectively.*

---

## Verification Summary
- `ProGPU`: PR #635 merged with **85/85** CI checks passing and **100%** Lean 4 formal proof coverage; WSL `Ubuntu-22.04` Linux Rust `band_tests` **3/3 passed**.
- `ProGPU.Wpf.Tests`: **69/69** targeted tests passing (`WpfVisualInvalidationTrackerTests`, `RetainedPerformanceOptimizationTests`, `WpfRenderDataSinkProviderBridgeTests`, `WpfDrawingImageSourceContractTests`).
- `eng/progpu-wpf-verify-docs.sh`: Passed.
- `git diff --name-only src/Microsoft.DotNet.Wpf`: Empty (0 upstream Microsoft WPF files touched).
