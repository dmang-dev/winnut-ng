"""Signs a release: writes SHA256SUMS for its files, signs it with SSH and uploads both to the release.

    python tools/sign_release.py 3.11.0            # sign the release (or draft) v3.11.0 and upload the signature
    python tools/sign_release.py 3.11.0 --check    # check a release's signature and files, changing nothing
    python tools/sign_release.py 3.11.0 --no-upload    # sign, but keep the files here

Run it on the computer that holds the release key, after CI has made the draft and before it is published. It needs
`gh` (logged in to an account that can edit the releases) and OpenSSH's `ssh-keygen`.

Signing downloads the release's files with `gh` and checks each against the SHA-256 GitHub gives for it, writes
SHA256SUMS in `sha256sum`'s format, signs it (`ssh-keygen -Y sign -n winnut-ng-release`) with the key git signs tags
with (`git config user.signingkey`, or --key), checks the signature against the keys WinNUT-ng carries
(src/WinNutNg.Core/Updates/release-signers), and uploads SHA256SUMS and SHA256SUMS.sig to the release, replacing any
there. The key never leaves this computer. Files go to %TEMP%/winnut-ng-sign/<version>/ (or --dir).

WinNUT-ng 3.11.0 and later install an update only if this signature checks out (ReleaseSignature.cs).
"""

import argparse
import hashlib
import json
import subprocess
import sys
import tempfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
REPO = "dmang-dev/winnut-ng"
NAMESPACE = "winnut-ng-release"
PRINCIPAL = "winnut-ng"
SIGNERS = ROOT / "src" / "WinNutNg.Core" / "Updates" / "release-signers"
SUMS = "SHA256SUMS"
SIGNATURE = "SHA256SUMS.sig"


def run(*args, stdin=None):
    result = subprocess.run(args, input=stdin, capture_output=True)
    if result.returncode != 0:
        sys.exit(f"{' '.join(str(a) for a in args)} failed:\n{result.stderr.decode(errors='replace').strip()}")
    return result.stdout


def find_release(tag):
    """The release with this tag, drafts included (the tags endpoint doesn't see drafts)."""
    releases = json.loads(run("gh", "api", "--paginate", "--slurp", f"repos/{REPO}/releases"))
    for release in (r for page in releases for r in page):
        if release.get("tag_name") == tag:
            return release
    sys.exit(f"No release or draft {tag} on {REPO}.")


def sha256_of(path):
    digest = hashlib.sha256()
    with open(path, "rb") as file:
        for block in iter(lambda: file.read(1 << 20), b""):
            digest.update(block)
    return digest.hexdigest()


def download(tag, release, folder, names):
    folder.mkdir(parents=True, exist_ok=True)
    # Only the files this writes, so that --dir can't empty a folder by mistake.
    for name in names + [SUMS, SIGNATURE]:
        (folder / name).unlink(missing_ok=True)
    patterns = [arg for name in names for arg in ("--pattern", name)]
    run("gh", "release", "download", tag, "--repo", REPO, "--dir", str(folder), *patterns)
    digests = {a["name"]: (a.get("digest") or "") for a in release["assets"]}
    hashes = {}
    for name in names:
        actual = sha256_of(folder / name)
        if digests[name] != f"sha256:{actual}":
            sys.exit(f"{name}: downloaded SHA-256 {actual}, but GitHub gives {digests[name] or 'none'}.")
        hashes[name] = actual
    return hashes


def verify(folder):
    """Checks SHA256SUMS.sig with ssh-keygen against the keys WinNUT-ng carries; prints the key that signed."""
    output = run("ssh-keygen", "-Y", "verify", "-f", str(SIGNERS), "-I", PRINCIPAL, "-n", NAMESPACE,
                 "-s", str(folder / SIGNATURE), stdin=(folder / SUMS).read_bytes())
    print(output.decode().strip())


def signing_key(key):
    if key:
        return key
    configured = subprocess.run(["git", "config", "--get", "user.signingkey"], capture_output=True, text=True, cwd=ROOT).stdout.strip()
    if not configured:
        sys.exit("No --key given and git has no user.signingkey.")
    # ssh-keygen signs with a public key's file when its private key is in ssh-agent, else with the private key's file.
    private = configured[:-4] if configured.endswith(".pub") else configured
    return private if Path(private).exists() else configured


def main():
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("version", help="the release's version, such as 3.11.0 (or its tag, v3.11.0)")
    parser.add_argument("--check", action="store_true", help="only check the release's signature and files")
    parser.add_argument("--no-upload", action="store_true", help="sign, but don't upload the signature")
    parser.add_argument("--dir", help="where to put the files (default: %%TEMP%%/winnut-ng-sign/<version>)")
    parser.add_argument("--key", help="the SSH key to sign with (default: git config user.signingkey)")
    args = parser.parse_args()

    version = args.version.removeprefix("v")
    tag = f"v{version}"
    release = find_release(tag)
    names = sorted(a["name"] for a in release["assets"] if a["name"] not in (SUMS, SIGNATURE))
    if not names:
        sys.exit(f"{tag} has no files.")
    folder = Path(args.dir) if args.dir else Path(tempfile.gettempdir()) / "winnut-ng-sign" / version
    state = "draft" if release.get("draft") else "published"

    if args.check:
        have = {a["name"] for a in release["assets"]}
        if SUMS not in have or SIGNATURE not in have:
            sys.exit(f"{tag} ({state}) isn't signed: it has no {SUMS} and {SIGNATURE}.")
        hashes = download(tag, release, folder, names + [SUMS, SIGNATURE])
        verify(folder)
        listed = {}
        for line in (folder / SUMS).read_text(encoding="utf-8").splitlines():
            digest, name = line[:64], line[66:]
            listed[name] = digest
        for name in names:
            if listed.get(name) != hashes[name]:
                sys.exit(f"{name} isn't the file that was signed: {hashes[name]}, signed {listed.get(name, 'nothing')}.")
        print(f"{tag} ({state}): the signature is valid and covers all {len(names)} files.")
        return

    hashes = download(tag, release, folder, names)
    (folder / SUMS).write_bytes("".join(f"{hashes[n]}  {n}\n" for n in names).encode())
    run("ssh-keygen", "-Y", "sign", "-f", signing_key(args.key), "-n", NAMESPACE, str(folder / SUMS))
    verify(folder)
    if args.no_upload:
        print(f"Signed {tag} ({state}) in {folder}, not uploaded.")
        return
    run("gh", "release", "upload", tag, "--repo", REPO, "--clobber", str(folder / SUMS), str(folder / SIGNATURE))
    print(f"Signed {tag} ({state}): {SUMS} and {SIGNATURE} uploaded.")
    print((folder / SUMS).read_text(encoding="utf-8").rstrip())


if __name__ == "__main__":
    main()
