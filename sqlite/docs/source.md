# Pinned upstream SQLite

SQLite **3.55.0**, released 2026-12-07, is the campaign baseline. It supersedes
3.54.1 and uses the official amalgamation and matching source/test archive.
Downloaded reference sources remain unchanged.

- Official release: https://www.sqlite.org/releaselog/3_55_0.html
- Archive: https://www.sqlite.org/2026/sqlite-amalgamation-3550000.zip
- Archive SHA-256: `c3408626159420e3096ff78825648787eb92e3e1250ecbae1ea096cfeb1fd782`
- Archive SHA3-256 (verified against the official download page):
  `d1ae05ff834bde94ce8d795034d3727ea12fae09711b96703539ba580b824214`
- `SQLITE_SOURCE_ID`: `2026-12-07 14:18:39 c63252be05c68d554991a6c822b67595ea358916c16f2c27d1c611000e56a985`
- sqlite3.c SHA3-256: `0ec0baba5c3f7d2a1b50193495f90d4336bf218d7d10ee29af0c7dedf16d3156`

Run `python3 scripts/fetch.py` from `sqlite/` to acquire missing sources.
The shared campaign runner supports `--hashes strict` to enforce the pinned
archive/source identities; its default hash policy is advisory. Fetched inputs
are ignored by Git. The host mutex-selection adaptation remains a single guarded
replacement in generated input, with identities in `config/host-source.json`.

## Matching public test source

- Archive: https://www.sqlite.org/2026/sqlite-src-3550000.zip
- Archive SHA-256: `253298b330bb5c78035db3334610b7aad3f03f92f6079a667ab22d58e3c91a8f`
- Archive SHA3-256 (verified against the official download page):
  `1f452f4ec87773effe57e6cb21a437383b90837d4ad68873de3cecca3c193f0f`
- Extracted unchanged under `ref/upstream-tests/sqlite-src-3550000/`.
- Selected `test/jsonb01.test` SHA-256:
  `0c2cb44a953cca9c301df314670d565c276eaf0e48b96919417def2ab7274bc8`.
- The public test source disclaims copyright; its original notice remains in
  the downloaded source. The generated runner records its provenance.

Test adaptation is described in `upstream-tests.md`; generated C is never
manually edited. Test helpers resolve the selected version from
`config/sources.json` rather than hard-coding a release directory.
