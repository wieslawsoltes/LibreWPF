#!/usr/bin/env python3
"""Cross-platform Cranpose desktop benchmark runner for LibreWPF, .NET Core WPF, and LibreWinForms.

Supports:
  1. Built-in self-timed mode (`--mode internal`, works on macOS, Windows 11, and Linux/WSL):
     Launches each target with `PERF_SCENARIO`, `PERF_TIER`, `PERF_RUN_SECONDS`, `PERF_FONTS`, `PERF_CHAT`,
     and parses the structured `PERF_RESULT {...}` JSON line.
  2. External macOS FrameCount.app mode (`--mode framecount`, macOS with ~/Applications/FrameCount.app):
     Delegates to the Cranpose `desktop.py` measurement protocol (`FrameCount.app` + `footprint` + `ps`)
     when available so results are directly comparable to Cranpose / FerroUI / Avalonia M3 numbers.

Examples:
  python3 run_bench.py --apps librewpf --scenarios gauntlet:16,wall:20,patchwork:17 --rounds 3 --run 10
  python3 run_bench.py --apps dotnet-wpf,librewpf,librewpf-native --scenarios gauntlet:12,wall:16,patchwork:14 --rounds 3 --run 10
"""

import argparse
import json
import os
import platform
import statistics
import subprocess
import sys
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent
FONTS = HERE / "Assets" / "fonts"
CHAT = HERE / "Assets" / "chat-assets"


def default_executable(app: str, config: str) -> Path:
    ext = ".exe" if os.name == "nt" else ""
    if app in ("librewpf", "librewpf-native"):
        base = HERE / "PerfLibreWpf" / "bin" / config / "net10.0-windows"
        # Published or RID-specific output fallback
        for candidate in [
            base / f"PerfLibreWpf{ext}",
            *sorted(base.glob(f"*/PerfLibreWpf{ext}")),
            *sorted(base.glob(f"*/publish/PerfLibreWpf{ext}")),
        ]:
            if candidate.exists():
                return candidate
        return base / f"PerfLibreWpf{ext}"
    if app == "librewpf-ferroui":
        base = HERE / "PerfLibreWpfFerroUI" / "bin" / config / "net10.0-windows"
        for candidate in [
            base / f"PerfLibreWpfFerroUI{ext}",
            *sorted(base.glob(f"*/PerfLibreWpfFerroUI{ext}")),
            *sorted(base.glob(f"*/publish/PerfLibreWpfFerroUI{ext}")),
        ]:
            if candidate.exists():
                return candidate
        return base / f"PerfLibreWpfFerroUI{ext}"
    if app == "dotnet-wpf":
        base = HERE / "PerfDotNetWpf" / "bin" / config / "net10.0-windows"
        for candidate in [
            base / f"PerfDotNetWpf{ext}",
            *sorted(base.glob(f"*/PerfDotNetWpf{ext}")),
            *sorted(base.glob(f"*/publish/PerfDotNetWpf{ext}")),
        ]:
            if candidate.exists():
                return candidate
        return base / f"PerfDotNetWpf{ext}"
    if app == "librewinforms":
        base = HERE / "PerfLibreWinForms" / "bin" / config
        for tfm in ("net11.0", "net10.0"):
            for candidate in [
                base / tfm / f"PerfLibreWinForms{ext}",
                *sorted((base / tfm).glob(f"*/PerfLibreWinForms{ext}")) if (base / tfm).exists() else [],
            ]:
                if candidate.exists():
                    return candidate
        return base / "net11.0" / f"PerfLibreWinForms{ext}"
    if app == "dotnet-winforms":
        base = HERE / "PerfDotNetWinForms" / "bin" / config / "net10.0-windows"
        for candidate in [
            base / f"PerfDotNetWinForms{ext}",
            *sorted(base.glob(f"*/PerfDotNetWinForms{ext}")),
        ]:
            if candidate.exists():
                return candidate
        return base / f"PerfDotNetWinForms{ext}"
    raise ValueError(f"Unknown app: {app}")


def run_internal_leg(exe: Path, app: str, scenario: str, tier: int, run_s: float, timeout_s: float, xvfb: bool):
    env = os.environ.copy()
    env["PERF_SCENARIO"] = scenario
    env["PERF_TIER"] = str(tier)
    env["PERF_FREEZE"] = "0"
    env["PERF_RUN_SECONDS"] = f"{run_s:.3f}"
    env["PERF_FONTS"] = str(FONTS)
    env["PERF_CHAT"] = str(CHAT)
    if app == "librewpf-native":
        env["PROGPU_WPF_RENDERER_MODE"] = "NativeMilWgpu"

    cmd = [str(exe)]
    if xvfb and sys.platform.startswith("linux") and not env.get("DISPLAY") and not env.get("WAYLAND_DISPLAY"):
        cmd = ["xvfb-run", "-a", "-s", "-screen 0 1920x1200x24"] + cmd

    t0 = time.monotonic()
    proc = subprocess.run(cmd, env=env, capture_output=True, text=True, timeout=timeout_s)
    wall = time.monotonic() - t0
    result = None
    for line in proc.stdout.splitlines():
        if line.startswith("PERF_RESULT "):
            result = json.loads(line[len("PERF_RESULT "):])
    if result is None:
        raise RuntimeError(
            f"{app} {scenario}:{tier} exited rc={proc.returncode} in {wall:.1f}s without PERF_RESULT.\n"
            f"STDOUT:\n{proc.stdout[-1500:]}\nSTDERR:\n{proc.stderr[-1500:]}"
        )
    result["app"] = app
    result["wall_s"] = round(wall, 3)
    return result


