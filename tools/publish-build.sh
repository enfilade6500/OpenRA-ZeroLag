#!/bin/sh
# publish-build.sh: publish a built OpenRA.Game.dll as the single commit of branch build/<channel>,
# where tools/openra-update fetches it from. Run by .github/workflows/zerolag-build.yml after "make".
#
#   tools/publish-build.sh <OpenRA.Game.dll> <channel> <version> [remote]
#
# Run from the root of a checkout of the commit the DLL was built from. The published commit has no
# parent and replaces the branch (a forced push), so the branch holds one build and never grows:
#   OpenRA.Game.dll, OpenRA.Game.dll.sha256
#   BUILD                    version=, commit=, branch=, for= (the OpenRA release it replaces a file of), built=
#   tools/openra-grab, tools/openra-replay-digest, tools/openra-update
set -eu

[ $# -ge 3 ] || { sed -n '2,5p' "$0" | sed 's/^# \{0,1\}//' >&2; exit 2; }
DLL=$1
CHANNEL=$2
VERSION=$3
REMOTE=${4:-origin}

# The OpenRA release this fork replaces OpenRA.Game.dll of; openra-update refuses to install a build onto another.
OPENRA_RELEASE=release-20250330

GITDIR=$(git rev-parse --absolute-git-dir)
SOURCE=$(git rev-parse HEAD)
T=$(mktemp -d)
trap 'rm -rf "$T"' EXIT

mkdir -p "$T/tree/tools"
cp "$DLL" "$T/tree/OpenRA.Game.dll"
(cd "$T/tree" && sha256sum OpenRA.Game.dll > OpenRA.Game.dll.sha256)
cp tools/openra-grab "$T/tree/tools/openra-grab"
cp tools/replay-digest.py "$T/tree/tools/openra-replay-digest"
cp tools/openra-update "$T/tree/tools/openra-update"
chmod 755 "$T/tree/tools/"*
chmod 644 "$T/tree/OpenRA.Game.dll" "$T/tree/OpenRA.Game.dll.sha256"
cat > "$T/tree/BUILD" <<BUILD
version=$VERSION
commit=$SOURCE
branch=$CHANNEL
for=$OPENRA_RELEASE
built=$(date -u +%Y-%m-%dT%H:%M:%SZ)
BUILD

# A commit of exactly these files, made through a throwaway index so the checkout's own index is untouched
GIT_INDEX_FILE=$T/index
export GIT_INDEX_FILE
(cd "$T/tree" && git --git-dir="$GITDIR" --work-tree=. add -A .)
tree=$(git --git-dir="$GITDIR" write-tree)
commit=$(GIT_AUTHOR_NAME='github-actions[bot]' GIT_AUTHOR_EMAIL='41898282+github-actions[bot]@users.noreply.github.com' \
        GIT_COMMITTER_NAME='github-actions[bot]' GIT_COMMITTER_EMAIL='41898282+github-actions[bot]@users.noreply.github.com' \
        git --git-dir="$GITDIR" commit-tree "$tree" -m "$VERSION

Built from $SOURCE ($CHANNEL) for OpenRA $OPENRA_RELEASE.
sha256 $(cut -d' ' -f1 "$T/tree/OpenRA.Game.dll.sha256")  OpenRA.Game.dll")
unset GIT_INDEX_FILE

git push -f "$REMOTE" "$commit:refs/heads/build/$CHANNEL"
echo "Published $VERSION as $commit on build/$CHANNEL"
cat "$T/tree/BUILD" "$T/tree/OpenRA.Game.dll.sha256"
