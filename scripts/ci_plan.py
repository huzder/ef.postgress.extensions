#!/usr/bin/env python3
"""Decide on a full test run or promotion of an immutable PR candidate."""
import json
import os
from pathlib import Path
import re
import subprocess
import sys
from promote_candidate import latest_release, validate_candidate


def run(*args):
    return subprocess.check_output(args, text=True).strip()


def relevant(path):
    # Unknown files are conservative: a new build input must not silently
    # bypass tests. Only explicitly non-build paths are ignored.
    return not (path in ("README.md", "V2-SPIKE.md", ".gitignore")
                or path.startswith(("site/", ".idea/", "docs/"))
                or path in ("scripts/build_pages.py", ".github/workflows/pages.yml"))


def changed(base, head):
    if not base or not re.fullmatch(r"[0-9a-f]{40}", base) or base == "0" * 40:
        return True
    try:
        paths = run("git", "diff", "--name-only", "--no-renames", base, head)
    except subprocess.CalledProcessError:
        return True
    return any(relevant(path) for path in paths.splitlines())


def emit(**values):
    with open(os.environ["GITHUB_OUTPUT"], "a") as stream:
        for key, value in values.items():
            stream.write(f"{key}={value}\n")


def try_pr_candidate(event, tree, baseline):
    # Find the PR attached to the actual main commit. A candidate must come
    # from its successful pull_request workflow, not an arbitrary branch run.
    repo = os.environ["GITHUB_REPOSITORY"]
    sha = os.environ["GITHUB_SHA"]
    prs = json.loads(run("gh", "api", f"repos/{repo}/commits/{sha}/pulls"))
    for pr in prs:
        if not pr.get("merged_at") or pr["base"]["ref"] != "main" or pr.get("merge_commit_sha") != sha:
            continue
        # Only promote artifacts from this repository. Fork contributions
        # use the trusted main rebuild path after review/merge.
        if (pr.get("head", {}).get("repo") or {}).get("full_name") != repo:
            continue
        head = pr["head"]["sha"]
        runs = json.loads(run("gh", "api", f"repos/{repo}/actions/workflows/build.yml/runs?event=pull_request&status=success&head_sha={head}&per_page=100"))
        for workflow in runs["workflow_runs"]:
            if workflow["head_sha"] != head or workflow["event"] != "pull_request":
                continue
            if (workflow.get("head_repository") or {}).get("full_name") != repo:
                continue
            directory = Path("promoted")
            if directory.exists():
                import shutil
                shutil.rmtree(directory)
            try:
                run("gh", "run", "download", str(workflow["id"]), "--repo", repo,
                    "--name", "release-candidate", "--dir", str(directory))
                manifest = validate_candidate(directory, tree)
                if manifest["baseline"] != baseline:
                    raise ValueError("Candidate release baseline is stale")
                print(f"Promoting verified PR #{pr['number']} artifact from run {workflow['id']}")
                return True
            except (subprocess.CalledProcessError, ValueError, OSError) as error:
                print(f"Candidate unavailable or ineligible: {error}", file=sys.stderr)
    return False


def verified_main_base():
    # Compare to a successful main build, not merely the previous push:
    # GitHub concurrency can discard pending runs, and an earlier build
    # may have failed. A documentation-only follow-up must not hide that.
    repo = os.environ["GITHUB_REPOSITORY"]
    sha = os.environ["GITHUB_SHA"]
    runs = json.loads(run("gh", "api",
        f"repos/{repo}/actions/workflows/build.yml/runs?branch=main&event=push&status=success&per_page=100"))
    for item in runs["workflow_runs"]:
        base = item["head_sha"]
        if base == sha or not re.fullmatch(r"[0-9a-f]{40}", base):
            continue
        if subprocess.run(["git", "merge-base", "--is-ancestor", base, sha]).returncode == 0:
            return base
    return None


def main():
    event = json.loads(Path(os.environ["GITHUB_EVENT_PATH"]).read_text())
    kind = os.environ["GITHUB_EVENT_NAME"]
    sha = os.environ["GITHUB_SHA"]
    tree = run("git", "rev-parse", "HEAD^{tree}")
    baseline, previous = latest_release()
    preview = previous + 1
    if kind == "push" and try_pr_candidate(event, tree, baseline):
        emit(test="false", promote="true", preview=preview, baseline=baseline)
        return
    base = event["pull_request"]["base"]["sha"] if kind == "pull_request" else verified_main_base()
    needs_test = changed(base, sha)
    emit(test=str(needs_test).lower(), promote="false", preview=preview, baseline=baseline)
    print(f"Test required: {needs_test}; release baseline: {baseline}; candidate preview: {preview}")


if __name__ == "__main__":
    main()
