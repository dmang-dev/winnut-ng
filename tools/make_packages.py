"""Fills in the WinGet, Scoop and Chocolatey packages in packaging/ for a published release.

    python tools/make_packages.py 3.0.0
    python tools/make_packages.py 3.0.0 --bucket   # also update bucket/winnut-ng.json, the Scoop bucket in this repo

Everything comes from GitHub, as of the release: the release date and each file's SHA-256 from the release v<version>
(which must be published, not a draft), and the publisher, UpgradeCode and copyright from installer/Package.wxs and
Directory.Build.props at the tag v<version>. Writes, under artifacts/packages/:

    winget/manifests/d/dmang-dev/WinNUT-ng/<version>/   the layout microsoft/winget-pkgs uses; validated with
                                                        `winget validate` when winget is installed
    scoop/winnut-ng.json                                the Scoop manifest
    chocolatey/winnut-ng/                               the Chocolatey package; `choco pack` there builds the .nupkg

Publishing each one (a pull request to winget-pkgs, a commit of the bucket, `choco push`) is a separate, manual step.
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
from xml.sax.saxutils import escape as xml_escape

ROOT = Path(__file__).resolve().parent.parent
PACKAGING = ROOT / "packaging"
REPO = "dmang-dev/winnut-ng"
WINGET_ID = "dmang-dev.WinNUT-ng"
HEADER = re.compile(r"Created with tools/make_packages\.py from (packaging/\w+)\. Template values are in \{\{double braces\}\}\.")

# {{Name}} or {{Name|filter}}. In {{{Name}}} the outer braces are literal, as the UpgradeCode needs.
PLACEHOLDER = re.compile(r"\{\{(\w+)(?:\|(\w+))?\}\}")
FILTERS = {"lower": str.lower, "upper": str.upper, "xml": xml_escape}


def get(url, accept="application/vnd.github+json"):
    request = urllib.request.Request(url, headers={"Accept": accept, "User-Agent": "winnut-ng-make-packages"})
    try:
        with urllib.request.urlopen(request, timeout=30) as response:
            return response.read()
    except urllib.error.HTTPError as error:
        if error.code == 404:
            return None
        raise


def fetch_release(version):
    body = get(f"https://api.github.com/repos/{REPO}/releases/tags/v{version}")
    if body is None:
        sys.exit(f"No published release v{version} on GitHub (a draft doesn't count).")
    return json.loads(body)


def file_at_tag(version, path):
    """A file as it was in the release, so a later change (say, to the publisher) doesn't leak into an older package."""
    body = get(f"https://raw.githubusercontent.com/{REPO}/v{version}/{path}", accept="text/plain")
    if body is None:
        sys.exit(f"No {path} at the tag v{version}.")
    return body.decode("utf-8")


def find(pattern, text, what):
    found = re.search(pattern, text)
    if not found:
        sys.exit(f"Couldn't find {what}.")
    return found.group(1)


def asset_sha256(release, name):
    for asset in release.get("assets", []):
        if asset.get("name") == name:
            digest = asset.get("digest") or ""
            if not digest.startswith("sha256:"):
                sys.exit(f"GitHub gives no SHA-256 for {name}.")
            return digest[len("sha256:"):]
    sys.exit(f"The release has no {name}.")


def fill(text, values, source):
    def replace(match):
        name, filter_name = match.group(1), match.group(2)
        if name not in values:
            sys.exit(f"{source}: no value for {match.group(0)}.")
        value = values[name]
        return FILTERS[filter_name](value) if filter_name else value

    text = HEADER.sub(r"Created with tools/make_packages.py from \1.", text)
    return PLACEHOLDER.sub(replace, text)


def render(template_dir, out_dir, values):
    written = []
    for template in sorted(p for p in template_dir.rglob("*") if p.is_file()):
        target = out_dir / template.relative_to(template_dir)
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text(fill(template.read_text(encoding="utf-8"), values, template.name), encoding="utf-8", newline="\n")
        written.append(target)
    return written


