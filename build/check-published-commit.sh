#!/usr/bin/env bash
# Usage: check-published-commit.sh <packages-dir> [published-list]
#
# For every .nupkg in <packages-dir>, asks nuget.org whether that id and version is already published and, if so, from which commit
# (the repository commit in its nuspec). Fails when one was published from a commit other than the one the package here was built from.
# Publishing cannot replace a version, so after a tag is moved a re-run would leave the old build on nuget.org while the GitHub release
# and the attestation describe the new one; that happened to 1.0.0-rc.1.3 (docs/engineering/release-mechanics.md).
# The file names of packages already published from this commit are written to [published-list], one per line, so they are not pushed again.
set -euo pipefail
shopt -s nullglob

dir=$1
published=${2:-/dev/null}
: > "$published"
flat=https://api.nuget.org/v3-flatcontainer
problems=0

nuspec_element() { sed -n "s:.*<$1>\(.*\)</$1>.*:\1:p" | head -n 1; }
nuspec_commit() { sed -n 's:.*<repository [^>]*commit="\([0-9a-f]*\)".*:\1:p' | head -n 1; }

packages=("$dir"/*.nupkg)
if [ "${#packages[@]}" -eq 0 ]; then
  echo "::error title=No packages::No .nupkg files in $dir."
  exit 1
fi

for package in "${packages[@]}"; do
  name=$(basename "$package")
  spec=$(unzip -p "$package" '*.nuspec')
  id=$(nuspec_element id <<< "$spec")
  version=$(nuspec_element version <<< "$spec")
  built=$(nuspec_commit <<< "$spec")
  if [ -z "$id" ] || [ -z "$version" ] || [ -z "$built" ]; then
    echo "::error title=Cannot read $name::Its nuspec has no id, version or repository commit."
    problems=$((problems + 1))
    continue
  fi

  remote=$(mktemp)
  status=$(curl -sS -o "$remote" -w '%{http_code}' "$flat/${id,,}/${version,,}/${id,,}.nuspec") || status="no answer"
  case "$status" in
    404)
      echo "$id $version is not on nuget.org."
      ;;
    200)
      on_nuget=$(nuspec_commit < "$remote")
      if [ "$on_nuget" = "$built" ]; then
        echo "$id $version is on nuget.org from this commit ($built)."
        echo "$name" >> "$published"
      else
        echo "::error title=$id $version is on nuget.org from another commit::nuget.org has $id $version built from commit '${on_nuget:-unknown}'; this run built it from $built. A version cannot be replaced, so nuget.org and the GitHub release would describe different builds. Release a new version instead of moving the tag."
        problems=$((problems + 1))
      fi
      ;;
    *)
      echo "::error title=Cannot ask nuget.org about $id $version::$status from $flat."
      problems=$((problems + 1))
      ;;
  esac
  rm -f "$remote"
done

[ "$problems" -eq 0 ]
