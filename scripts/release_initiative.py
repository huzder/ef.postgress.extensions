#!/usr/bin/env python3
"""Create a release parent issue and link its planned root issues."""
import json
import os
from pathlib import Path
import re
import subprocess


MARKER = re.compile(
    r"<!-- release-initiative:v1 release-id=(\d+) issue-numbers=([0-9,]+) -->"
)
TITLE_PREFIX = "Next release: "
MAX_TITLE_LENGTH = 256


def gh_api(endpoint, *arguments):
    result = subprocess.run(
        ["gh", "api", endpoint, *arguments],
        check=True,
        capture_output=True,
        text=True,
    )
    return json.loads(result.stdout)


def gh_api_pages(endpoint):
    pages = gh_api(endpoint, "--paginate", "--slurp")
    return [item for page in pages for item in page]


def get_parent_issue(repository, issue_number):
    endpoint = f"repos/{repository}/issues/{issue_number}/parent"
    result = subprocess.run(
        ["gh", "api", "--include", endpoint],
        capture_output=True,
        text=True,
    )
    statuses = re.findall(r"^HTTP/[^\r\n]*\s(\d{3})", result.stdout, re.MULTILINE)
    if not statuses:
        if result.returncode:
            raise subprocess.CalledProcessError(
                result.returncode,
                result.args,
                output=result.stdout,
                stderr=result.stderr,
            )
        raise RuntimeError("GitHub API response did not include an HTTP status")

    status = int(statuses[-1])
    if status == 404:
        return None
    if status != 200 or result.returncode:
        raise subprocess.CalledProcessError(
            result.returncode or 1,
            result.args,
            output=result.stdout,
            stderr=result.stderr,
        )

    response_body = re.split(r"\r?\n\r?\n", result.stdout)[-1]
    return json.loads(response_body)


def release_candidates(issues):
    candidates = []
    for issue in issues:
        if issue.get("pull_request") is not None or issue.get("state") != "open":
            continue
        labels = {label["name"].casefold() for label in issue.get("labels", [])}
        if "next-release" not in labels:
            continue
        if issue["parent_issue_url"] is None:
            candidates.append(issue)
    return sorted(candidates, key=lambda issue: issue["number"])


def root_release_candidates(repository, issues):
    eligible = []
    for issue in issues:
        if issue.get("pull_request") is not None or issue.get("state") != "open":
            continue
        labels = {label["name"].casefold() for label in issue.get("labels", [])}
        if "next-release" not in labels:
            continue
        parent = get_parent_issue(repository, issue["number"])
        eligible.append({**issue, "parent_issue_url": parent})
    return release_candidates(eligible)


def release_title(issues):
    titles = [" ".join(issue["title"].split()) for issue in issues]
    if not titles:
        raise ValueError("A release initiative needs at least one sub-issue")

    full_title = TITLE_PREFIX + "; ".join(titles)
    if len(full_title) <= MAX_TITLE_LENGTH:
        return full_title

    suffix = f" ... ({len(titles)} planned issues)"
    remaining = MAX_TITLE_LENGTH - len(TITLE_PREFIX) - len(suffix)
    detail = "; ".join(titles)
    return TITLE_PREFIX + detail[:remaining].rstrip() + suffix


def inline_code(text):
    longest_run = max(
        (len(match.group()) for match in re.finditer(r"`+", text)),
        default=0,
    )
    fence = "`" * (longest_run + 1)
    padding = " " if text.startswith("`") or text.endswith("`") else ""
    return f"{fence}{padding}{text}{padding}{fence}"


def issue_marker(release_id, issue_numbers):
    numbers = ",".join(str(number) for number in issue_numbers)
    return (
        f"<!-- release-initiative:v1 release-id={release_id} "
        f"issue-numbers={numbers} -->"
    )


def parse_marker(body, release_id):
    for match in MARKER.finditer(body or ""):
        if match.group(1) == str(release_id):
            return [int(number) for number in match.group(2).split(",")]
    return None


