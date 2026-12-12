import unittest
from subprocess import CompletedProcess
from unittest.mock import patch

from release_initiative import (
    MAX_TITLE_LENGTH,
    get_parent_issue,
    is_empty_draft_release,
    parse_marker,
    release_candidates,
    release_title,
    render_body,
    root_release_candidates,
)


class ReleaseInitiativeTests(unittest.TestCase):
    def test_only_new_empty_draft_releases_are_eligible(self):
        self.assertTrue(is_empty_draft_release({
            "action": "created",
            "release": {"draft": True, "body": ""},
        }))
        self.assertTrue(is_empty_draft_release({
            "action": "created",
            "release": {"draft": True, "body": " \n "},
        }))
        self.assertFalse(is_empty_draft_release({
            "action": "published",
            "release": {"draft": False, "body": ""},
        }))
        self.assertFalse(is_empty_draft_release({
            "action": "created",
            "release": {"draft": False, "body": ""},
        }))
        self.assertFalse(is_empty_draft_release({
            "action": "created",
            "release": {"draft": True, "body": "Release notes"},
        }))

    def test_selects_only_open_root_issues_with_next_release_label(self):
        issues = [
            {
                "number": 22,
                "title": "Grouping sets",
                "state": "open",
                "labels": [{"name": "next-release"}],
                "parent_issue_url": None,
            },
            {
                "number": 17,
                "title": "Recursive CTEs",
                "state": "open",
                "labels": [{"name": "NEXT-RELEASE"}],
                "parent_issue_url": None,
            },
            {
                "number": 18,
                "title": "Nested task",
                "state": "open",
                "labels": [{"name": "next-release"}],
                "parent_issue_url": "https://api.github.com/repos/o/r/issues/10",
            },
            {
                "number": 19,
                "title": "Closed task",
                "state": "closed",
                "labels": [{"name": "next-release"}],
                "parent_issue_url": None,
            },
            {
                "number": 20,
                "title": "PR",
                "state": "open",
                "pull_request": {},
                "labels": [{"name": "next-release"}],
                "parent_issue_url": None,
            },
        ]

        self.assertEqual([17, 22], [
            issue["number"] for issue in release_candidates(issues)
        ])

    def test_fetches_parent_metadata_when_issue_list_omits_it(self):
        issues = [
            {
                "number": 17,
                "title": "Recursive CTEs",
                "state": "open",
                "labels": [{"name": "next-release"}],
            },
            {
                "number": 18,
                "title": "Already nested",
                "state": "open",
                "labels": [{"name": "next-release"}],
            },
        ]
        with patch(
            "release_initiative.get_parent_issue",
            side_effect=[
                None,
                {"number": 10},
            ],
        ) as get_issue:
            selected = root_release_candidates("o/r", issues)

        self.assertEqual([17], [issue["number"] for issue in selected])
        self.assertEqual(2, get_issue.call_count)

    def test_reads_existing_parent_from_response_headers_and_body(self):
        response = CompletedProcess(
            ["gh", "api"],
            0,
            (
                "HTTP/2.0 200 OK\n"
                "Content-Type: application/json\n\n"
                '{"number": 10, "html_url": "https://github.com/o/r/issues/10"}'
            ),
            "",
        )
        with patch("release_initiative.subprocess.run", return_value=response):
            parent = get_parent_issue("o/r", 17)

        self.assertEqual(10, parent["number"])

    def test_title_includes_each_issue_title_and_respects_github_limit(self):
        issues = [
            {"title": "Recursive CTEs"},
            {"title": "Window functions"},
            {"title": "NULL ordering"},
        ]

        title = release_title(issues)

        self.assertIn("Recursive CTEs", title)
        self.assertIn("Window functions", title)
        self.assertIn("NULL ordering", title)
        self.assertLessEqual(len(title), MAX_TITLE_LENGTH)
        self.assertLessEqual(
            len(release_title([{"title": "A" * 300}])),
            MAX_TITLE_LENGTH,
        )

    def test_parent_body_snapshots_all_child_numbers_and_escapes_titles(self):
        issues = [
            {
                "number": 17,
                "title": "Recursive `CTE` [support]",
                "html_url": "https://github.com/o/r/issues/17",
            },
            {
                "number": 20,
                "title": "Explicit null ordering",
                "html_url": "https://github.com/o/r/issues/20",
            },
        ]

        body = render_body(501, issues)

        self.assertEqual([17, 20], parse_marker(body, 501))
        self.assertIsNone(parse_marker(body, 500))
        self.assertIn("``Recursive `CTE` [support]``", body)
        self.assertIn("[#20](https://github.com/o/r/issues/20)", body)


if __name__ == "__main__":
    unittest.main()
