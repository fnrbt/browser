#!/usr/bin/env python3
import argparse
import os
import re
import statistics
import subprocess
import sys
import time
from pathlib import Path


COMPILE_RE = re.compile(
    r"\[compile-baseline-v4\].*?lower=(?P<lower>\d+)ms .*?emit=(?P<emit>\d+)ms "
    r"total=(?P<total>\d+)ms code=(?P<code>\d+) nodes=(?P<nodes>\d+).*?"
    r"words=(?P<words>\d+) unsupported=(?P<unsupported>\d+)"
)
PROFILE_RE = re.compile(
    r"\[compile-baseline-v4-profile\].*?rootCode=(?P<root>\d+) "
    r"nestedFns=(?P<nested_fns>\d+) nestedCode=(?P<nested_code>\d+).*?"
    r"totalCode=(?P<total_code>\d+)"
)
BENCH_RE = re.compile(r"^(?P<name>[A-Za-z0-9_.-]+): (?P<ms>\d+)ms result=(?P<result>.*)$")


def repo_root() -> Path:
    return Path(__file__).resolve().parents[1]


def median(values: list[float]) -> float:
    return float(statistics.median(values))


def pct_delta(old: float, new: float) -> float:
    if old == 0:
        return 0.0
    return (new - old) * 100.0 / old


def format_ms(value: float) -> str:
    if value == int(value):
        return f"{int(value)}ms"
    return f"{value:.1f}ms"


def mode_env(base: dict[str, str], mode: str) -> dict[str, str]:
    env = dict(base)
    env["JS_BASELINE_V3"] = "1"
    env["JS_BASELINE_V4"] = "1"
    env["JS_BASELINE_USE_JSIR"] = "1"
    env["JS_RUNTEST_RESET_WORLD"] = "1"
    if mode == "on":
        env["JS_BASELINE_V4_STACK_CACHE"] = "1"
    else:
        env.pop("JS_BASELINE_V4_STACK_CACHE", None)
    return env


def run_js(js_dll: Path, bench: Path, mode: str, timeout_s: int) -> tuple[dict[str, int], dict[str, str], dict[str, int], float]:
    env = mode_env(os.environ, mode)
    cmd = ["dotnet", str(js_dll), "--baseline-v4", "--run", str(bench)]
    started = time.perf_counter()
    proc = subprocess.run(
        cmd,
        cwd=repo_root(),
        env=env,
        text=True,
        stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT,
        timeout=timeout_s,
    )
    wall_ms = (time.perf_counter() - started) * 1000.0
    if proc.returncode != 0:
        sys.stderr.write(proc.stdout[-4000:])
        raise RuntimeError(f"{mode} run failed with exit code {proc.returncode}")

    compile_stats: dict[str, int] = {}
    bench_ms: dict[str, int] = {}
    results: dict[str, str] = {}
    for line in proc.stdout.splitlines():
        m = COMPILE_RE.search(line)
        if m:
            compile_stats = {k: int(v) for k, v in m.groupdict().items()}
            continue
        m = BENCH_RE.match(line)
        if m:
            name = m.group("name")
            bench_ms[name] = int(m.group("ms"))
            results[name] = m.group("result")

    if not compile_stats:
        raise RuntimeError(f"{mode} run did not print compile stats")
    if not bench_ms:
        raise RuntimeError(f"{mode} run did not print benchmark results")
    return bench_ms, results, compile_stats, wall_ms


def run_code_size(js_dll: Path, bench: Path, mode: str, timeout_s: int) -> dict[str, int]:
    env = mode_env(os.environ, mode)
    env["JS_BASELINE_V4_PROFILE"] = "1"
    cmd = ["dotnet", str(js_dll), "--baseline-v4", "--compile", str(bench)]
    proc = subprocess.run(
        cmd,
        cwd=repo_root(),
        env=env,
        text=True,
        stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT,
        timeout=timeout_s,
    )
    if proc.returncode != 0:
        sys.stderr.write(proc.stdout[-4000:])
        raise RuntimeError(f"{mode} code-size run failed with exit code {proc.returncode}")

    compile_stats: dict[str, int] = {}
    profile_stats: dict[str, int] = {}
    for line in proc.stdout.splitlines():
        m = COMPILE_RE.search(line)
        if m:
            compile_stats = {k: int(v) for k, v in m.groupdict().items()}
        m = PROFILE_RE.search(line)
        if m:
            profile_stats = {k: int(v) for k, v in m.groupdict().items()}

    if not compile_stats:
        raise RuntimeError(f"{mode} code-size run did not print compile stats")
    return {**compile_stats, **profile_stats}


