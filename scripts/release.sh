#!/usr/bin/env bash
set -euo pipefail
# Run only from the protected main-push release job after the test matrix.
cd "$(git rev-parse --show-toplevel)"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

# An unchanged or superseded build must not trigger automatic NuGet publication.
echo "created=false" >> "$GITHUB_OUTPUT"

git fetch --tags --force origin
# Older queued workflows must never publish over a newer main commit.
if [[ "$(git ls-remote origin refs/heads/main | cut -f1)" != "$GITHUB_SHA" ]]; then
    echo "Superseded main commit; skipping release."
    exit 0
fi

python3 scripts/package_fingerprint.py "$work/fingerprint.json"

# Tags are release-series versions; package major remains the EF major.
latest="$(git tag --list 'v0.0.0-preview.*' --sort=-version:refname | head -n1 || true)"
next=3
if [[ -n "$latest" ]]; then
    [[ "$latest" =~ ^v0\.0\.0-preview\.([0-9]+)$ ]] || { echo "Unexpected release tag $latest"; exit 1; }
    next=$((10#${BASH_REMATCH[1]} + 1))
    # Fail closed if the release or baseline asset is missing, rather than
    # guessing and creating duplicate releases.
    gh release download "$latest" --pattern fingerprint.json --dir "$work/previous"
    if cmp -s "$work/fingerprint.json" "$work/previous/fingerprint.json"; then
        echo "No changes in compiled package payload or build assets; skipping release."
        echo "No package changes; no release." >> "$GITHUB_STEP_SUMMARY"
        exit 0
    fi
fi

tag="v0.0.0-preview.$next"
mkdir -p "$work/packages"
: "${CTE_EXAMPLES_HTML:?Missing documentation from successful E2E tests}"
test -s "$CTE_EXAMPLES_HTML"
cp "$CTE_EXAMPLES_HTML" "$work/cte-examples.html"
cp README.md "$work/README.md"
printf '\n[CTE examples: executed C# and PostgreSQL logs](https://github.com/huzder/ef.postgress.extensions/releases/download/%s/cte-examples.html)\n' "$tag" >> "$work/README.md"
for ef in 9 10 11; do
    # Rebuild, rather than pack the version-neutral probe outputs.
    dotnet build ef.postgress.extensions/ef.postgress.extensions.csproj -c Release -t:Rebuild \
        -p:EfCoreMajor="$ef" -p:PackagePreview="$next" -p:ContinuousIntegrationBuild=true
    dotnet pack ef.postgress.extensions/ef.postgress.extensions.csproj -c Release --no-build \
        -p:EfCoreMajor="$ef" -p:PackagePreview="$next" -p:ContinuousIntegrationBuild=true \
        -p:CteExamplesHtml="$work/cte-examples.html" -p:PackageReadmeSource="$work/README.md" -o "$work/packages"
    test -f "$work/packages/EF.PostgresExtensions.$ef.0.0-preview.$next.nupkg"
    test -f "$work/packages/EF.PostgresExtensions.$ef.0.0-preview.$next.snupkg"
done

# Check again after building. Release creation uploads all assets before publishing.
if [[ "$(git ls-remote origin refs/heads/main | cut -f1)" != "$GITHUB_SHA" ]]; then
    echo "Superseded main commit; skipping release."
    exit 0
fi
# A previous interrupted gh invocation may have left a draft. Do not overwrite
# a published release or an existing tag.
if gh release view "$tag" --json isDraft --jq '.isDraft' > "$work/draft" 2>/dev/null; then
    if [[ "$(cat "$work/draft")" != true ]]; then
        echo "Release already exists: $tag"; exit 1
    fi
    gh release delete "$tag" --yes
fi
gh release create "$tag" "$work"/packages/*.nupkg "$work"/packages/*.snupkg "$work/fingerprint.json" "$work/cte-examples.html" \
    --target "$GITHUB_SHA" --title "$tag" --prerelease \
    --notes "EF Core 9, 10 and 11 packages. Built from $GITHUB_SHA; PostgreSQL, trim and NativeAOT checks passed."
echo "tag=$tag" >> "$GITHUB_OUTPUT"
echo "created=true" >> "$GITHUB_OUTPUT"
echo "Published $tag (EF packages 9/10/11.0.0-preview.$next)." >> "$GITHUB_STEP_SUMMARY"