def check_scoop(path):
    manifest = json.loads(path.read_text(encoding="utf-8"))
    for key in ("version", "description", "homepage", "license", "architecture"):
        if key not in manifest:
            sys.exit(f"{path.name}: no {key}.")
    for arch, entry in manifest["architecture"].items():
        if not re.fullmatch(r"[0-9a-f]{64}", entry.get("hash", "")):
            sys.exit(f"{path.name}: {arch} has no SHA-256.")


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("version", help="the release version, without the v, such as 3.0.0")
    parser.add_argument("--out", type=Path, default=ROOT / "artifacts" / "packages",
                        help="where to write the packages (default: artifacts/packages)")
    parser.add_argument("--bucket", action="store_true", help="also write bucket/winnut-ng.json, the Scoop bucket in this repo")
    args = parser.parse_args()
    version = args.version.lstrip("vV")

    release = fetch_release(version)
    if release.get("draft"):
        sys.exit(f"v{version} is still a draft.")
    if release.get("prerelease"):
        print(f"Note: v{version} is a prerelease. winget-pkgs normally carries stable releases only.")

    wxs = file_at_tag(version, "installer/Package.wxs")
    props = file_at_tag(version, "Directory.Build.props")
    values = {
        "Version": version,
        # MSI versions are numeric only (see installer/WinNutNg.Installer.wixproj): that's what Installed apps shows.
        "MsiVersion": re.match(r"\d+\.\d+\.\d+", version).group(0),
        "ReleaseDate": release["published_at"][:10],
        "Manufacturer": find(r'Manufacturer="([^"]+)"', wxs, "Manufacturer in installer/Package.wxs"),
        "UpgradeCode": find(r'UpgradeCode="([0-9A-Fa-f-]{36})"', wxs, "UpgradeCode in installer/Package.wxs").upper(),
        # The packages have their own license fields: keep only the copyright itself.
        "Copyright": re.sub(r"\.?\s*GPL-[\w.-]+\.?$", "",
                            find(r"<Copyright>([^<]+)</Copyright>", props, "<Copyright> in Directory.Build.props")).strip(),
        "MsiX64Sha256": asset_sha256(release, f"WinNUT-ng-{version}-x64.msi"),
        "MsiArm64Sha256": asset_sha256(release, f"WinNUT-ng-{version}-arm64.msi"),
        "ZipX64Sha256": asset_sha256(release, f"WinNUT-ng-{version}-x64-portable.zip"),
        "ZipArm64Sha256": asset_sha256(release, f"WinNUT-ng-{version}-arm64-portable.zip"),
    }

    winget_dir = args.out / "winget" / "manifests" / WINGET_ID[0].lower() / "dmang-dev" / "WinNUT-ng" / version
    for path in render(PACKAGING / "winget", winget_dir, values):
        print(f"Wrote {path}")
    winget = shutil.which("winget")
    if winget:
        result = subprocess.run([winget, "validate", "--manifest", str(winget_dir)], capture_output=True, text=True)
        print("winget validate: " + (result.stdout.strip() or result.stderr.strip()))
        if result.returncode != 0:
            sys.exit(result.returncode)
    else:
        print("winget isn't installed here, so the WinGet manifests weren't validated.")

    for path in render(PACKAGING / "scoop", args.out / "scoop", values):
        check_scoop(path)
        print(f"Wrote {path}")
        if args.bucket:
            bucket = ROOT / "bucket" / path.name
            bucket.parent.mkdir(exist_ok=True)
            shutil.copyfile(path, bucket)
            print(f"Wrote {bucket}")

    chocolatey_dir = args.out / "chocolatey" / "winnut-ng"
    if chocolatey_dir.exists():
        shutil.rmtree(chocolatey_dir)
    for path in render(PACKAGING / "chocolatey", chocolatey_dir, values):
        print(f"Wrote {path}")
    print(f"To build the Chocolatey package: cd {chocolatey_dir} and run choco pack.")


if __name__ == "__main__":
    main()