def print_table(rows: list[tuple[str, str, str, str]]) -> None:
    widths = [0, 0, 0, 0]
    for row in rows:
        for i, cell in enumerate(row):
            widths[i] = max(widths[i], len(cell))
    for row in rows:
        print("  " + "  ".join(cell.rjust(widths[i]) if i else cell.ljust(widths[i]) for i, cell in enumerate(row)))


def main() -> int:
    root = repo_root()
    parser = argparse.ArgumentParser(description="Run the B4 stack-cache microbenchmark with flag off/on.")
    parser.add_argument("--samples", type=int, default=3, help="Samples per mode for runtime medians.")
    parser.add_argument("--timeout", type=int, default=240, help="Per-process timeout in seconds.")
    parser.add_argument("--bench", type=Path, default=root / "tests/bench/b4_stack_cache_micro.js")
    parser.add_argument("--js-dll", type=Path, default=root / "js/bin/Debug/net10.0/Js.dll")
    parser.add_argument("--skip-code-size", action="store_true", help="Skip compile-only code-size profiling.")
    args = parser.parse_args()

    bench = args.bench.resolve()
    js_dll = args.js_dll.resolve()
    if not bench.exists():
        raise FileNotFoundError(bench)
    if not js_dll.exists():
        raise FileNotFoundError(js_dll)

    code_size: dict[str, dict[str, int]] = {}
    if not args.skip_code_size:
        for mode in ("off", "on"):
            print(f"[code-size] mode={mode}", file=sys.stderr)
            code_size[mode] = run_code_size(js_dll, bench, mode, args.timeout)

    samples: dict[str, dict[str, list[int]]] = {"off": {}, "on": {}}
    compile_samples: dict[str, dict[str, list[int]]] = {
        "off": {"total": [], "emit": [], "code": [], "words": []},
        "on": {"total": [], "emit": [], "code": [], "words": []},
    }
    wall_samples: dict[str, list[float]] = {"off": [], "on": []}
    expected_results: dict[str, str] = {}

    for index in range(args.samples):
        for mode in ("off", "on"):
            print(f"[sample] {index + 1}/{args.samples} mode={mode}", file=sys.stderr)
            bench_ms, results, compile_stats, wall_ms = run_js(js_dll, bench, mode, args.timeout)
            wall_samples[mode].append(wall_ms)
            for key in compile_samples[mode]:
                compile_samples[mode][key].append(compile_stats[key])
            for name, value in bench_ms.items():
                samples[mode].setdefault(name, []).append(value)
                old_result = expected_results.setdefault(name, results[name])
                if old_result != results[name]:
                    raise RuntimeError(f"result mismatch for {name}: {old_result!r} vs {results[name]!r}")

    print()
    print(f"B4 stack-cache benchmark: {bench.relative_to(root)}")
    print(f"samples per mode: {args.samples}")

    if code_size:
        print()
        print("Compile-only code size:")
        rows = [("metric", "off", "on", "delta")]
        for key in ("total_code", "root", "nested_code", "nested_fns", "code", "words"):
            if key in code_size["off"] and key in code_size["on"]:
                off = code_size["off"][key]
                on = code_size["on"][key]
                rows.append((key, str(off), str(on), f"{on - off:+d} ({pct_delta(off, on):+.2f}%)"))
        print_table(rows)

    print()
    print("Run compile stats medians:")
    rows = [("metric", "off", "on", "delta")]
    for key in ("total", "emit", "code", "words"):
        off = median(compile_samples["off"][key])
        on = median(compile_samples["on"][key])
        suffix = "ms" if key in ("total", "emit") else ""
        rows.append((key, f"{off:.0f}{suffix}", f"{on:.0f}{suffix}", f"{on - off:+.0f} ({pct_delta(off, on):+.2f}%)"))
    off_wall = median(wall_samples["off"])
    on_wall = median(wall_samples["on"])
    rows.append(("process_wall", format_ms(off_wall), format_ms(on_wall), f"{on_wall - off_wall:+.1f}ms ({pct_delta(off_wall, on_wall):+.2f}%)"))
    print_table(rows)

    print()
    print("Runtime medians:")
    rows = [("benchmark", "off", "on", "delta")]
    for name in sorted(samples["off"]):
        off = median(samples["off"][name])
        on = median(samples["on"][name])
        rows.append((name, format_ms(off), format_ms(on), f"{on - off:+.1f}ms ({pct_delta(off, on):+.2f}%)"))
    print_table(rows)
    return 0


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except subprocess.TimeoutExpired as exc:
        sys.stderr.write(f"timeout after {exc.timeout}s: {' '.join(exc.cmd)}\n")
        raise SystemExit(124)
    except Exception as exc:
        sys.stderr.write(f"error: {exc}\n")
        raise SystemExit(1)
