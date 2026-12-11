#!/usr/bin/env python3
"""Validate and promote a tested release candidate without recompiling it."""
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys

TAG = re.compile(r"v0\.0\.0-preview\.(\d+)")


def run(*args):
    return subprocess.check_output(args, text=True).strip()


def latest_release():
    repo = os.environ["GITHUB_REPOSITORY"]
    tags = run("gh", "api", "--paginate", f"repos/{repo}/releases?per_page=100",
               "--jq", '.[] | select(.draft == false) | .tag_name').splitlines()
    versions = [(int(m.group(1)), tag) for tag in tags if (m := TAG.fullmatch(tag))]
    return (max(versions)[1], max(versions)[0]) if versions else ("none", 2)


def sha256(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def expected_files(preview):
    return {"fingerprint.json", "cte-examples.html", "README.md"} | {
        f"EF.PostgresExtensions.{major}.0.0-preview.{preview}.{extension}"
        for major in (9, 10, 11) for extension in ("nupkg", "snupkg")
    }


def validate_candidate(directory, tree):
    data = json.loads((directory / "manifest.json").read_text())
    if data["format"] != 1 or data["tree"] != tree:
        raise ValueError("Candidate does not match the merged Git tree")
    match = TAG.fullmatch(data["tag"])
    if not match:
        raise ValueError("Invalid candidate version")
    expected = expected_files(int(match.group(1)))
    if set(data["files"]) != expected:
        raise ValueError("Incomplete candidate")
    for name, digest in data["files"].items():
        if sha256(directory / name) != digest:
            raise ValueError(f"Candidate hash mismatch: {name}")
    return data


def manifest(directory):
    preview = int(os.environ["PACKAGE_PREVIEW"])
    data = {
        "format": 1,
        "tree": run("git", "rev-parse", "HEAD^{tree}"),
        "commit": run("git", "rev-parse", "HEAD"),
        "baseline": os.environ["BASELINE_TAG"],
        "tag": f"v0.0.0-preview.{preview}",
        "files": {name: sha256(directory / name) for name in sorted(expected_files(preview))},
    }
    (directory / "manifest.json").write_text(json.dumps(data, indent=2) + "\n")
    validate_candidate(directory, data["tree"])
    print(f"Prepared immutable candidate {data['tag']} for tree {data['tree']}")


def output(**values):
    with open(os.environ["GITHUB_OUTPUT"], "a") as stream:
        for key, value in values.items():
            stream.write(f"{key}={value}\n")


def promote(directory):
    output(created="false")
    sha = os.environ["GITHUB_SHA"]
    tree = run("git", "rev-parse", "HEAD^{tree}")
    data = validate_candidate(directory, tree)
    repo = os.environ["GITHUB_REPOSITORY"]
    latest, previous = latest_release()
    if latest != "none":
        import tempfile
        with tempfile.TemporaryDirectory() as temp:
            run("gh", "release", "download", latest, "--repo", repo,
                "--pattern", "fingerprint.json", "--dir", temp)
            if (Path(temp) / "fingerprint.json").read_bytes() == (directory / "fingerprint.json").read_bytes():
                print("No changes in compiled package payload or build assets; skipping release.")
                return
    if data["baseline"] != latest or data["tag"] != f"v0.0.0-preview.{previous + 1}":
        raise ValueError("Stale candidate version: rerun the main workflow to prepare against the latest release.")
    if run("git", "ls-remote", "origin", "refs/heads/main").split()[0] != sha:
        print("Superseded main commit; skipping release.")
        return
    tag = data["tag"]
    assets = [str(directory / name) for name in sorted(data["files"]) if name != "README.md"]
    # Upload the exact candidate assets; no dotnet build or pack on promotion.
    subprocess.run(["gh", "release", "create", tag, *assets, str(directory / "manifest.json"),
                    "--repo", repo, "--target", sha, "--title", tag, "--prerelease",
                    "--notes", f"Verified candidate built from {data['commit']}, merged as {sha}."], check=True)
    output(tag=tag, created="true")


if __name__ == "__main__":
    if sys.argv[1] == "manifest":
        manifest(Path(sys.argv[2]))
    else:
        promote(Path(sys.argv[1]))
