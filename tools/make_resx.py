"""Generate the app's .resx files from the flat JSON string tables in src/WinNutNg.App/Resources/Source.

    python tools/make_resx.py            # regenerate every Strings*.resx, checking translations against English

strings.en.json is the source of truth. Each strings.<culture>.json must have the same keys and the same
{placeholders}; the script stops with a list of problems if one does not.
"""
import json
import pathlib
import re
import sys
from xml.sax.saxutils import escape

ROOT = pathlib.Path(__file__).resolve().parent.parent / "src" / "WinNutNg.App" / "Resources"
SOURCE = ROOT / "Source"

HEADER = """<?xml version="1.0" encoding="utf-8"?>
<root>
  <resheader name="resmimetype"><value>text/microsoft-resx</value></resheader>
  <resheader name="version"><value>2.0</value></resheader>
  <resheader name="reader"><value>System.Resources.ResXResourceReader, System.Windows.Forms, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089</value></resheader>
  <resheader name="writer"><value>System.Resources.ResXResourceWriter, System.Windows.Forms, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089</value></resheader>
"""

PLACEHOLDER = re.compile(r"\{\d+(?::[^}]*)?\}")


def load(path: pathlib.Path) -> dict[str, str]:
    with path.open(encoding="utf-8") as f:
        return json.load(f)


def check(culture: str, english: dict[str, str], strings: dict[str, str]) -> list[str]:
    problems = [f"{culture}: missing {k}" for k in sorted(english.keys() - strings.keys())]
    problems += [f"{culture}: unknown {k}" for k in sorted(strings.keys() - english.keys())]
    for key in english.keys() & strings.keys():
        if sorted(PLACEHOLDER.findall(english[key])) != sorted(PLACEHOLDER.findall(strings[key])):
            problems.append(f"{culture}: placeholders differ in {key}")
    return problems


def write(strings: dict[str, str], out: pathlib.Path) -> None:
    with out.open("w", encoding="utf-8", newline="\r\n") as f:
        f.write(HEADER)
        for key in sorted(strings):
            f.write(f'  <data name="{escape(key)}" xml:space="preserve">\n    <value>{escape(strings[key])}</value>\n  </data>\n')
        f.write("</root>\n")


def main() -> int:
    english = load(SOURCE / "strings.en.json")
    tables = {"": english}
    problems: list[str] = []
    for path in sorted(SOURCE.glob("strings.*.json")):
        culture = path.name[len("strings."):-len(".json")]
        if culture == "en":
            continue
        tables[culture] = load(path)
        problems += check(culture, english, tables[culture])

    if problems:
        print("\n".join(problems), file=sys.stderr)
        return 1

    for culture, strings in tables.items():
        out = ROOT / (f"Strings.{culture}.resx" if culture else "Strings.resx")
        write(strings, out)
        print(f"{len(strings)} strings -> {out.relative_to(ROOT.parent.parent.parent)}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
