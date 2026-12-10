#!/usr/bin/env python3
"""Build the static landing page exclusively from an uploaded NuGet release."""
import argparse
import html
import json
from pathlib import Path
import re
import shutil

BASE = "https://github.com/huzder/ef.postgress.extensions"
SCENARIOS = (
    ("lock-update", "Claim a batch"),
    ("dependent", "CTE chain"),
    ("update-join", "UPDATE FROM"),
    ("update", "OLD / NEW"),
    ("row-locks", "Row locks"),
    ("insert", "INSERT SELECT"),
    ("delete-join", "DELETE USING"),
)


def build(source: Path, release_dir: Path, tag: str, output: Path):
    match = re.fullmatch(r"v0\.0\.0-preview\.(\d+)", tag)
    if not match:
        raise ValueError(f"Unexpected release tag: {tag}")
    preview = match.group(1)
    marker = json.loads((release_dir / "nuget-published.json").read_text())
    expected = {f"{major}.0.0-preview.{preview}" for major in (9, 10, 11)}
    if (marker.get("tag") != tag or marker.get("packageId") != "EF.PostgresExtensions"
            or marker.get("status") != "uploaded" or set(marker.get("versions", [])) != expected):
        raise ValueError("Release does not contain the expected NuGet publication marker.")
    document = (release_dir / "cte-examples.html").read_text(encoding="utf-8")
    # The executable docs renderer emits a deterministic section structure.
    # Fail closed if the released document no longer matches that contract.
    sections = dict(re.findall(r'<section id="([\w-]+)">(.*?)</section>', document, re.S))
    if len(sections) < len(SCENARIOS):
        raise ValueError("Missing released executable examples.")
    tabs, panels = [], []
    for index, (key, label) in enumerate(SCENARIOS):
        section = sections[key]
        heading = re.search(r"<h2>(.*?)</h2><p>(.*?) · <a href=\"([^\"]+)\">Test source</a></p>", section, re.S)
        code = re.search(r"<h3>C# / LINQ</h3><pre><code>(.*?)</code></pre>", section, re.S)
        sql = re.search(r"<details open><summary>EF Core 10 · PostgreSQL [^<]+</summary>.*?<pre><code>(.*?)</code></pre>", section, re.S)
        if not heading or not code or not sql:
            raise ValueError(f"Missing EF Core 10 capture in {key}")
        title, description, source_link = heading.groups()
        if not source_link.startswith(BASE + "/blob/"):
            raise ValueError(f"Unexpected test source link in {key}")
        selected = index == 0
        # Treat captured content as text, even if an upstream renderer changes.
        esc = lambda value: html.escape(html.unescape(value), quote=True)
        tabs.append(f'<button type="button" id="tab-{key}" class="tab" role="tab" aria-controls="panel-{key}" aria-selected="{str(selected).lower()}" tabindex="{0 if selected else -1}" data-example="{key}">{html.escape(label)}</button>')
        panels.append(f'<section id="panel-{key}" role="tabpanel" aria-labelledby="tab-{key}" tabindex="0" class="example-panel"{" hidden" if not selected else ""}><div class="panel-heading"><div><h3>{esc(title)}</h3><p>{esc(description)}</p></div><a href="{esc(source_link)}">Test source ↗</a></div><div class="code-pair"><div class="code-box"><div class="code-bar">C# / LINQ<button class="copy" type="button" data-copy="cs-{key}">Copy</button></div><pre><code id="cs-{key}">{esc(code.group(1))}</code></pre></div><div class="code-box sql"><div class="code-bar">PostgreSQL server log · first execution<button class="copy" type="button" data-copy="sql-{key}">Copy</button></div><pre><code id="sql-{key}">{esc(sql.group(1))}</code></pre></div></div><p class="micro" style="margin:12px 0 0"><a href="examples.html#{key}">All executions, EF versions and bind details →</a></p></section>')
    replacements = {
        "@@PREVIEW@@": preview,
        "@@RELEASE_URL@@": f"{BASE}/releases/tag/{tag}",
        "@@CASE_COUNT@@": str(len(sections)),
        "@@TABS@@": "\n".join(tabs),
        "@@PANELS@@": "\n".join(panels),
    }
    page = (source / "index.html").read_text(encoding="utf-8")
    for key, value in replacements.items():
        if key not in page:
            raise ValueError(f"Missing template token {key}")
        page = page.replace(key, value)
    if re.search(r"@@[A-Z_]+@@", page):
        raise ValueError("Unresolved template token.")
    output.mkdir(parents=True, exist_ok=True)
    for name in ("style.css", "app.js", "mark.svg", "robots.txt", "sitemap.xml", ".nojekyll"):
        shutil.copyfile(source / name, output / name)
    (output / "index.html").write_text(page, encoding="utf-8")
    # The actual released artifact is served as a normal browsable page.
    document = document.replace("<body><main>", '<body><main><p><a href="./">← EF.PostgresExtensions home</a></p>', 1)
    (output / "examples.html").write_text(document, encoding="utf-8")
    print(f"Built {tag}: {len(sections)} verified examples; {len(SCENARIOS)} featured scenarios.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--source", type=Path, default=Path("site"))
    parser.add_argument("--release-dir", type=Path, required=True)
    parser.add_argument("--tag", required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    build(args.source, args.release_dir, args.tag, args.output)
