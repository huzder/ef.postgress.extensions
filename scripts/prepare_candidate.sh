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
    dotnet pack ef.postgress.extensions/ef.postgress.extensions.csproj -c Release --no-build \
        -p:EfCoreMajor="$ef" -p:PackagePreview="$PACKAGE_PREVIEW" -p:ContinuousIntegrationBuild=true \
        -p:CteExamplesHtml="$PWD/candidate/cte-examples.html" \
        -p:PackageReadmeSource="$PWD/candidate/README.md" -o candidate
done
python3 scripts/promote_candidate.py verify-repack candidate tested-packages
# Fingerprint builds are deliberately separate, version-neutral probes.
python3 scripts/package_fingerprint.py candidate/fingerprint.json
python3 scripts/promote_candidate.py manifest candidate
