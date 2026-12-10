#!/usr/bin/env python3
"""Render tested C# snippets next to PostgreSQL's own completed statement logs."""
import argparse
import html
import json
import pathlib
import re
import textwrap

CASES = {
    "single": ("Single CTE", "Filter a named row set and project its rows."),
    "dependent": ("Dependent CTE chain", "Each definition can reference earlier definitions."),
    "independent": ("Independent definitions and JOIN", "Combine independently filtered row sets."),
    "reuse": ("Repeated CTE reference", "Join a named result set to itself."),
    "aggregate": ("Aggregation", "Group the CTE rows, count them and calculate an average."),
    "union": ("Set operation", "Combine projections with UNION and remove duplicates."),
    "parameters": ("Parameters and query cache", "Reuse one expression with three parameter values, including an empty result."),
    "earlier": ("Reachable definitions only", "Unused LINQ expressions are not emitted into WITH."),
}
CASES.update({
    "update": ("UPDATE returning old and new", "PostgreSQL 18 row images, multiple SET expressions, server-side parameterization."),
    "update-new": ("UPDATE returning new", "Reuse a single mutation result in a join."),
    "delete": ("DELETE returning", "Materialize deleted rows."),
    "insert": ("INSERT SELECT returning", "Insert from a CTE and materialize inserted rows."),
    "insert-default": ("INSERT returning database defaults", "Omit columns and return the actual database-generated values."),
})
CASES.update({
    "update-join": ("UPDATE FROM with joined setters", "Use the complete joined row for SET and return native OLD/NEW."),
    "update-join-target": ("UPDATE selected joined entity", "Select the target from the inner side of a join."),
    "delete-join": ("DELETE USING", "Delete the selected target from a join."),
    "update-left": ("UPDATE with LEFT JOIN", "Preserve an outer join as a keyed derived source."),
    "update-cte": ("UPDATE with a CTE source", "Join a named SELECT definition and update the target once."),
})
CASES.update({
    "row-locks": ("Row locking modes", "Four PostgreSQL row lock strengths with NOWAIT and SKIP LOCKED."),
    "lock-update": ("Lock a batch and UPDATE returning", "Select available queue rows and mutate them atomically."),
})
MAJORS = (9, 10, 11)
SOURCE = "ef.postgress.extensions.Tests/EndToEnd/CteDocumentationTests.cs"
BASE = "https://github.com/huzder/ef.postgress.extensions"

def esc(value):
    return html.escape(str(value), quote=True)

def expected_executions(source, case_ids):
    """Use the E2E test's CaptureAsync contract, not a second count table."""
    counts = {}
    for key, count in re.findall(
        r'\bawait\s+CaptureAsync\(\s*db\s*,\s*"([\w-]+)"\s*,\s*(\d+)\s*\)\s*;', source
    ):
        if key in counts or int(count) < 1:
            raise ValueError(f"Invalid or duplicate CaptureAsync contract: {key}")
        counts[key] = int(count)
    if set(counts) != set(case_ids):
        raise ValueError(
            f"CaptureAsync contract mismatch: missing {sorted(set(case_ids) - set(counts))}, "
            f"unexpected {sorted(set(counts) - set(case_ids))}"
        )
    return counts


