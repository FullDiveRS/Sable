#!/usr/bin/env python3
"""Run the Sable test suite on 32-bit targets through the in-house simulators.

The sandbox host cannot execute i386/ARM32 ELF binaries directly, so the
artifacts are executed by scripts/i386_sim.py / scripts/a32_sim.py and the
simulator's exit code is compared with the "// expect NN" line in each case.

Usage: run_sim.py [--arch i386|arm32] [--sablec PATH] [--cases GLOB]
"""
import argparse
import glob
import os
import re
import subprocess
import sys
import shutil

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)


def build_one(sablec, case, out, arch):
    r = subprocess.run([sablec, "build", case, "-o", out, "--arch", arch],
                       capture_output=True, text=True)
    return r.returncode == 0 and os.path.exists(out), r.stderr


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--arch", default="i386", choices=["i386", "arm32"])
    ap.add_argument("--sablec", default="/tmp/t/sablec.dll")
    ap.add_argument("--cases", default=os.path.join(ROOT, "tests", "cases", "*.sable"))
    ap.add_argument("--sim", default=None, help="simulator path override")
    ap.add_argument("--timeper", type=int, default=300)
    args = ap.parse_args()

    sim = args.sim or os.path.join(ROOT, "scripts", ("i386_sim.py" if args.arch == "i386" else "a32_sim.py"))
    dotnet = os.environ.get("DOTNET_ROOT", "") + "/dotnet"
    runner = [dotnet, args.sablec] if args.sablec.endswith(".dll") else [args.sablec]

    files = sorted(f for f in glob.glob(args.cases) if "KNOWN-BUG" not in open(f).read())
    # the .sableproj smoke test is covered by run.sh on the native target
    passed = failed = 0
    for case in files:
        name = os.path.basename(case)
        want_m = re.match(r"//\s*expect\s+(\d+)", open(case).readline())
        if not want_m:
            continue
        want = int(want_m.group(1))
        out = f"/tmp/sable_sim_{args.arch}_{name.replace('.sable','')}"
        for extra in (out, out + ".map", out + ".patches"):
            if os.path.exists(extra):
                os.remove(extra)
        r = subprocess.run(runner + ["build", case, "-o", out, "--arch", args.arch],
                           capture_output=True, text=True)
        ok = r.returncode == 0 and os.path.exists(out)
        if not ok:
            print(f"FAIL(build) {name}")
            failed += 1
            continue
        try:
            r = subprocess.run([sys.executable, sim, out], capture_output=True,
                               text=True, timeout=args.timeper)
            got = r.returncode
            serr = r.stderr.strip().splitlines()[-1] if r.stderr.strip() else ""
        except subprocess.TimeoutExpired:
            got, serr = "timeout", ""
        if got == want:
            print(f"ok   {name} ({got})")
            passed += 1
        else:
            print(f"FAIL {name} got={got} want={want} {serr}")
            failed += 1
        for extra in (out, out + ".map", out + ".patches"):
            if os.path.exists(extra):
                os.remove(extra)
    print(f"passed {passed}, failed {failed} [{args.arch}]")
    sys.exit(1 if failed else 0)


if __name__ == "__main__":
    main()
