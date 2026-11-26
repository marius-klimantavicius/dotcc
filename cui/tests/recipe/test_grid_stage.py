"""The grid repair must reject every missing/ambiguous local anchor."""
import ast
import importlib.util
from pathlib import Path
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location("grid_stage_contract", ROOT / "scripts/stage.py")
stage = importlib.util.module_from_spec(spec)
spec.loader.exec_module(stage)


class GridAdaptationContracts(unittest.TestCase):
    def test_all_local_anchors_are_guarded_and_unrelated_edits_are_accepted(self):
        tree = ast.parse((ROOT / "scripts/stage.py").read_text())
        function = next(n for n in tree.body if isinstance(n, ast.FunctionDef) and n.name == "adapt_grid")
        anchors = [(ast.literal_eval(n.args[0]), ast.literal_eval(n.args[1])) for n in ast.walk(function)
                   if isinstance(n, ast.Call) and isinstance(n.func, ast.Name) and n.func.id == "replace"]
        self.assertGreater(len(anchors), 5)
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)

            def seed():
                for file in {file for file, _ in anchors}:
                    path = root / file
                    path.parent.mkdir(parents=True, exist_ok=True)
                    path.write_text("/* unrelated local edit */\n" + "\n".join(a for f, a in anchors if f == file))

            seed()
            self.assertEqual(len(stage.adapt_grid(root)), len(anchors))
            for file in {file for file, _ in anchors}:
                self.assertTrue((root / file).read_text().startswith("/* unrelated local edit */"))
            for file, anchor in anchors:
                for replacement in ("", anchor + anchor):
                    with self.subTest(file=file, anchor=anchor[:60], duplicate=bool(replacement)):
                        seed()
                        path = root / file
                        path.write_text(path.read_text().replace(anchor, replacement))
                        with self.assertRaisesRegex(RuntimeError, "Expected one adaptation anchor"):
                            stage.adapt_grid(root)


if __name__ == "__main__":
    unittest.main()
