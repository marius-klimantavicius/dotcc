"""Guarded fallback staging contracts; no compiler, generation or builds."""
import copy
import hashlib
import importlib.util
import json
from pathlib import Path
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location("log_language", ROOT / "scripts/log_language.py")
logs = importlib.util.module_from_spec(spec)
spec.loader.exec_module(logs)
CONFIG = json.loads((ROOT / "config/log-language.json").read_text())


class LogLanguageStagingTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory(prefix="cui-log-language-")
        self.addCleanup(temporary.cleanup)
        self.base = Path(temporary.name)
        self.campaign = self.base / "campaign"
        (self.campaign / "config").mkdir(parents=True)
        self.source = self.base / "source"
        (self.source / "src").mkdir(parents=True)
        self.destination = self.source / "src/cui_logs_upstream.c"
        self.config = copy.deepcopy(CONFIG)
        anchors = self.config["sourceAnchors"]
        # Synthetic bodies deliberately contain no copied upstream lexer. The
        # test's local selector fingerprint isolates the adaptation's guards.
        self.selector = anchors["selector"] + "    cui__lang l = {0}; return l;\n}\n\n"
        self.config["selectorSha256"] = hashlib.sha256(self.selector.encode()).hexdigest()
        self.preamble = ("/* unrelated source comment */\n" + anchors["include"] + anchors["tokenEnum"] +
                         self.selector + anchors["selectorEnd"] + "    return false;\n}\n" +
                         "static bool cui__ident_start(char c) { return false; }\n" +
                         "static bool cui__ident_char(char c) { return false; }\n" +
                         anchors["tokenizer"] + "    return 0;\n}\n\n")
        self.code = self.preamble + anchors["end"] + "    /* widget code must not be copied */\n}\n"
        self.header = "/* unrelated header comment */\n" + "".join(self.config["headerAnchors"].values())
        self.seed()

    def seed(self, code=None, header=None):
        self.destination.unlink(missing_ok=True)
        (self.campaign / "config/log-language.json").write_text(json.dumps(self.config))
        (self.source / "src/cui_code.c").write_text(self.code if code is None else code)
        (self.source / "src/cui_internal.h").write_text(self.header if header is None else header)

    def stage(self):
        return logs.stage(self.campaign, self.source)

    def test_stages_exact_preamble_with_only_two_function_macros_and_relative_evidence(self):
        original = {name: (self.source / name).read_bytes() for name in ("src/cui_code.c", "src/cui_internal.h")}
        path, evidence = self.stage()
        self.assertEqual(path, self.destination)
        text = path.read_text()
        expected = ("/* Guarded upstream tokenizer preamble; see config/log-language.json. */\n"
                    "#define cui__lang_for cui__logs_upstream_lang_for\n"
                    "#define cui__tokenize cui__logs_upstream_tokenize\n" + self.preamble +
                    "\n#undef cui__lang_for\n#undef cui__tokenize\n")
        self.assertEqual(text, expected)
        self.assertNotIn(self.config["sourceAnchors"]["end"], text)
        self.assertNotIn(str(self.base), text + json.dumps(evidence))
        self.assertEqual(evidence["file"], "src/cui_logs_upstream.c")
        self.assertEqual(evidence["source"], "src/cui_code.c")
        self.assertEqual(evidence["sha256"], hashlib.sha256(path.read_bytes()).hexdigest())
        self.assertEqual(evidence["preamble_sha256"], hashlib.sha256(self.preamble.encode()).hexdigest())
        for name, content in original.items():
            self.assertEqual((self.source / name).read_bytes(), content)
        self.assertEqual(self.stage(), (path, evidence), "Repeated staging must be deterministic")

    def test_every_missing_or_duplicated_source_anchor_fails_before_writing(self):
        for label, anchor in CONFIG["sourceAnchors"].items():
            for replacement in ("", anchor + anchor):
                with self.subTest(anchor=label, duplicate=bool(replacement)):
                    self.seed(code=self.code.replace(anchor, replacement))
                    with self.assertRaisesRegex(RuntimeError, "Expected one logs fallback anchor"):
                        self.stage()
                    self.assertFalse(self.destination.exists())

    def test_every_missing_or_duplicated_header_contract_fails_before_writing(self):
        for label, anchor in CONFIG["headerAnchors"].items():
            for replacement in ("", anchor + anchor):
                with self.subTest(anchor=label, duplicate=bool(replacement)):
                    self.seed(header=self.header.replace(anchor, replacement))
                    with self.assertRaisesRegex(RuntimeError, "Expected one logs fallback anchor"):
                        self.stage()
                    self.assertFalse(self.destination.exists())

    def test_reordered_layout_rejected_even_when_every_anchor_is_unique(self):
        enum = self.config["sourceAnchors"]["tokenEnum"]
        self.seed(code=enum + self.code.replace(enum, ""))
        with self.assertRaisesRegex(RuntimeError, "preamble layout"):
            self.stage()

    def test_changed_selector_requires_review_of_reserved_marker_invariant(self):
        self.seed(code=self.code.replace("cui__lang l = {0};", "cui__lang l = {0}; l.plain = l.no_caps_types = true;"))
        with self.assertRaisesRegex(RuntimeError, "marker invariant needs review"):
            self.stage()
        self.assertFalse(self.destination.exists())

    def test_missing_duplicate_or_new_preamble_function_rejected(self):
        old = "static bool cui__ident_start(char c) { return false; }\n"
        for replacement in ("", old + old, old + "static void new_helper(void) {}\n",
                            old.replace("cui__ident_start", "renamed_helper")):
            with self.subTest(replacement=replacement):
                self.seed(code=self.code.replace(old, replacement))
                with self.assertRaisesRegex(RuntimeError, "function inventory"):
                    self.stage()

    def test_additional_call_to_overridden_symbol_requires_review(self):
        self.seed(code=self.code.replace("    return 0;", "    return cui__tokenize(L, json, s, n, in_block, out, cap);"))
        with self.assertRaisesRegex(RuntimeError, "only the original cui__tokenize definition"):
            self.stage()

    def test_existing_alternate_symbol_in_source_or_header_rejected(self):
        for name in logs.RENAMES.values():
            for target in ("code", "header"):
                with self.subTest(name=name, target=target):
                    self.seed(**{target: getattr(self, target) + "\nint " + name + "(void);\n"})
                    with self.assertRaisesRegex(RuntimeError, "alternate name already exists"):
                        self.stage()

    def test_guard_failure_preserves_existing_staged_output(self):
        self.stage()
        before = self.destination.read_bytes()
        code = self.source / "src/cui_code.c"
        code.write_text(self.code.replace("cui__lang l = {0};", "cui__lang l = {1};"))
        with self.assertRaisesRegex(RuntimeError, "marker invariant"):
            self.stage()
        self.assertEqual(self.destination.read_bytes(), before)

    def test_different_existing_output_is_never_clobbered(self):
        self.destination.write_text("/* user-owned collision */\n")
        with self.assertRaisesRegex(RuntimeError, "Refusing to replace"):
            self.stage()
        self.assertEqual(self.destination.read_text(), "/* user-owned collision */\n")

    def test_unrelated_edits_and_tokenizer_body_changes_are_not_whole_file_pinned(self):
        code = self.code.replace("    return 0;", "    return 1; /* upstream lexer update */")
        self.seed(code="/* local change */\n" + code + "\n/* changed later widget */\n",
                  header=self.header + "\n/* local header change */\n")
        path, _ = self.stage()
        self.assertIn("/* upstream lexer update */", path.read_text())
        self.assertNotIn("/* changed later widget */", path.read_text())

    def test_windows_newlines_produce_identical_source_and_evidence(self):
        path, evidence = self.stage()
        before = path.read_bytes()
        self.destination.unlink()
        for name in ("src/cui_code.c", "src/cui_internal.h"):
            file = self.source / name
            file.write_bytes(file.read_bytes().replace(b"\n", b"\r\n"))
        path, actual_evidence = self.stage()
        self.assertEqual(path.read_bytes(), before)
        self.assertEqual(actual_evidence, evidence)


if __name__ == "__main__":
    unittest.main()
