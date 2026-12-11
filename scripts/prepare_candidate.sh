#!/usr/bin/env bash
set -euo pipefail
: "$PACKAGE_PREVIEW"
: "$BASELINE_TAG"
mkdir -p candidate
cp docs/cte-examples.html candidate/
cp README.md candidate/README.md
tag="v0.0.0-preview.$PACKAGE_PREVIEW"
printf '\n[CTE examples: executed C# and PostgreSQL logs](https://github.com/huzder/ef.postgress.extensions/releases/download/%s/cte-examples.html)\n' "$tag" >> candidate/README.md
# Repack the binaries already compiled and exercised by the matrix. Only
# the generated documentation and version-specific README are added.
for ef in 9 10 11; do
    # The artifact carries the original assets file, but the fresh runner
    # has no global NuGet cache. Restore without building and verify that
    # the resolved packages are identical to those used by the test job.
    snapshot="$(mktemp -d)"
    for project in ef.postgress.extensions ef.postgress.extensions.Generator; do
        cp "$project/obj/ef$ef/project.assets.json" "$snapshot/$project.json"
    done
    dotnet restore ef.postgress.extensions/ef.postgress.extensions.csproj --force \
        -p:EfCoreMajor="$ef" -p:PackagePreview="$PACKAGE_PREVIEW" -p:Configuration=Release
    python3 - "$snapshot" "$ef" <<'PY'
import json, pathlib, sys
snapshot, major = pathlib.Path(sys.argv[1]), sys.argv[2]
for project in ("ef.postgress.extensions", "ef.postgress.extensions.Generator"):
    before = json.loads((snapshot / (project + ".json")).read_text())
    after = json.loads(pathlib.Path(project, "obj", "ef" + major, "project.assets.json").read_text())
    def packages(assets):
        return {name: value.get("sha512") for name, value in assets["libraries"].items()
                if value["type"] == "package"}
    if packages(before) != packages(after):
        raise SystemExit("Resolved dependencies changed since tests: " + project)
PY
    rm -rf "$snapshot"
    dotnet pack ef.postgress.extensions/ef.postgress.extensions.csproj -c Release --no-build \
        -p:EfCoreMajor="$ef" -p:PackagePreview="$PACKAGE_PREVIEW" -p:ContinuousIntegrationBuild=true \
        -p:CteExamplesHtml="$PWD/candidate/cte-examples.html" \
        -p:PackageReadmeSource="$PWD/candidate/README.md" -o candidate
done
python3 scripts/promote_candidate.py verify-repack candidate tested-packages
# Fingerprint builds are deliberately separate, version-neutral probes.
python3 scripts/package_fingerprint.py candidate/fingerprint.json
python3 scripts/promote_candidate.py manifest candidate
