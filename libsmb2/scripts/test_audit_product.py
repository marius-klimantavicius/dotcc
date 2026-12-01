"""Exact runtime import bindings using tiny files, without managed builds."""
import importlib.util
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch


HERE = Path(__file__).resolve().parent
spec = importlib.util.spec_from_file_location('libsmb2_product_audit', HERE / 'audit-product.py')
audit = importlib.util.module_from_spec(spec)
spec.loader.exec_module(audit)
import production_support


class RuntimeImportTests(unittest.TestCase):
    def match(self, method, *, declaration=None, assembly='TranslatedLibsmb2',
              relative='LibSmb2.cs', module=None, owner='LibSmb2', namespace='Managed.Smb',
              local=False):
        rule = audit.RUNTIME_IMPORTS[method]
        declaration = declaration or rule['declaration']
        if method == 'ResizeFile' or local:
            declaration = 'public static int ftruncate(int fd, long length) { ' + declaration + ' }'
        source = f'namespace {namespace}; class {owner} {{ class Libc {{ {declaration} }} }}'
        code = audit.without_comments(source)
        match = audit.IMPORT.search(code)
        self.assertIsNotNone(match)
        return audit.runtime_import_rule(assembly, relative, source, code, match,
                                         module or rule['runtimeModule'])

    def test_metadata_loads_from_an_unrelated_working_directory(self):
        command = ('import runpy; module = runpy.run_path(sys.argv[1]); '
                   'print(json.dumps(module["RUNTIME_IMPORTS"]))')
        with tempfile.TemporaryDirectory() as directory:
            result = subprocess.run([sys.executable, '-B', '-c',
                'import sys, json; sys.path.insert(0, sys.argv[2]); ' + command,
                str(HERE / 'audit-product.py'), str(HERE)], cwd=directory,
                capture_output=True, text=True, check=True)
        self.assertEqual(json.loads(result.stdout), audit.RUNTIME_IMPORTS)

    def test_all_exact_declarations_keep_their_member_scope(self):
        self.assertEqual(len(audit.RUNTIME_IMPORTS), 97)
        for method, rule in audit.RUNTIME_IMPORTS.items():
            with self.subTest(method=method):
                self.assertEqual(self.match(method), rule)

    def test_other_product_file_module_namespace_or_owner_cannot_reuse_rules(self):
        for method in audit.RUNTIME_IMPORTS:
            for change in ({'assembly': 'OtherProduct'}, {'relative': 'Other.cs'},
                           {'module': 'OtherLib.cs'}, {'namespace': 'Other.Namespace'},
                           {'owner': 'OtherOwner'}):
                with self.subTest(method=method, change=change):
                    self.assertIsNone(self.match(method, **change))

    def test_changed_library_symbol_visibility_or_import_kind_is_rejected(self):
        method = 'PosixErf'
        declaration = audit.RUNTIME_IMPORTS[method]['declaration']
        for old, new in (('libm.so.6', 'other.so'), ('"erf"', '"other"'),
                         ('private', 'public'), ('DllImport', 'LibraryImport')):
            with self.subTest(change=new):
                self.assertIsNone(self.match(method, declaration=declaration.replace(old, new)))

    def test_ordinary_member_cannot_be_moved_into_a_local_scope(self):
        self.assertIsNone(self.match('PosixErf', local=True))

    def test_fixed_locale_spawn_exception_does_not_cover_other_process_imports(self):
        self.assertIsNone(self.match('LocaleSpawn', module='LibSmb2.cs'))
        self.assertIsNone(self.match('LocaleSpawn', owner='Transport'))
        declaration = audit.RUNTIME_IMPORTS['LocaleSpawn']['declaration']
        self.assertIsNone(self.match('LocaleSpawn', declaration=declaration.replace('LocaleSpawn(int*', 'Spawn(int*')))
        self.assertIsNone(self.match('LocaleSpawn', declaration=declaration.replace('"posix_spawn"', '"posix_spawnp"')))

    def test_resize_local_import_requires_the_exact_containing_method(self):
        declaration = audit.RUNTIME_IMPORTS['ResizeFile']['declaration']
        source = 'namespace Managed.Smb; class LibSmb2 { class Libc { ' + declaration + ' } }'
        code = audit.without_comments(source)
        self.assertIsNone(audit.runtime_import_rule('TranslatedLibsmb2', 'LibSmb2.cs', source, code,
                          audit.IMPORT.search(code), audit.RUNTIME_IMPORTS['ResizeFile']['runtimeModule']))


class RuntimeProofTests(unittest.TestCase):
    def setUp(self):
        self.root = Path('/fixture/libsmb2')
        sources = {
            str(self.root.parent / 'DotCC.Libc' / rule['runtimeModule']):
                dict(sha256=rule['sourceSha256'], rawSectionSha256='embedded-section')
            for rule in audit.RUNTIME_IMPORTS.values()
        }
        self.binding = dict(receipt='/fixture/libsmb2/artifacts/receipt.json',
                            receiptSha256='campaign-receipt',
                            runtime=dict(compilerLibrarySha256='current-compiler', sources=sources))
        self.select = patch.object(production_support, 'existing_product_binding', return_value=self.binding)
        self.binding_mock = self.select.start()
        self.addCleanup(self.select.stop)
        root = patch.object(audit, 'ROOT', self.root)
        root.start()
        self.addCleanup(root.stop)

    def test_selected_async_product_and_runtime_are_bound(self):
        self.assertEqual(audit.runtime_source_binding(), dict(
            receipt=self.binding['receipt'], receiptSha256=self.binding['receiptSha256'],
            **self.binding['runtime']))
        self.binding_mock.assert_called_once_with(self.root, 'TranslatedLibsmb2', 'async')

    def test_mismatched_product_proof_is_rejected(self):
        self.binding_mock.side_effect = RuntimeError('selected recursive tool closure differs')
        with self.assertRaisesRegex(RuntimeError, 'selected recursive tool closure differs'):
            audit.runtime_source_binding()

    def test_missing_relocated_or_rehashed_source_is_rejected(self):
        sources = self.binding['runtime']['sources']
        path, record = next(iter(sources.items()))
        for bad_sources in ({}, {**sources, path: dict(record, sha256='other')},
                            {**sources, path: dict(record, rawSectionSha256=None)}):
            with self.subTest(sources=bad_sources), patch.dict(
                    self.binding['runtime'], sources=bad_sources):
                with self.assertRaisesRegex(RuntimeError, 'Approved shared runtime source or raw binding differs'):
                    audit.runtime_source_binding()


if __name__ == '__main__':
    unittest.main()