def validate_capture(capture, major, key, expected):
    if capture["Id"] != key:
        raise ValueError(f"Invalid capture ID: {major}/{key}: {capture['Id']}")
    actual = len(capture["Executions"])
    if actual != expected:
        raise ValueError(f"Invalid capture: {major}/{key}: expected {expected}, got {actual}")
    for entry in capture["Executions"]:
        if not re.match(r"WITH\b", entry["Sql"], re.I) or entry["Sql"] not in entry["Message"]:
            raise ValueError(f"Missing real WITH execution: {major}/{key}")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--captures", type=pathlib.Path, required=True)
    parser.add_argument("--source", type=pathlib.Path, default=pathlib.Path(SOURCE))
    parser.add_argument("--commit", required=True)
    parser.add_argument("--output", type=pathlib.Path, required=True)
    args = parser.parse_args()
    assert re.fullmatch(r"[a-f0-9]{40}", args.commit), "Invalid commit"
    source = args.source.read_text()
    snippets = {}
    for match in re.finditer(r"^\s*// snippet: ([\w-]+)\s*\n(.*?)^\s*// end-snippet\s*$", source, re.M | re.S):
        key, body = match.groups()
        if key in snippets:
            raise ValueError(f"Duplicate snippet {key}")
        snippets[key] = (textwrap.dedent(body).strip(), source[:match.start(2)].count("\n") + 1)
    if set(snippets) != set(CASES):
        raise ValueError(f"Unexpected snippets: {sorted(snippets)}")
    counts = expected_executions(source, snippets)

    parts = ["""<!doctype html>
<html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
<title>EF.PostgresExtensions — CTE examples</title>
<style>
:root{color-scheme:light dark;--bg:#f5f7fa;--panel:#fff;--ink:#182437;--muted:#52647b;--line:#d7dee8;--accent:#1766a4;--code:#f0f4f8}
@media(prefers-color-scheme:dark){:root{--bg:#10151c;--panel:#18212c;--ink:#e6edf6;--muted:#a9b9cc;--line:#344253;--accent:#82c5ff;--code:#111923}}
*{box-sizing:border-box}body{margin:0;background:var(--bg);color:var(--ink);font:15px/1.55 system-ui,sans-serif}
main{max-width:1500px;margin:auto;padding:32px 24px 64px}h1{font-size:clamp(1.7rem,3vw,2.6rem);line-height:1.15;margin:0 0 12px}h2{font-size:1.28rem;margin:0}h3{font-size:.8rem;text-transform:uppercase;letter-spacing:.08em;color:var(--muted);margin:0 0 8px}
p{margin:8px 0 16px}a{color:var(--accent)}.muted{color:var(--muted)}nav{display:flex;flex-wrap:wrap;gap:8px;margin:24px 0}nav a{border:1px solid var(--line);border-radius:6px;padding:6px 10px;text-decoration:none}
section,aside{background:var(--panel);border:1px solid var(--line);border-radius:10px;padding:20px;margin:18px 0}.pair{display:grid;grid-template-columns:minmax(0,1fr) minmax(0,1fr);gap:18px}.pair>div{min-width:0}
pre{margin:0 0 10px;background:var(--code);padding:14px;border-radius:6px;overflow:auto;font:13px/1.55 ui-monospace,SFMono-Regular,Consolas,monospace;tab-size:4}details{border:1px solid var(--line);border-radius:6px;padding:10px;margin-bottom:10px}summary{cursor:pointer;font-weight:650}details pre{margin-top:10px}.run{font-size:.78rem;color:var(--muted);font-weight:600;margin-top:12px}
@media(max-width:850px){.pair{grid-template-columns:1fr}main{padding:20px 12px}section,aside{padding:14px}}
</style></head><body><main><h1>EF.PostgresExtensions — CTE examples</h1>
<p>Executable C# snippets paired with actual PostgreSQL server logs. All examples assert their returned rows in E2E tests; SQL is not reconstructed from EF logging.</p>"""]
    parts.append(f'<p class="muted">Source commit <a href="{BASE}/commit/{args.commit}">{args.commit[:12]}</a> · EF Core 9 / 10 / 11</p>')
    parts.append('<nav aria-label="Examples">' + ''.join(f'<a href="#{key}">{esc(title)}</a>' for key, (title, _) in CASES.items()) + '</nav>')
    parts.append('<aside><h2>Setup</h2><p>Examples assume a configured Npgsql DbContext with a Messages entity (Id, State, Text). Import <code>ef.postgress.extensions</code> and <code>Microsoft.EntityFrameworkCore</code>. Execute via standard EF async operators; no custom execution helper is needed.</p></aside>')
    for key, (title, description) in CASES.items():
        code, line = snippets[key]
        parts.append(f'<section id="{key}"><h2>{esc(title)}</h2><p>{esc(description)} · <a href="{BASE}/blob/{args.commit}/{SOURCE}#L{line}">Test source</a></p><div class="pair"><div><h3>C# / LINQ</h3><pre><code>{esc(code)}</code></pre></div><div><h3>PostgreSQL server log</h3>')
        for major in MAJORS:
            capture = json.loads((args.captures / f"cte-captures-ef{major}" / f"{key}.json").read_text())
            validate_capture(capture, major, key, counts[key])
            opened = " open" if major == 10 else ""
            parts.append(f'<details{opened}><summary>EF Core {major} · PostgreSQL {esc(capture["PostgreSql"])}</summary>')
            for index, entry in enumerate(capture["Executions"], 1):
                parts.append(f'<div class="run">Execution {index}</div><pre><code>{esc(entry["Sql"])}</code></pre>')
                # Show the original log message and bind parameter detail without
                # leaking connection strings or unrelated server log records.
                log = entry["Message"] + ("\nDETAIL: " + entry["Detail"] if entry.get("Detail") else "")
                parts.append(f'<details><summary>Original server log</summary><pre><code>{esc(log)}</code></pre></details>')
            parts.append('</details>')
        parts.append('</div></div></section>')
    parts.append('<aside><h2>Scope</h2><p>Nonrecursive CTE definitions, SELECT consumers and INSERT/UPDATE/DELETE RETURNING with joins are covered. OLD/NEW requires PostgreSQL 18. Source-local row locks support all four strengths, NOWAIT and SKIP LOCKED. Recursive and correlated CTEs, explicit lock OF aliases and grouped or paginated mutation sources are not yet supported.</p><p>Scenario inspiration: <a href="https://learn.microsoft.com/sql/t-sql/queries/with-common-table-expression-transact-sql">Microsoft Learn: common table expressions</a>. PostgreSQL logs are captured from the disposable E2E database, with synthetic data only.</p></aside></main></body></html>')
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text("\n".join(parts), encoding="utf-8")

if __name__ == "__main__":
    main()
