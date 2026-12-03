"""Fills in the WinGet manifests in packaging/winget for a published release.

    python tools/make_winget.py 3.0.0

Reads the publisher and UpgradeCode from installer/Package.wxs and the copyright from Directory.Build.props, and the
release date and the MSIs' SHA-256 from the GitHub release v<version> (which must be published, not a draft). Writes
the three manifests to artifacts/winget/manifests/d/dmang-dev/WinNUT-ng/<version>/, the layout winget-pkgs uses, and
runs `winget validate` on them when winget is installed.

Submitting them to microsoft/winget-pkgs is a separate, manual step.
"""

import argparse
import json
import re
import shutil
import subprocess
import sys
import urllib.error
import urllib.request
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
TEMPLATES = ROOT / "packaging" / "winget"
REPO = "dmang-dev/winnut-ng"
PACKAGE_ID = "dmang-dev.WinNUT-ng"
GENERATED_HEADER = "# Created with tools/make_winget.py from packaging/winget."


def read_installer_identity():
    wxs = (ROOT / "installer" / "Package.wxs").read_text(encoding="utf-8")
    manufacturer = re.search(r'Manufacturer="([^"]+)"', wxs)
    upgrade_code = re.search(r'UpgradeCode="([0-9A-Fa-f-]{36})"', wxs)
    if not manufacturer or not upgrade_code:
        sys.exit("Couldn't find Manufacturer and UpgradeCode in installer/Package.wxs.")
    return manufacturer.group(1), upgrade_code.group(1).upper()


def read_copyright():
    props = (ROOT / "Directory.Build.props").read_text(encoding="utf-8")
    found = re.search(r"<Copyright>([^<]+)</Copyright>", props)
    if not found:
        sys.exit("Couldn't find <Copyright> in Directory.Build.props.")
    # The manifest has its own License field: keep only the copyright line itself.
    return re.sub(r"\.?\s*GPL-[\w.-]+\.?$", "", found.group(1)).strip()


def fetch_release(version):
    url = f"https://api.github.com/repos/{REPO}/releases/tags/v{version}"
    request = urllib.request.Request(url, headers={
        "Accept": "application/vnd.github+json",
        "User-Agent": "winnut-ng-make-winget",
    })
    try:
        with urllib.request.urlopen(request, timeout=30) as response:
            return json.load(response)
    except urllib.error.HTTPError as error:
        if error.code == 404:
            sys.exit(f"No published release v{version} on GitHub (a draft doesn't count).")
        raise


def asset_sha256(release, name):
    for asset in release.get("assets", []):
        if asset.get("name") == name:
            digest = asset.get("digest") or ""
            if not digest.startswith("sha256:"):
                sys.exit(f"GitHub gives no SHA-256 for {name}.")
            return digest[len("sha256:"):].upper()
    sys.exit(f"The release has no {name}.")


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("version", help="the release version, without the v, such as 3.0.0")
    parser.add_argument("--out", type=Path, default=ROOT / "artifacts" / "winget",
                        help="where to write manifests/... (default: artifacts/winget)")
    args = parser.parse_args()
    version = args.version.lstrip("vV")

    manufacturer, upgrade_code = read_installer_identity()
    release = fetch_release(version)
    if release.get("draft"):
        sys.exit(f"v{version} is still a draft.")
    if release.get("prerelease"):
        print(f"Note: v{version} is a prerelease. winget-pkgs normally carries stable releases only.")

    values = {
        "Version": version,
        # MSI versions are numeric only (see installer/WinNutNg.Installer.wixproj): that's what Installed apps shows.
        "MsiVersion": re.match(r"\d+\.\d+\.\d+", version).group(0),
        "ReleaseDate": release["published_at"][:10],
        "Manufacturer": manufacturer,
        "UpgradeCode": upgrade_code,
        "Copyright": read_copyright(),
        "Sha256X64": asset_sha256(release, f"WinNUT-ng-{version}-x64.msi"),
        "Sha256Arm64": asset_sha256(release, f"WinNUT-ng-{version}-arm64.msi"),
    }

    out = args.out / "manifests" / PACKAGE_ID[0].lower() / "dmang-dev" / "WinNUT-ng" / version
    out.mkdir(parents=True, exist_ok=True)
    for template in sorted(TEMPLATES.glob(f"{PACKAGE_ID}*.yaml")):
        text = template.read_text(encoding="utf-8")
        text = re.sub(r"^# Created with .*$", GENERATED_HEADER, text, count=1, flags=re.MULTILINE)
        # {{{Name}}} is a literal brace around a value, as the UpgradeCode needs.
        for name, value in values.items():
            text = text.replace("{{" + name + "}}", value)
        if leftover := re.search(r"\{\{\w+\}\}", text):
            sys.exit(f"{template.name}: no value for {leftover.group(0)}.")
        (out / template.name).write_text(text, encoding="utf-8", newline="\n")
        print(f"Wrote {out / template.name}")

    winget = shutil.which("winget")
    if winget:
        result = subprocess.run([winget, "validate", "--manifest", str(out)], capture_output=True, text=True)
        print(result.stdout.strip() or result.stderr.strip())
        if result.returncode != 0:
            sys.exit(result.returncode)
    else:
        print("winget isn't installed here, so the manifests weren't validated.")


if __name__ == "__main__":
    main()
