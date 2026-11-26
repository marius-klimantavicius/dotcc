#!/usr/bin/env python3
"""Replay real grid input against native C and raw/processed product references."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import xml.etree.ElementTree as ET

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT.parent / "Scripts"))
from campaigns.recipes import helper


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--source", type=Path, required=True)
    parser.add_argument("--work-root", type=Path, required=True)
    parser.add_argument("--dotcc", type=Path, required=True)
    parser.add_argument("--form", choices=("raw", "processed", "all"), default="all")
    parser.add_argument("--mode", choices=("jit", "aot", "all"), default="jit")
    args = parser.parse_args()
    work = args.work_root.resolve()
    if sys.platform != "linux":
        parser.error("The native differential currently requires Linux; Windows remains unrun")
    if work.is_relative_to(ROOT.parent) or work.is_relative_to(args.source.resolve()):
        parser.error("Select disposable external storage outside the checkout and source")
    work.mkdir(parents=True, exist_ok=True)
    (work / "tmp").mkdir(exist_ok=True)
    env = dict(os.environ, TMPDIR=str(work / "tmp"), TEMP=str(work / "tmp"), TMP=str(work / "tmp"),
               PYTHONDONTWRITEBYTECODE="1")
    report = dict(status="running", windows="unrun", variants=[], commands=[],
                  fixture_sha256=sha(ROOT / "tests/grid/fixture.c"), compiler_sha256=sha(args.dotcc),
                  source=json.loads((ROOT / "config/source.json").read_text()))

    def run(command, label, cwd=work):
        command = list(map(str, command))
        print("grid:", label, flush=True)
        log = work / "logs" / (label + ".log")
        log.parent.mkdir(parents=True, exist_ok=True)
        with log.open("w") as output:
            result = subprocess.run(command, cwd=cwd, env=env, stdout=output, stderr=subprocess.STDOUT, timeout=1800)
        report["commands"].append(dict(label=label, command=command, exit_code=result.returncode))
        if result.returncode:
            raise RuntimeError(f"{label} failed: {log}\n{log.read_text()[-8000:]}")
        return log.read_text()

    try:
        staged = work / "source"
        report["adaptations"] = helper(ROOT / "scripts/stage.py").stage(args.source, staged)
        helper(ROOT / "scripts/source_identity.py").stage_headers(ROOT, staged)
        fixture = staged / "dotcc/tests/grid/fixture.c"
        fixture.parent.mkdir(parents=True)
        shutil.copyfile(ROOT / "tests/grid/fixture.c", fixture)
        report["staged_grid_sha256"] = sha(staged / "src/cui_grid.c")
        native_build = work / "native-build"
        run(["cmake", "-S", staged, "-B", native_build, "-DCMAKE_BUILD_TYPE=Release", "-DCUI_WITH_APP=OFF",
             "-DCUI_BUILD_TESTS=OFF", "-DCUI_BUILD_EXAMPLES=OFF", "-DCUI_TEXT_SHAPING=ON", "-DCUI_IMAGE_ALL_FORMATS=ON"], "native-configure")
        run(["cmake", "--build", native_build, "--parallel", "2"], "native-build")
        native = work / "native-grid"
        run(["cc", "-std=c99", "-DGRID_NATIVE", "-DCUI_TEXT_SHAPING", "-DCUI_IMAGE_ALL_FORMATS",
             "-I", staged / "include", "-I", staged / "src", fixture, native_build / "libcui.a", "-lm", "-o", native], "native-link")
        native_out = work / "native"; native_out.mkdir()
        expected = run([native], "native-run", native_out)
        match = re.search(r"(\d+) checks, 0 failed", expected)
        if not match:
            raise RuntimeError("Native oracle did not report passing assertions")
        report["checks_per_variant"] = int(match[1])
        images = {p.name: sha(p) for p in native_out.glob("*.rgba")}
        if len(images) < 12:
            raise RuntimeError("Native oracle snapshot inventory incomplete")
        report["pixels"] = images
        forms = ("raw", "processed") if args.form == "all" else (args.form,)
        modes = ("jit", "aot") if args.mode == "all" else (args.mode,)
        for form in forms:
            core = ROOT / ("generated/TranslatedCui.Raw" if form == "raw" else "generated/TranslatedCui")
            output = work / form
            obj = work / (form + "-fixture.cs")
            run(["dotnet", args.dotcc, fixture, "--emit=obj", "--source-root", staged,
                 "-std=c99", "-U_WIN32", "-U__APPLE__", "-DGLFW_INCLUDE_NONE", "-DCUI_TEXT_SHAPING",
                 "-DCUI_IMAGE_ALL_FORMATS", "-I", staged / "dotcc/include", "-I", staged / "include", "-I", staged / "src",
                 "-o", obj], form + "-emit")
            run(["dotnet", args.dotcc, obj, "--emit=managedlib",
                 *helper(ROOT / "scripts/codegen.py").link_flags(ROOT, "GridRegression", "Grid.Tests"),
                 "--managed-reference", core / "Dotcc.ManagedSymbols.json", "-o", output], form + "-link")
            project = next(output.glob("*.csproj"))
            tree = ET.parse(project)
            ET.SubElement(ET.SubElement(tree.getroot(), "PropertyGroup"), "OutputType").text = "Exe"
            ET.SubElement(ET.SubElement(tree.getroot(), "ItemGroup"), "ProjectReference", Include=str(core / "TranslatedCui.csproj"))
            tree.write(project, encoding="unicode")
            (output / "Entry.cs").write_text("internal static class Entry { static int Main() => Grid.Tests.GridRegression.main(); }\n")
            product_hashes = {p.name: sha(p) for p in sorted(core.iterdir()) if p.suffix in (".cs", ".json", ".csproj")}
            for mode in modes:
                label = form + "-" + mode
                artifacts = work / (label + "-artifacts")
                binary_out = work / (label + "-bin")
                cmd = ["dotnet", "publish" if mode == "aot" else "build", project, "-c", "Release",
                       "--artifacts-path", artifacts, "-m:1", "--nologo", "-o", binary_out]
                if mode == "aot": cmd += ["-r", "linux-x64", "-p:PublishAot=true"]
                run(cmd, label + "-build")
                directory = work / label; directory.mkdir()
                command = [binary_out / project.stem] if mode == "aot" else ["dotnet", binary_out / (project.stem + ".dll")]
                observed = run(command, label + "-run", directory)
                if observed != expected:
                    raise AssertionError(f"{label}: native/managed observations differ")
                actual_images = {p.name: sha(p) for p in directory.glob("*.rgba")}
                if actual_images != images:
                    raise AssertionError(f"{label}: native/managed software pixels differ")
                report["variants"].append(dict(form=form, mode=mode, status="passed", checks=int(match[1]),
                                                exact_pixel_snapshots=len(images), product_hashes=product_hashes))
        report["status"] = "passed"
    except Exception as error:
        report.update(status="failed", error=str(error))
        raise
    finally:
        (work / "evidence.json").write_text(json.dumps(report, indent=2) + "\n")
    print(f"PASS native + {len(report['variants'])} managed variants; {report['checks_per_variant']} assertions and {len(images)} exact RGBA snapshots each", flush=True)


if __name__ == "__main__":
    main()
