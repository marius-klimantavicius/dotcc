"""Locked, recoverable promotion of a complete set of generated projects."""
from contextlib import contextmanager, nullcontext
import errno
import json
import os
from pathlib import Path
import shutil
from .identity import write_json


@contextmanager
def lock(path, *, wait=False):
    path = Path(path)
    path.parent.mkdir(parents=True, exist_ok=True)
    with path.open("a+b") as stream:
        if os.name == "nt":
            import msvcrt
            stream.write(b"\0")
            stream.flush()
            stream.seek(0)
            try:
                msvcrt.locking(stream.fileno(), msvcrt.LK_LOCK if wait else msvcrt.LK_NBLCK, 1)
            except OSError:
                raise RuntimeError(f"Another campaign owns {path}") from None
        else:
            import fcntl
            try:
                fcntl.flock(stream, fcntl.LOCK_EX if wait else fcntl.LOCK_EX | fcntl.LOCK_NB)
            except BlockingIOError:
                raise RuntimeError(f"Another campaign owns {path}") from None
        try:
            yield
        finally:
            if os.name == "nt":
                stream.seek(0)
                msvcrt.locking(stream.fileno(), msvcrt.LK_UNLCK, 1)
            else:
                fcntl.flock(stream, fcntl.LOCK_UN)


def ignore_build_caches(directory, names):
    """copytree callback: only bin/obj beside C#, F# or VB projects are caches."""
    directory = Path(directory)
    if not any(Path(name).suffix.lower() in (".csproj", ".fsproj", ".vbproj")
               and (directory / name).is_file() for name in names):
        return set()
    return {name for name in names if name in ("bin", "obj")
            and (directory / name).is_dir() and not (directory / name).is_symlink()}


def prune_build_caches(directory):
    """Remove managed project caches without descending into them or symlinks."""
    for parent, directories, files in os.walk(directory):
        ignored = ignore_build_caches(parent, [*directories, *files])
        directories[:] = [name for name in directories if name not in ignored]
        for name in ignored:
            shutil.rmtree(Path(parent) / name)


def source_files(directory):
    """All delivered files, excluding build caches; never follow symlinks."""
    result = []
    for parent, directories, files in os.walk(directory):
        ignored = ignore_build_caches(parent, [*directories, *files])
        directories[:] = [name for name in directories if name not in ignored]
        for name in [*directories, *files]:
            path = Path(parent) / name
            if path.is_symlink():
                raise RuntimeError(f"Symlink in generated project: {path}")
            if path.is_file():
                result.append(path)
    return sorted(result)


def validate_emission(directory, product):
    manifest = directory / "Dotcc.SourceFiles.txt"
    names = manifest.read_text().splitlines()
    if not names or len(names) != len(set(names)):
        raise RuntimeError(f"Missing/duplicate generated source manifest: {manifest}")
    for name in names:
        path = directory / name
        if (Path(name).name != name or not (name.endswith(".cs") or name == "Dotcc.ManagedSymbols.json")
                or path.is_symlink() or not path.is_file()):
            raise RuntimeError(f"Invalid emitted source: {name}")
    if not (directory / (product + ".csproj")).is_file():
        raise RuntimeError(f"Emitter did not write {product}.csproj")


def _move_tree(source, destination):
    """Move a product between disposable storage and its published filesystem.

    Keep the complete source until copying succeeds. A failed copy removes only
    the destination reserved by this call, so the promotion journal can restore
    the previous product without mistaking a partial tree for user content.
    """
    source, destination = Path(source), Path(destination)
    try:
        source.rename(destination)
    except OSError as error:
        if error.errno != errno.EXDEV:
            raise
        destination.mkdir()
        try:
            shutil.copytree(source, destination, symlinks=True, dirs_exist_ok=True)
        except BaseException:
            shutil.rmtree(destination)
            raise
        shutil.rmtree(source)


def recover(journal):
    if not journal.exists():
        return
    data = json.loads(journal.read_text())
    if data.get("committed"):
        journal.unlink()
        return
    for row in reversed(data["outputs"]):
        target, candidate, backup = (Path(row[key]) for key in ("target", "candidate", "backup"))
        # Completed move state is inferred from paths. Preserve ambiguous
        # copies after interruption rather than overwrite an unknown tree.
        if backup.exists():
            if target.exists():
                if candidate.exists():
                    raise RuntimeError(f"Ambiguous promotion recovery: {target}")
                _move_tree(target, candidate)
            _move_tree(backup, target)
        elif not row["previous"] and target.exists() and not candidate.exists():
            _move_tree(target, candidate)
    for row in data.get("metadata", []):
        path = Path(row["path"])
        if row["previous"] is None:
            path.unlink(missing_ok=True)
        else:
            write_json(path, row["previous"])
    journal.unlink()


def publication_lock():
    """Only filesystem mutation owns this lease; build validation owns its own."""
    if os.name != 'nt' and os.environ.get('DOTCC_CAMPAIGN_COMMAND_LOCKS') == 'production':
        from production_support import SHARED_LOCK
        return lock(SHARED_LOCK)
    return nullcontext()


def _prepare_promotion(pairs, journal, metadata, legacy_owned):
    recover(journal)
    rows = []
    for candidate, target in pairs:
        if target.is_symlink() or (target.exists() and not target.is_dir()):
            raise RuntimeError(f"Generated destination is not a directory: {target}")
        if target.exists():
            # Preserve files outside the emitter's prior ownership manifest.
            owned = target / ".campaign-files.json"
            if owned.exists():
                names = {name.replace("\\", "/") for name in json.loads(owned.read_text())}
            else:
                manifest = target / "Dotcc.SourceFiles.txt"
                names = {name.replace("\\", "/") for name in manifest.read_text().splitlines()} if manifest.exists() else set()
                names.update(p.name for p in target.glob("*.csproj"))
                for pattern in legacy_owned:
                    names.update(p.relative_to(target).as_posix() for p in target.glob(pattern) if p.is_file())
            names.add(".campaign-files.json")
            names.add("Dotcc.SourceFiles.txt")
            for path in source_files(target):
                relative = path.relative_to(target)
                if relative.as_posix() not in names:
                    destination = candidate / relative
                    if destination.exists():
                        if destination.read_bytes() != path.read_bytes():
                            raise RuntimeError(f"Unowned generated-file conflict: {path}")
                    else:
                        destination.parent.mkdir(parents=True, exist_ok=True)
                        shutil.copy2(path, destination)
        target.parent.mkdir(parents=True, exist_ok=True)
        rows.append(dict(candidate=str(candidate), target=str(target),
                         backup=str(candidate.with_name(candidate.name + ".previous")), previous=target.exists()))
    metadata = metadata or {}
    state = {"outputs": rows, "committed": False,
             "metadata": [{"path": str(path), "previous": json.loads(path.read_text()) if path.exists() else None}
                          for path in metadata]}
    write_json(journal, state)
    return state


def promote(pairs, journal, validate, metadata=None, *, legacy_owned=()):
    metadata = metadata or {}
    with publication_lock():
        state = _prepare_promotion(pairs, journal, metadata, legacy_owned)
    try:
        with publication_lock():
            for row in state['outputs']:
                target = Path(row["target"])
                if row["previous"]:
                    _move_tree(target, row["backup"])
                _move_tree(row["candidate"], target)
        validate()
        with publication_lock():
            for path, value in metadata.items():
                write_json(path, value())
            state["committed"] = True
            write_json(journal, state)
            journal.unlink()
    except BaseException:
        with publication_lock():
            recover(journal)
        raise
