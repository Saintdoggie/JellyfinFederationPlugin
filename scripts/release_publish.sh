#!/bin/bash
# Prepare the exact ZIP and manifest checksum BEFORE running QA and staging the release.
# Use scripts/release_prepare.py checksum TAG ZIP. Run the gate and review the staged tree.
# scripts/release_publish.sh TAG TITLE NOTES COMMIT_MESSAGE_FILE
set -euo pipefail
V=$1; TITLE=$2; NOTES=$3; MSG=$4
cd "$(git rev-parse --show-toplevel)"
Z="artifacts/releases/$V/Jellyfin.Federation.zip"
ADDIN="artifacts/plex-addin/Jellyfin.Plugin.Federation.Plex-$V.zip"
PLEX="artifacts/plex-plugin/jellyfin-federation-plex_$V.zip"
python3 -I scripts/release_prepare.py verify "$V" "$Z"
test -s "$NOTES" && test -s "$MSG" || exit 1
# Only the reviewed index may ship. Local notes, including untracked files, stay local.
git diff --exit-code
git diff --cached --check
if git diff --cached --quiet; then echo 'Stage and review release files first'; exit 1; fi
if git diff --cached --name-only | grep -E '(^|/)(WORKLOG|HANDOFF|APP-PLAYBACK-FIX)\.md$'; then exit 1; fi
DENY=$HOME/.config/federation-release-denylist
test -s "$DENY" || { echo "Missing private release denylist"; exit 1; }
# grep returns 1 for no matches; invalid patterns and read failures also stop publication.
if git diff --cached --no-ext-diff | grep '^+' | grep -iE -f "$DENY" >/dev/null; then
    echo 'Personal data in diff'; exit 1
else
    rc=("${PIPESTATUS[@]}"); [[ ${rc[0]} == 0 && ${rc[2]} == 1 ]] || exit 1
fi
git fetch -q origin master
BASE=$(git rev-parse origin/master)
test "$(git rev-parse HEAD)" = "$BASE" || { echo 'Release HEAD must equal origin/master before the reviewed commit'; exit 1; }
if git ls-remote --exit-code origin "refs/tags/$V" >/dev/null; then echo 'Tag already exists'; exit 1; else test "$?" = 2; fi
TREE=$(git write-tree)
python3 scripts/qa.py test --reuse
python3 -I scripts/release_prepare.py verify "$V" "$Z"
python3 -I scripts/release_prepare.py verify-plex "$V" "$ADDIN" "$PLEX"
test "$(git write-tree)" = "$TREE"
test "$(git rev-parse HEAD)" = "$BASE"
git diff --exit-code
git commit -q -F "$MSG"
test "$(git rev-parse 'HEAD^{tree}')" = "$TREE"
SHA=$(git rev-parse HEAD)
test "$(git show -s --format=%P "$SHA")" = "$BASE"
git push origin "$SHA:refs/heads/master"
gh release create "$V" "$Z" "$ADDIN" "$PLEX" --target "$SHA" --title "$TITLE" --notes-file "$NOTES"
for asset in "$Z" "$ADDIN" "$PLEX"; do
    gh release download "$V" -p "${asset##*/}" -O - | cmp "$asset" -
done
git ls-remote origin refs/heads/master "refs/tags/$V"
