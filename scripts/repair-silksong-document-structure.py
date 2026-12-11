"""Restore exact fenced code blocks in translated Markdown after local drafting."""
import argparse
import json
import pathlib
import re

FENCE = re.compile(r"(?ms)^\s*(`{3,}|~{3,})[^\n]*\n.*?^\s*\1[^\n]*(?:\n|$)")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--documents", type=pathlib.Path, default=pathlib.Path("catalog/silksong-mod-documents"))
    parser.add_argument("--report", type=pathlib.Path, default=pathlib.Path("artifacts/silksong-translations/document-repair.json"))
    args = parser.parse_args()
    fallback = []
    for original in sorted(args.documents.rglob("*.en.md")):
        translated = original.with_name(original.name.replace(".en.md", ".zh-CN.md"))
        if not translated.exists():
            continue
        source = original.read_text(encoding="utf-8-sig")
        target = translated.read_text(encoding="utf-8-sig")
        source_blocks = [m.group(0) for m in FENCE.finditer(source)]
        target_matches = list(FENCE.finditer(target))
        if len(source_blocks) != len(target_matches):
            translated.write_text(source, encoding="utf-8", newline="\n")
            fallback.append(str(original))
            continue
        for match, block in reversed(list(zip(target_matches, source_blocks))):
            target = target[:match.start()] + block + target[match.end():]
        translated.write_text(target, encoding="utf-8", newline="\n")
    args.report.parent.mkdir(parents=True, exist_ok=True)
    args.report.write_text(
        json.dumps({"fencedBlocksRestored": True, "originalFallbackDocuments": fallback}, ensure_ascii=False, indent=2) + "\n",
        encoding="utf-8",
    )
    print(f"Fenced blocks restored; original fallback documents: {len(fallback)}")


if __name__ == "__main__":
    main()
