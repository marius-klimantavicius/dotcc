"""Stage the original C tokenizer under names outside the managed overrides.

stage(campaign_root, source_root) returns (source_path, adaptation_evidence).
The caller appends a Unit with its usual host overrides and records the evidence.
source_root is the private common --source-root, after ordinary source staging.
No acquired input or existing upstream translation unit is rewritten.
"""
import hashlib
import json
from pathlib import Path
import re


RENAMES = {
    "cui__lang_for": "cui__logs_upstream_lang_for",
    "cui__tokenize": "cui__logs_upstream_tokenize",
}


def _sha(text):
    # read_text's universal newlines make Windows and Unix inputs equivalent.
    return hashlib.sha256(text.encode("utf-8")).hexdigest()


def _unique(text, anchor, label):
    count = text.count(anchor)
    if count != 1:
        raise RuntimeError(f"Expected one logs fallback anchor ({label}), found {count}")
    return text.index(anchor)


def stage(campaign_root, source_root):
    root = Path(source_root)
    config = json.loads((Path(campaign_root) / "config/log-language.json").read_text(encoding="utf-8"))
    code = (root / "src/cui_code.c").read_text(encoding="utf-8")
    header = (root / "src/cui_internal.h").read_text(encoding="utf-8")

    # Guard the ABI, TK_TEXT == 0 and the two original prototypes independently
    # of unrelated header/source changes. Every text guard lives in metadata.
    for label, anchor in config["headerAnchors"].items():
        _unique(header, anchor, label)
    positions = {label: _unique(code, anchor, label) for label, anchor in config["sourceAnchors"].items()}
    if not (positions["include"] < positions["tokenEnum"] < positions["selector"] <
            positions["selectorEnd"] < positions["tokenizer"] < positions["end"]):
        raise RuntimeError("Unexpected logs fallback preamble layout")

    preamble = code[:positions["end"]]
    selector = code[positions["selector"]:positions["selectorEnd"]]
    if _sha(selector) != config["selectorSha256"]:
        raise RuntimeError("Logs marker invariant needs review: upstream language selector changed")

    # Extract ONLY the tokenizer preamble, never drawing/widget implementations.
    # This inventory also rejects newly introduced functions requiring review.
    definitions = re.findall(r"(?m)^(?![ \t#])[\w \t*]+[ \t*](\w+)[ \t]*\([^;{}\n]*\)[ \t]*\{", preamble)
    if definitions != config["preambleFunctions"]:
        raise RuntimeError(f"Unexpected logs fallback function inventory: {definitions}")
    for name, alternate in RENAMES.items():
        if len(re.findall(rf"\b{re.escape(name)}\b", preamble)) != 1:
            raise RuntimeError(f"Expected only the original {name} definition in logs fallback preamble")
        if re.search(rf"\b{re.escape(alternate)}\b", code + header):
            raise RuntimeError(f"Logs fallback alternate name already exists: {alternate}")

    # Defines precede the upstream include, renaming both header prototypes and
    # definitions before override selection. Static tables/helpers stay TU-local.
    # No absolute #line/include paths enter generated identity or metadata.
    output = ("/* Guarded upstream tokenizer preamble; see config/log-language.json. */\n" +
              "".join(f"#define {name} {alternate}\n" for name, alternate in RENAMES.items()) +
              preamble + "\n" + "".join(f"#undef {name}\n" for name in RENAMES))
    destination = root / "src/cui_logs_upstream.c"
    if destination.exists() and destination.read_text(encoding="utf-8") != output:
        raise RuntimeError("Refusing to replace different existing logs fallback source")
    destination.write_text(output, encoding="utf-8", newline="\n")
    evidence = dict(file=destination.relative_to(root).as_posix(), source="src/cui_code.c",
                    reason="Retain translated upstream language selector/lexer behind managed logs overrides",
                    renames=dict(RENAMES), selector_sha256=_sha(selector),
                    preamble_sha256=_sha(preamble), sha256=_sha(output))
    return destination, evidence
