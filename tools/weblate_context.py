"""Copies the comments for translators in src/WinNutNg.App/Translations/context.json to Weblate.

    set WEBLATE_TOKEN=<your API token from Weblate's profile page>
    python tools/weblate_context.py https://hosted.weblate.org <project> <component>
    python tools/weblate_context.py https://hosted.weblate.org <project> <component> --dry-run

Weblate can't read comments from a JSON translation file, but it shows each source string's "explanation" next to
it while translating. This sets the explanation of every English string that has a comment, and leaves the others
alone. Run it again after changing context.json.
"""
import json
import os
import pathlib
import sys
import urllib.request

CONTEXT = pathlib.Path(__file__).resolve().parent.parent / "src" / "WinNutNg.App" / "Translations" / "context.json"


def request(url: str, token: str, data: dict | None = None) -> dict:
    body = json.dumps(data).encode("utf-8") if data is not None else None
    req = urllib.request.Request(url, data=body, method="PATCH" if data is not None else "GET", headers={
        "Authorization": f"Token {token}",
        "Accept": "application/json",
        "Content-Type": "application/json",
        "User-Agent": "winnut-ng-tools",
    })
    with urllib.request.urlopen(req) as response:
        return json.load(response)


def main() -> int:
    args = [a for a in sys.argv[1:] if not a.startswith("--")]
    if len(args) != 3:
        print(__doc__, file=sys.stderr)
        return 2
    base, project, component = args[0].rstrip("/"), args[1], args[2]
    dry_run = "--dry-run" in sys.argv[1:]
    token = os.environ.get("WEBLATE_TOKEN")
    if not token:
        print("Set WEBLATE_TOKEN to an API token from your Weblate profile.", file=sys.stderr)
        return 2

    comments = json.loads(CONTEXT.read_text(encoding="utf-8"))
    url = f"{base}/api/translations/{project}/{component}/en/units/"
    found: set[str] = set()
    changed = 0
    while url:
        page = request(url, token)
        for unit in page["results"]:
            # In a monolingual file, the key is the unit's context.
            key = unit.get("context") or unit.get("key")
            if key not in comments:
                continue
            found.add(key)
            if unit.get("explanation", "") == comments[key]:
                continue
            changed += 1
            print(f"{'would set' if dry_run else 'set'} {key}")
            if not dry_run:
                request(f"{base}/api/units/{unit['id']}/", token, {"explanation": comments[key]})
        url = page.get("next")

    missing = sorted(comments.keys() - found)
    print(f"{changed} explanations {'to change' if dry_run else 'changed'}, {len(found) - changed} already current")
    if missing:
        print(f"not found in Weblate: {', '.join(missing)}", file=sys.stderr)
    return 1 if missing else 0


if __name__ == "__main__":
    sys.exit(main())
