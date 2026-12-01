"""Reproduce the five authorized native exception witnesses with the pinned interpreter."""
import argparse
from collections import Counter
import contextlib
import hashlib
import importlib.util
import json
import locale
from pathlib import Path
import sys
import sysconfig
import unittest


HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]


def load(name, path):
    spec = importlib.util.spec_from_file_location(name, path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def reference(path):
    path = Path(path).resolve()
    return {"path": str(path), "sha256": hashlib.sha256(path.read_bytes()).hexdigest()}


def run(source, output):
    policy_path = ROOT / "tests/ActualQualificationR40/five-exceptions.json"
    inventory_path = HERE / "inventory.frozen.json"
    pin = json.loads((ROOT / "config/source.json").read_text())
    policy = json.loads(policy_path.read_text())
    inventory = json.loads(inventory_path.read_text())
    gate = load("upstream_acceptance", policy_path.with_name("acceptance.py"))
    runner = load("upstream_inventory", HERE / "run_inventory.py")
    if (sys.version.split()[0] != pin["version"] or inventory["source_revision"] != pin["revision"]
            or not __debug__ or not sys.flags.isolated or not sys.flags.ignore_environment
            or sys.flags.utf8_mode != 0 or not sys.dont_write_bytecode
            or locale.setlocale(locale.LC_CTYPE) != "C.UTF-8"
            or sys.getfilesystemencoding() != "utf-8"
            or sysconfig.get_config_var("SIZEOF_WCHAR_T") != 4):
        raise RuntimeError("Expected the pinned, isolated native mode-0 control in C.UTF-8")
    rows = policy["exceptions"]
    expected = {row["case"]: row for row in rows}
    if (not policy["explicitUserAuthorization"] or len(rows) != len(expected)
            or set(expected) != gate.EXACT_IDS or not set(expected) <= set(inventory["required_cases"])):
        raise RuntimeError("Wrong authorized exception inventory")
    tests = []
    sources = {}
    for module_name in sorted({case.rsplit(".", 2)[0] for case in expected}):
        loader = unittest.TestLoader()
        module = importlib.import_module(module_name)
        loaded = list(runner.flatten(loader.loadTestsFromModule(module)))
        if loader.errors:
            raise RuntimeError("\n".join(loader.errors))
        for test in loaded:
            case = test.id()
            if case not in expected:
                continue
            detail = runner.case_detail(test)
            row = expected[case]
            method = runner.source_callable(getattr(type(test), test._testMethodName))
            method_path = Path(runner.inspect.getsourcefile(method)).resolve()
            actual_source = reference(method_path)
            if (not method_path.is_relative_to(source / "Lib")
                    or actual_source["sha256"] != row["sourceSha256"]
                    or (detail["source"], detail["method"], detail["declaring_class"], detail["expected_failure"])
                    != (row["methodSource"], row["method"], row["declaringClass"], row["expectedFailure"])):
                raise RuntimeError("Native exception source/method/decorator changed: " + case)
            tests.append(test)
            sources[case] = actual_source
    if Counter(test.id() for test in tests) != Counter(list(expected)):
        raise RuntimeError("Native exception loader membership or occurrence count changed")

    with output.with_suffix(".unittest.log").open("x") as stream, output.with_suffix(".journal.jsonl").open("x") as journal:
        def result_factory(*args, **kwargs):
            result = runner.CaseResult(*args, **kwargs)
            result.journal = journal
            return result

        result = unittest.TextTestRunner(verbosity=2, resultclass=result_factory, stream=stream).run(unittest.TestSuite(tests))
    if result.testsRun != len(expected) or Counter(row["case"] for row in result.cases) != Counter(list(expected)):
        raise RuntimeError("Native exception run did not complete each exact case")
    witnesses = []
    for actual in result.cases:
        case = actual["case"]
        row = expected[case]
        if (actual["status"] != row["status"] or actual.get("reason") != row.get("reason")
                or (row["expectedFailure"] and not actual.get("traceback"))):
            raise RuntimeError("Native exception status or reason changed: " + case)
        witnesses.append({"case": case, "nativeModeWitnesses": {"0": {
            "availability": "executed exact unchanged case", "originalSource": sources[case],
            "outcomes": [actual]}}})
    report = {
        "scope": "exact five native exception witnesses in mode 0",
        "executable": reference(sys.executable), "inventory": reference(inventory_path),
        "policy": reference(policy_path), "source_revision": pin["revision"],
        "interpreter": {"version": sys.version, "utf8_mode": sys.flags.utf8_mode,
                        "isolated": sys.flags.isolated, "ignore_environment": sys.flags.ignore_environment,
                        "locale": locale.setlocale(locale.LC_CTYPE),
                        "filesystem_encoding": sys.getfilesystemencoding()},
        "journal": reference(output.with_suffix(".journal.jsonl")),
        "witnesses": witnesses, "status": "passed",
    }
    with output.open("x") as stream:
        json.dump(report, stream, indent=2)
        stream.write("\n")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--source", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    output = args.output.resolve()
    work = output.parent / (output.stem + ".work")
    work.mkdir(parents=True)
    with contextlib.chdir(work):
        run(args.source.resolve(), output)
