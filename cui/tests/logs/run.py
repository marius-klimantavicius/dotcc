#!/usr/bin/env python3
"""Qualify public logs tokenizers and offscreen widgets against a native oracle."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import platform
import re
import shutil
import subprocess
import sys
import xml.etree.ElementTree as ET

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[2]
HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(ROOT.parent / "Scripts"))
from campaigns.recipes import helper


PICTURES = ("empty", "allwhite", "visible", "spaces", "tabs", "mixed", "utf8", "interior-tabs")
BASELINE_SNAPSHOTS = {
    *(f"{widget}-{case}" for widget in ("editor", "block") for case in PICTURES),
    *(f"{widget}-existing-{lang}" for widget in ("editor", "block") for lang in ("c", "json", "text", "plain")),
    *(f"{widget}-scroll-{state}" for widget in ("editor", "block") for state in ("top", "y", "xy", "clamped", "reset")),
    "editor-readonly-selection", "editor-readonly-all",
}
LEVELS = ("trace", "debug", "info", "information", "warn", "warning", "error", "critical", "fatal")
SEVERITY_SNAPSHOTS = {
    f"{widget}-severity-{theme}-{level}"
    for widget in ("editor", "block") for theme in ("light", "dark")
    for level in (*LEVELS, "info-tab", "info-mixed")
}
SNAPSHOTS = BASELINE_SNAPSHOTS | SEVERITY_SNAPSHOTS
BASELINE_TOKEN_CASES = {"empty", "spaces", "tabs", "allwhite", "visible", "indented", "mixed", "utf8",
                        "no-highlighting", "bounded-indent", "bounded-visible", "not-nul-terminated", "long-line"}
SEVERITY_TOKEN_CASES = {
    "level-trace", "level-debug", "level-info", "level-information", "level-warn", "level-warning", "level-error",
    "level-critical", "level-fatal", "separator-spaces", "separator-tabs", "separator-mixed", "level-end",
    "level-trailing-space", "message-utf8", "message-plain-syntax", "fraction-one", "fraction-two",
    "fraction-three", "fraction-four", "fraction-five", "fraction-six", "fraction-seven", "fraction-empty",
    "fraction-eight", "fraction-letter", "fraction-double-dot", "fraction-nonascii", "time-hour24",
    "time-minute60", "time-second60", "time-hour99", "time-minute99", "time-second99", "time-short-hour",
    "time-short-minute", "time-short-second", "time-bad-hour-digit", "time-bad-minute-digit",
    "time-bad-second-digit", "time-wrong-colons", "time-nonascii", "time-only", "time-only-separator",
    "time-zone", "time-date", "time-bracketed", "time-later", "time-newline-separator", "time-cr-separator",
    "time-vtab-separator", "time-nbsp-separator", "level-unknown", "level-prefix", "level-long-prefix",
    "level-suffix", "level-punctuation", "level-missing-delimiter", "level-nonascii-suffix",
    "level-newline-boundary", "level-cr-boundary", "level-vtab-boundary", "level-later-recognized",
    "continuation-space", "continuation-tab", "continuation-mixed", "continuation-stack", "bounded-empty",
    "bounded-negative", "bounded-time", "bounded-stamp", "bounded-delimiter", "bounded-fraction", "bounded-level",
    "bounded-level-end", "bounded-level-separator", "bounded-message-utf8", "bounded-nul-not-delimiter",
    *(f"alias-{level}-{form}" for level in LEVELS for form in ("lower", "upper", "mixed")),
}
TOKEN_CASES = BASELINE_TOKEN_CASES | SEVERITY_TOKEN_CASES
MIN_CHECKS = 4336  # Preserve the original regression's assertion floor.
EXISTING_LANGUAGES = {"<null>", "", "c", "cpp", "c++", "h", "js", "ts", "javascript", "typescript",
                      "python", "py", "rust", "rs", "go", "shell", "sh", "bash", "json", "sql", "text", "plain",
                      "unknown", "LOGS", "logsX"}
EXCLUDED = {"bin", "obj", "build", "artifacts", ".git", "__pycache__"}


def sha(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()


def validate_work(work, source, checkout=ROOT.parent):
    work, source, checkout = (Path(p).resolve() for p in (work, source, checkout))
    for protected in (checkout, source):
        if work.is_relative_to(protected) or protected.is_relative_to(work):
            raise ValueError("Work root must be external and disjoint from the checkout and upstream source")
    if work.exists() and (not work.is_dir() or any(work.iterdir())):
        raise ValueError("Use a new or empty work root; stale observations must not satisfy this suite")
    return work


def native_code(pristine, reference):
    """Rename definitions only. Upstream internal calls resolve to our wrapper.

    Use the acquired code.c, so any independently developed product override
    staging cannot become the logs oracle or leak its private marker here.
    """
    for name in ("lang_for", "tokenize", "tokenize_lang"):
        result = re.subn(rf"(?m)^(cui__lang|int) cui__{name}(\s*\()",
                         rf"\1 logs_reference_upstream_{name}\2", pristine)
        if result[1] != 1:
            raise ValueError(f"Expected one pristine cui__{name} definition, found {result[1]}")
        pristine = result[0]
    return pristine + "\n/* Independent native logs extension (test only). */\n" + reference


def product_identity(core):
    """Hash generated output AND authored/project inputs, not old DLL receipts."""
    core = Path(core).resolve()
    projects, files = set(), set()

    def visit(project):
        project = project.resolve()
        if project in projects:
            return
        if not project.is_file():
            raise ValueError(f"Missing product project: {project}")
        projects.add(project); files.add(project)
        # Imported common build settings are part of the current source
        # identity too (e.g. framework/unsafe settings inherited by GLFW).
        for parent in (project.parent, *project.parent.parents):
            for name in ("Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", "global.json", "NuGet.Config", "nuget.config"):
                candidate = parent / name
                if candidate.is_file():
                    files.add(candidate)
        tree = ET.parse(project)
        defaults = not any(n.tag == "EnableDefaultCompileItems" and n.text == "false" for n in tree.iter())
        if defaults:
            files.update(p for p in project.parent.rglob("*.cs")
                         if not EXCLUDED.intersection(p.relative_to(project.parent).parts))
        for node in tree.iter():
            value = node.get("Include")
            if not value or node.tag not in ("Compile", "ProjectReference"):
                continue
            if "$" in value or ";" in value:
                raise ValueError(f"Unevaluated product input in {project}: {value}")
            path = project.parent / value.replace("\\", "/")
            if node.tag == "ProjectReference":
                visit(path)
            elif "*" in value:
                # Product's current authored inputs use literal Includes. Fail
                # explicitly if a future format needs MSBuild evaluation.
                raise ValueError(f"Wildcard product Compile Include needs explicit evidence support: {value}")
            else:
                files.add(path.resolve())

    visit(core / "TranslatedCui.csproj")
    files.update(core.glob("*.json"))
    hashes = {os.path.relpath(p, ROOT.parent).replace(os.sep, "/"): sha(p) for p in sorted(files)}
    digest = hashlib.sha256(json.dumps(hashes, sort_keys=True).encode()).hexdigest()
    symbols = json.loads((core / "Dotcc.ManagedSymbols.json").read_text())
    return dict(sha256=digest, files=hashes, managed_symbols_owner=symbols.get("Owner"),
                managed_symbols_runtime_hash=symbols.get("RuntimeHash"))


def observations(transcript, directory):
    directory = Path(directory)
    summaries = re.findall(r"(?m)^(\d+) checks, (\d+) failed$", transcript)
    if len(summaries) != 1 or int(summaries[0][0]) < MIN_CHECKS or int(summaries[0][1]) or re.search(r"(?m)^FAIL", transcript):
        raise ValueError("Fixture did not report a complete passing assertion run")
    names = re.findall(r"(?m)^SNAP\t([^\n]+)$", transcript)
    if len(names) != len(SNAPSHOTS) or set(names) != SNAPSHOTS:
        raise ValueError("Fixture snapshot inventory is incomplete or duplicated")
    token_names = re.findall(r"(?m)^TOKENS\t([^\t]+)\t", transcript)
    if len(token_names) != len(TOKEN_CASES) or set(token_names) != TOKEN_CASES:
        raise ValueError("Fixture token case inventory is incomplete or duplicated")
    existing = re.findall(r"(?m)^EXISTING\t([^\t]*)\t([0-4])\t", transcript)
    expected = {(lang, str(line)) for lang in EXISTING_LANGUAGES for line in range(5)}
    if len(existing) != len(expected) or set(existing) != expected:
        raise ValueError("Fixture existing-language inventory is incomplete or duplicated")
    severity = re.findall(r"(?m)^SEVERITY\t([^\t]+)\tlevel-ink=(\d+)\tmessage-ink=(\d+)\toutside=0\tpalette=0$", transcript)
    if (len(severity) != len(SEVERITY_SNAPSHOTS) or {row[0] for row in severity} != SEVERITY_SNAPSHOTS
            or any(int(level) <= 10 or int(message) <= 10 for _, level, message in severity)):
        raise ValueError("Fixture severity palette/visibility assertions are incomplete or failing")
    if (not re.search(r"(?m)^SCROLL\teditor\txy-displacement-and-pixel-clamping$", transcript)
            or not re.search(r"(?m)^SCROLL\tblock\tmax=", transcript)
            or "EDIT\treadonly-copy=utf8-exact\tmutations=blocked\teditable-capacity=checked\n" not in transcript):
        raise ValueError("Fixture scrolling/clipboard/readonly controls are incomplete")
    if set(p.stem for p in directory.glob("*.rgba")) != SNAPSHOTS:
        raise ValueError("RGBA file inventory differs from the declared snapshots")
    pixels = {}
    for name in sorted(SNAPSHOTS):
        path = directory / (name + ".rgba")
        if path.stat().st_size != 480 * 240 * 4:
            raise ValueError(f"Incomplete RGBA buffer: {name}")
        pixels[path.name] = sha(path)
    return dict(checks=int(summaries[0][0]), snapshots=pixels,
                transcript_sha256=hashlib.sha256(transcript.encode()).hexdigest(),
                token_cases=len(token_names), severity_snapshots=len(severity), existing_language_lines=len(existing))


def compare(expected_text, actual_text, expected, actual):
    if actual_text != expected_text:
        raise AssertionError("Native/product observations differ (unmodified transcripts retained in logs)")
    if actual != expected:
        raise AssertionError("Native/product software pixels or assertion inventory differ")


def prepare(source, work, report):
    staged = work / "source"
    report["adaptations"] = helper(ROOT / "scripts/stage.py").stage(source, staged)
    helper(ROOT / "scripts/source_identity.py").stage_headers(ROOT, staged)
    fixture = staged / "dotcc/tests/logs/fixture.c"
    fixture.parent.mkdir(parents=True)
    shutil.copyfile(HERE / "fixture.c", fixture)
    code = source / "src/cui_code.c"
    (staged / "src/cui_code.c").write_text(native_code(code.read_text(), (HERE / "native-reference.c").read_text()))
    report["native_reference"] = dict(
        policy="independent bounded field-slice/table logs severity parser; whitespace-preserving plain fallback; original upstream fallback for every existing language",
        token_spans="plain timestamp plus delimiter; classified complete level; separate plain separator; plain visible message (omit empty spans)",
        severity_kinds=dict(trace=5, debug=5, info=6, information=6, warn=4, warning=4, error=7, critical=1, fatal=1),
        pristine_code_sha256=sha(code), staged_code_sha256=sha(staged / "src/cui_code.c"),
        compiled_into="private native libcui only; never translated or linked into the managed fixture")
    return staged, fixture


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--source", type=Path, required=True)
    parser.add_argument("--work-root", type=Path, required=True)
    parser.add_argument("--dotcc", type=Path)
    parser.add_argument("--form", choices=("raw", "processed", "all"), default="all")
    parser.add_argument("--mode", choices=("jit", "aot", "all"), default="all")
    parser.add_argument("--rid", choices=("linux-x64",), default="linux-x64")
    parser.add_argument("--prepare-only", action="store_true", help="Stage fixtures and record identities; execute no compiler/build/runtime")
    args = parser.parse_args(argv)
    source = args.source.resolve()
    try:
        work = validate_work(args.work_root, source)
    except ValueError as error:
        parser.error(str(error))
    if sys.platform != "linux" or platform.machine().lower() not in ("x86_64", "amd64"):
        parser.error("This native differential currently executes Linux x64; other targets remain unrun")
    if not args.prepare_only and (args.dotcc is None or not args.dotcc.resolve().is_file()):
        parser.error("Execution requires --dotcc pointing at the coordinator's current compiler DLL")
    if not (source / "src/cui_code.c").is_file():
        parser.error("--source must be an acquired CUI source tree")
    work.mkdir(parents=True, exist_ok=True)
    (work / "tmp").mkdir()
    env = dict(os.environ, TMPDIR=str(work / "tmp"), TMP=str(work / "tmp"), TEMP=str(work / "tmp"),
               PYTHONDONTWRITEBYTECODE="1", DOTNET_CLI_HOME=str(work / "dotnet-home"))
    forms = ("raw", "processed") if args.form == "all" else (args.form,)
    modes = ("jit", "aot") if args.mode == "all" else (args.mode,)
    cores = {form: ROOT / ("generated/TranslatedCui.Raw" if form == "raw" else "generated/TranslatedCui") for form in forms}
    report = dict(status="running", target=args.rid, other_targets="unrun", variants=[], commands=[],
                  requested_matrix=[dict(form=f, mode=m) for f in forms for m in modes],
                  configured_source=json.loads((ROOT / "config/source.json").read_text()),
                  fixture_inputs={p.name: sha(p) for p in (HERE / "fixture.c", HERE / "native-reference.c", HERE / "run.py")},
                  staging_inputs={p.name: sha(p) for p in (ROOT / "scripts/stage.py", ROOT / "scripts/source_identity.py", ROOT / "scripts/codegen.py")},
                  observed_source={name: sha(source / name) for name in ("src/cui_code.c", "src/cui_editor.c", "src/cui_internal.h", "include/cui/cui.h", "CMakeLists.txt")})

    def run(command, label, cwd=work):
        command = list(map(str, command))
        print("logs:", label, flush=True)
        log = work / "logs" / (label + ".log"); log.parent.mkdir(exist_ok=True)
        row = dict(label=label, command=command, status="running")
        report["commands"].append(row)
        with log.open("w") as output:
            try:
                completed = subprocess.run(command, cwd=cwd, env=env, stdout=output, stderr=subprocess.STDOUT, timeout=1800)
            except subprocess.TimeoutExpired:
                row.update(status="timeout"); raise
        row.update(exit_code=completed.returncode, status="passed" if not completed.returncode else "failed", log_sha256=sha(log))
        if completed.returncode:
            raise RuntimeError(f"{label} failed: {log}\n{log.read_text()[-8000:]}")
        return log.read_text()

    try:
        report["products"] = {form: product_identity(core) for form, core in cores.items()}
        if args.dotcc:
            report["compiler_sha256"] = sha(args.dotcc.resolve())
        staged, fixture = prepare(source, work, report)
        if args.prepare_only:
            report.update(status="prepared", runtime_qualification="unrun")
            print("PREPARED fixtures and identities only; native and managed matrix UNRUN", flush=True)
            return
        native_build = work / "native-build"
        run(["cmake", "-S", staged, "-B", native_build, "-DCMAKE_BUILD_TYPE=Release", "-DCUI_WITH_APP=OFF",
             "-DCUI_BUILD_TESTS=OFF", "-DCUI_BUILD_EXAMPLES=OFF", "-DCUI_TEXT_SHAPING=ON", "-DCUI_IMAGE_ALL_FORMATS=ON"], "native-configure")
        run(["cmake", "--build", native_build, "--parallel", "2"], "native-build")
        native = work / "native-logs"
        run(["cc", "-std=c99", "-DLOGS_NATIVE", "-DCUI_TEXT_SHAPING", "-DCUI_IMAGE_ALL_FORMATS", "-I", staged / "include",
             "-I", staged / "src", fixture, native_build / "libcui.a", "-lm", "-o", native], "native-link")
        native_out = work / "native"; native_out.mkdir()
        expected_text = run([native], "native-run", native_out)
        expected = observations(expected_text, native_out)
        report["native"] = dict(**expected, binary_sha256=sha(native), library_sha256=sha(native_build / "libcui.a"))
        for form, core in cores.items():
            output = work / (form + "-fixture")
            obj = work / (form + "-fixture.cs")
            run(["dotnet", args.dotcc.resolve(), fixture, "--emit=obj", "--source-root", staged,
                 "-std=c99", "-U_WIN32", "-U__APPLE__", "-DGLFW_INCLUDE_NONE", "-DCUI_TEXT_SHAPING", "-DCUI_IMAGE_ALL_FORMATS",
                 "-I", staged / "dotcc/include", "-I", staged / "include", "-I", staged / "src", "-o", obj], form + "-emit")
            run(["dotnet", args.dotcc.resolve(), obj, "--emit=managedlib",
                 *helper(ROOT / "scripts/codegen.py").link_flags(ROOT, "LogsRegression", "Logs.Tests"),
                 "--managed-reference", core / "Dotcc.ManagedSymbols.json", "-o", output], form + "-link")
            projects = list(output.glob("*.csproj"))
            if len(projects) != 1:
                raise RuntimeError("Fixture link did not produce exactly one project")
            project = projects[0]
            tree = ET.parse(project)
            ET.SubElement(ET.SubElement(tree.getroot(), "PropertyGroup"), "OutputType").text = "Exe"
            ET.SubElement(ET.SubElement(tree.getroot(), "ItemGroup"), "ProjectReference", Include=str(core / "TranslatedCui.csproj"))
            tree.write(project, encoding="unicode")
            (output / "Entry.cs").write_text("internal static class Entry { static int Main() => Logs.Tests.LogsRegression.main(); }\n")
            for mode in modes:
                label = form + "-" + mode
                row = dict(form=form, mode=mode, status="running", product_identity=report["products"][form]["sha256"])
                report["variants"].append(row)
                binary_out = work / (label + "-bin")
                cmd = ["dotnet", "publish" if mode == "aot" else "build", project, "-c", "Release", "--artifacts-path",
                       work / (label + "-artifacts"), "-m:1", "--nologo", "-o", binary_out]
                if mode == "aot":
                    cmd += ["-r", args.rid, "-p:PublishAot=true"]
                run(cmd, label + "-build")
                directory = work / label; directory.mkdir()
                binary = binary_out / (project.stem if mode == "aot" else project.stem + ".dll")
                command = [binary] if mode == "aot" else ["dotnet", binary]
                actual_text = run(command, label + "-run", directory)
                actual = observations(actual_text, directory)
                compare(expected_text, actual_text, expected, actual)
                if product_identity(core) != report["products"][form]:
                    raise RuntimeError(f"{form} product inputs changed during qualification")
                row.update(status="passed", **actual, binary_sha256=sha(binary),
                           core_assembly_sha256=sha(binary_out / "TranslatedCui.dll") if mode == "jit" else None)
        for form, core in cores.items():
            if product_identity(core) != report["products"][form]:
                raise RuntimeError(f"{form} product inputs changed before the matrix completed")
        if sha(args.dotcc.resolve()) != report["compiler_sha256"]:
            raise RuntimeError("Compiler changed during qualification")
        report["status"] = "passed"
        print(f"PASS native + {len(report['variants'])} product variants; {expected['checks']} assertions and {len(SNAPSHOTS)} exact RGBA snapshots each", flush=True)
    except Exception as error:
        report.update(status="failed", error=str(error))
        for row in report["variants"]:
            if row["status"] == "running":
                row["status"] = "failed"
        raise
    finally:
        (work / "evidence.json").write_text(json.dumps(report, indent=2) + "\n")


if __name__ == "__main__":
    main()
