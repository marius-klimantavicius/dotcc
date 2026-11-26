# Pinned upstream SQLite

SQLite **3.54.1**, released 2026-10-16, is the campaign baseline. It supersedes
3.54.0 and uses the official amalgamation and matching source/test archive.
Downloaded reference sources remain unchanged.

- Official release: https://www.sqlite.org/releaselog/3_54_1.html
- Archive: https://www.sqlite.org/2026/sqlite-amalgamation-3540100.zip
- Archive SHA-256: `0a9c8e34352dad46006aa82836d5383bff9dc6bc9ce5a60553c05aa30e6ad1f9`
- Archive SHA3-256 (verified against the official download page):
  `92281c86e2957f9b9305890f9ac04204caa7b677cc868dc326d942689df28e30`
- `SQLITE_SOURCE_ID`: `2026-10-16 14:45:20 555e07ef33f69a0957d24d8e555b702464a131d6f1607f4c3c1e4551e8e6ca76`
- sqlite3.c SHA3-256: `e2b869d3003b33c942b7dd7063604fbc53553e1b66609570df39b9b7b558ee81`

Run `python3 scripts/fetch.py` from `sqlite/` to acquire missing sources.
The shared campaign runner supports `--hashes strict` to enforce the pinned
archive/source identities; its default hash policy is advisory. Fetched inputs
are ignored by Git. The host mutex-selection adaptation remains a single guarded
replacement in generated input, with identities in `config/host-source.json`.

## Matching public test source

- Archive: https://www.sqlite.org/2026/sqlite-src-3540100.zip
- Archive SHA-256: `387e7f6cad4797b17848c07d453dc6606917bb356a6cfe5a3abafd38c240c71b`
- Archive SHA3-256 (verified against the official download page):
  `877c6f4996ce7adb368686bce21638de9e3d91534832ad3d9d119037d1bc22ad`
- Extracted unchanged under `ref/upstream-tests/sqlite-src-3540100/`.
- Selected `test/jsonb01.test` SHA-256:
  `0c2cb44a953cca9c301df314670d565c276eaf0e48b96919417def2ab7274bc8`.
- The public test source disclaims copyright; its original notice remains in
  the downloaded source. The generated runner records its provenance.

Test adaptation is described in `upstream-tests.md`; generated C is never
manually edited. Test helpers resolve the selected version from
`config/sources.json` rather than hard-coding a release directory.