def render_body(release_id, issues):
    issue_numbers = [issue["number"] for issue in issues]
    marker = issue_marker(release_id, issue_numbers)
    planned_work = "\n".join(
        f"- [#{issue['number']}]({issue['html_url']}) - "
        f"{inline_code(' '.join(issue['title'].split()))}"
        for issue in issues
    )
    return (
        f"{marker}\n"
        "This parent issue tracks the planned changes for the published release. "
        "It is ready to close when all of its linked sub-issues are complete.\n\n"
        "## Planned changes\n\n"
        f"{planned_work}\n"
    )


def is_empty_draft_release(event):
    release = event.get("release", {})
    return (
        event.get("action") == "created"
        and release.get("draft") is True
        and not (release.get("body") or "").strip()
    )


def release_issues(repository):
    return gh_api_pages(
        f"repos/{repository}/issues?state=open&labels=next-release&per_page=100"
    )


def find_parent_issue(repository, release_id):
    matching = []
    for issue in gh_api_pages(
        f"repos/{repository}/issues?state=all&per_page=100"
    ):
        if issue.get("pull_request") is not None:
            continue
        if parse_marker(issue.get("body"), release_id) is not None:
            matching.append(issue)
    if len(matching) > 1:
        raise RuntimeError(
            f"Found multiple parent issues for release id {release_id}"
        )
    return matching[0] if matching else None


def create_parent_issue(repository, title, body):
    return gh_api(
        f"repos/{repository}/issues",
        "--method",
        "POST",
        "-f",
        f"title={title}",
        "-f",
        f"body={body}",
    )


def add_sub_issue(repository, parent_number, child_id):
    gh_api(
        f"repos/{repository}/issues/{parent_number}/sub_issues",
        "--method",
        "POST",
        "-F",
        f"sub_issue_id={child_id}",
    )


def attach_sub_issues(repository, parent, issue_numbers):
    parent_number = parent["number"]
    linked = {
        issue["number"]
        for issue in gh_api_pages(
            f"repos/{repository}/issues/{parent_number}/sub_issues?per_page=100"
        )
    }

    for number in issue_numbers:
        if number in linked:
            continue
        child = gh_api(f"repos/{repository}/issues/{number}")
        if child.get("pull_request") is not None:
            raise ValueError(f"Planned issue #{number} is a pull request")
        current_parent = get_parent_issue(repository, number)
        if current_parent:
            current_number = current_parent["number"]
            if current_number != parent_number:
                raise RuntimeError(
                    f"Issue #{number} already belongs to parent "
                    f"#{current_number}; refusing to replace it"
                )
        add_sub_issue(repository, parent_number, child["id"])
        linked.add(number)


def main():
    repository = os.environ["GITHUB_REPOSITORY"]
    if not re.fullmatch(r"[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+", repository):
        raise ValueError("Invalid GITHUB_REPOSITORY value")

    event = json.loads(Path(os.environ["GITHUB_EVENT_PATH"]).read_text())
    if not is_empty_draft_release(event):
        print("Skipping release: expected a newly created empty draft.")
        return

    release = event.get("release", {})
    release_id = release.get("id")
    if not isinstance(release_id, int) or release_id <= 0:
        raise ValueError("Release event has no valid release id")

    parent = find_parent_issue(repository, release_id)
    if parent is None:
        issues = root_release_candidates(repository, release_issues(repository))
        if not issues:
            print("No open root issues labeled next-release; no parent issue created.")
            return

        body = render_body(release_id, issues)
        if len(body) > 60_000:
            raise ValueError("Release issue content exceeds the safe body size limit")
        parent = create_parent_issue(
            repository,
            release_title(issues),
            body,
        )
        issue_numbers = [issue["number"] for issue in issues]
    else:
        issue_numbers = parse_marker(parent.get("body"), release_id)
        if not issue_numbers:
            raise ValueError(
                f"Existing parent issue #{parent['number']} has no child snapshot"
            )

    attach_sub_issues(repository, parent, issue_numbers)
    print(
        f"Release initiative issue #{parent['number']} now links "
        f"{len(issue_numbers)} planned issues: {parent['html_url']}"
    )


if __name__ == "__main__":
    main()
