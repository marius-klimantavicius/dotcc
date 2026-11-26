"""Runner contract tests. No compiler, .NET build, rendering or service access."""
import importlib.util
import json
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

spec = importlib.util.spec_from_file_location("logs_runner", Path(__file__).with_name("run.py"))
runner = importlib.util.module_from_spec(spec)
spec.loader.exec_module(runner)


class RunnerTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory(prefix="logs-runner-", dir=os.environ.get("TMPDIR"))
        self.addCleanup(self.temporary.cleanup)
        self.root = Path(self.temporary.name)

    def test_work_root_rejects_overlap_in_both_directions_and_symlink(self):
        checkout = self.root / "checkout"; checkout.mkdir()
        source = self.root / "source"; source.mkdir()
        for work in (checkout, checkout / "outputs", source, source / "build", self.root):
            with self.subTest(work=work), self.assertRaises(ValueError):
                runner.validate_work(work, source, checkout)
        link = self.root / "link"
        link.symlink_to(checkout, target_is_directory=True)
        with self.assertRaises(ValueError):
            runner.validate_work(link / "outputs", source, checkout)
        external = self.root / "external"
        self.assertEqual(external, runner.validate_work(external, source, checkout))

    def test_work_root_refuses_stale_evidence(self):
        work = self.root / "work"; work.mkdir()
        (work / "evidence.json").write_text("{}")
        with self.assertRaisesRegex(ValueError, "stale"):
            runner.validate_work(work, self.root / "source", self.root / "checkout")

    def test_native_patch_changes_only_definitions_and_guards_anchors(self):
        pristine = """cui__lang cui__lang_for(const char *lang) { return l; }
int cui__tokenize(const cui__lang *L) { return 0; }
int cui__tokenize_lang(const char *lang) { return cui__tokenize(&cui__lang_for(lang)); }
"""
        reference = "/* independent native reference */"
        patched = runner.native_code(pristine, reference)
        self.assertIn("cui__tokenize(&cui__lang_for(lang))", patched)
        self.assertIn("int logs_reference_upstream_tokenize_lang(", patched)
        self.assertTrue(patched.endswith(reference))
        self.assertNotIn("logs_reference_upstream", pristine)
        for invalid in ("", pristine + pristine, pristine.replace("int cui__tokenize(", "int missing(")):
            with self.subTest(pristine=invalid), self.assertRaises(ValueError):
                runner.native_code(invalid, reference)

    def test_product_identity_tracks_authored_dependency_and_ignores_build_outputs(self):
        core = self.root / "core"; core.mkdir()
        authored = self.root / "authored"; authored.mkdir()
        (core / "TranslatedCui.csproj").write_text('<Project><ItemGroup><Compile Include="../authored/Logs.cs"/><ProjectReference Include="../authored/Host.csproj"/></ItemGroup></Project>')
        (core / "Cui.cs").write_text("generated")
        (core / "Dotcc.ManagedSymbols.json").write_text(json.dumps(dict(Owner="Managed.Forms.Cui", RuntimeHash="current")))
        (authored / "Host.csproj").write_text("<Project/>")
        (authored / "Logs.cs").write_text("first implementation")
        first = runner.product_identity(core)
        (authored / "Logs.cs").write_text("changed implementation")
        second = runner.product_identity(core)
        self.assertNotEqual(first["sha256"], second["sha256"])
        for directory in (core / "obj", authored / "bin"):
            directory.mkdir(); (directory / "Generated.cs").write_text("build output")
        self.assertEqual(second, runner.product_identity(core))

    def complete_observations(self):
        lines = ["10000 checks, 0 failed"]
        lines += [f"SNAP\t{name}" for name in sorted(runner.SNAPSHOTS)]
        lines += [f"TOKENS\t{name}\tbytes=1\ttokens=1" for name in sorted(runner.TOKEN_CASES)]
        lines += [f"EXISTING\t{lang}\t{line}\t0" for lang in sorted(runner.EXISTING_LANGUAGES) for line in range(5)]
        lines += [f"SEVERITY\t{name}\tlevel-ink=80\tmessage-ink=120\toutside=0\tpalette=0" for name in sorted(runner.SEVERITY_SNAPSHOTS)]
        lines += ["SCROLL\teditor\txy-displacement-and-pixel-clamping", "SCROLL\tblock\tmax=100,1000",
                  "EDIT\treadonly-copy=utf8-exact\tmutations=blocked\teditable-capacity=checked"]
        # Sparse files avoid storing synthetic pixel buffers in contract tests.
        for name in runner.SNAPSHOTS:
            with (self.root / (name + ".rgba")).open("wb") as stream:
                stream.truncate(480 * 240 * 4)
        return "\n".join(lines) + "\n"

    def test_evidence_requires_exact_case_inventory_and_complete_pixels(self):
        transcript = self.complete_observations()
        report = runner.observations(transcript, self.root)
        self.assertEqual((36, 13), (len(runner.BASELINE_SNAPSHOTS), len(runner.BASELINE_TOKEN_CASES)))
        self.assertEqual((80, 118, 44, 125), (len(report["snapshots"]), report["token_cases"], report["severity_snapshots"], report["existing_language_lines"]))
        invalid = (transcript.replace("0 failed", "1 failed"), transcript + "FAIL unexpected\n",
                   transcript.replace("SNAP\teditor-spaces\n", ""), transcript + "SNAP\teditor-spaces\n",
                   transcript.replace("TOKENS\tutf8\t", "TOKENS\twrong\t"),
                   transcript.replace("EXISTING\tjson\t3\t0\n", ""),
                   transcript.replace("10000 checks", "4335 checks"))
        for text in invalid:
            with self.subTest(text=text[-80:]), self.assertRaises(ValueError):
                runner.observations(text, self.root)
        path = self.root / "editor-spaces.rgba"
        path.write_bytes(b"short")
        with self.assertRaisesRegex(ValueError, "Incomplete RGBA"):
            runner.observations(transcript, self.root)

    def test_evidence_requires_both_themes_all_alias_palettes_and_visible_message(self):
        transcript = self.complete_observations()
        severity = "SEVERITY\tblock-severity-dark-information\tlevel-ink=80\tmessage-ink=120\toutside=0\tpalette=0\n"
        self.assertIn(severity, transcript)
        invalid = (transcript.replace(severity, ""), transcript + severity,
                   transcript.replace(severity, severity.replace("dark", "wrong")),
                   transcript.replace("message-ink=120", "message-ink=0"),
                   transcript.replace("level-ink=80", "level-ink=0"),
                   transcript.replace("outside=0", "outside=1"),
                   transcript.replace("palette=0", "palette=1"))
        for text in invalid:
            with self.subTest(text=text[-80:]), self.assertRaisesRegex(ValueError, "severity"):
                runner.observations(text, self.root)

    def test_evidence_retains_scrolling_clipboard_and_readonly_controls(self):
        transcript = self.complete_observations()
        for line in ("SCROLL\teditor\txy-displacement-and-pixel-clamping\n", "SCROLL\tblock\tmax=100,1000\n",
                     "EDIT\treadonly-copy=utf8-exact\tmutations=blocked\teditable-capacity=checked\n"):
            with self.subTest(line=line), self.assertRaisesRegex(ValueError, "controls"):
                runner.observations(transcript.replace(line, ""), self.root)

    def test_comparison_rejects_pixel_changes_and_any_transcript_change(self):
        runner.compare("expected", "expected", {"pixel": "a"}, {"pixel": "a"})
        with self.assertRaisesRegex(AssertionError, "observations differ"):
            runner.compare("expected", "expected\n", {}, {})
        with self.assertRaisesRegex(AssertionError, "pixels"):
            runner.compare("expected", "expected", {"pixel": "a"}, {"pixel": "b"})

    def test_prepare_only_never_invokes_a_build_or_reports_runtime_pass(self):
        source = self.root / "source"
        for name in ("src/cui_code.c", "src/cui_editor.c", "src/cui_internal.h", "include/cui/cui.h", "CMakeLists.txt"):
            path = source / name; path.parent.mkdir(parents=True, exist_ok=True); path.write_text("fixture source")
        work = self.root / "work"
        with patch.object(runner, "product_identity", return_value={"sha256": "test-only"}), \
             patch.object(runner, "prepare", return_value=(work / "source", work / "fixture.c")) as prepare, \
             patch.object(runner.subprocess, "run", side_effect=AssertionError("Preparation invoked a process")):
            runner.main(["--source", str(source), "--work-root", str(work), "--prepare-only"])
        prepare.assert_called_once()
        evidence = json.loads((work / "evidence.json").read_text())
        self.assertEqual("prepared", evidence["status"])
        self.assertEqual("unrun", evidence["runtime_qualification"])
        self.assertEqual([], evidence["commands"])
        self.assertEqual([], evidence["variants"])


if __name__ == "__main__":
    unittest.main()