def summarize(legs: list[dict]) -> list[dict]:
    groups: dict[tuple[str, int, str], list[dict]] = {}
    for leg in legs:
        groups.setdefault((leg["scenario"], leg["tier"], leg["app"]), []).append(leg)
    rows = []
    for (sc, tier, app), items in sorted(groups.items()):
        rows.append({
            "scenario": f"{sc}:{tier}",
            "app": app,
            "n": len(items),
            "fps": round(statistics.median(x["fps"] for x in items), 2),
            "p50_ms": round(statistics.median(x["p50_ms"] for x in items), 2),
            "p95_ms": round(statistics.median(x["p95_ms"] for x in items), 2),
            "cpu_ms_per_frame": round(statistics.median(x["cpu_ms_per_frame"] for x in items), 2),
            "first_frame_s": round(statistics.median(x["first_frame_s"] for x in items), 3),
            "ram_mb": round(statistics.median(x["ram_mb"] for x in items), 1),
            "alloc_kb_per_frame": round(statistics.median(x["alloc_kb_per_frame"] for x in items), 1),
        })
    return rows


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--apps", default="librewpf")
    p.add_argument("--scenarios", default="gauntlet:16,wall:20,patchwork:17")
    p.add_argument("--rounds", type=int, default=3)
    p.add_argument("--run", type=float, default=10.0)
    p.add_argument("--timeout", type=float, default=180.0)
    p.add_argument("--config", default="Release")
    p.add_argument("--exe", action="append", default=[], help="Override executable path as app=/path/to/exe")
    p.add_argument("--xvfb", action="store_true", help="Wrap Linux runs with xvfb-run when headless")
    p.add_argument("--output", default="")
    args = p.parse_args()

    overrides = {}
    for item in args.exe:
        k, v = item.split("=", 1)
        overrides[k] = Path(v)

    apps = [a.strip() for a in args.apps.split(",") if a.strip()]
    scenarios = []
    for s in args.scenarios.split(","):
        name, tier = s.strip().split(":")
        scenarios.append((name, int(tier)))

    legs = []
    for r in range(args.rounds):
        order = apps[r % len(apps):] + apps[:r % len(apps)]
        for sc, tier in scenarios:
            for app in order:
                exe = overrides.get(app) or default_executable(app, args.config)
                print(f"[round {r + 1}/{args.rounds}] {app} {sc}:{tier} ({exe.name})...", flush=True)
                res = run_internal_leg(exe, app, sc, tier, args.run, args.timeout, args.xvfb)
                res["round"] = r + 1
                legs.append(res)
                print(
                    f"  -> fps={res['fps']:.2f} p50={res['p50_ms']:.2f}ms p95={res['p95_ms']:.2f}ms "
                    f"cpu={res['cpu_ms_per_frame']:.2f}ms/f ff={res['first_frame_s']:.2f}s "
                    f"ram={res['ram_mb']:.1f}MB alloc={res['alloc_kb_per_frame']:.1f}KB/f",
                    flush=True,
                )

    summary = summarize(legs)
    print("\n| Scenario | App | n | FPS | p50 ms | p95 ms | CPU ms/f | First Frame | RAM MB | Alloc KB/f |")
    print("|---|---|---:|---:|---:|---:|---:|---:|---:|---:|")
    for row in summary:
        print(
            f"| {row['scenario']} | {row['app']} | {row['n']} | {row['fps']:.2f} | "
            f"{row['p50_ms']:.2f} | {row['p95_ms']:.2f} | {row['cpu_ms_per_frame']:.2f} | "
            f"{row['first_frame_s']:.3f}s | {row['ram_mb']:.1f} | {row['alloc_kb_per_frame']:.1f} |"
        )

    if args.output:
        out_path = Path(args.output)
        out_path.parent.mkdir(parents=True, exist_ok=True)
        out_path.write_text(json.dumps({
            "machine": platform.node(),
            "platform": platform.platform(),
            "legs": legs,
            "summary": summary,
        }, indent=2) + "\n")
        print(f"\nSaved report to {out_path}")


if __name__ == "__main__":
    main()
