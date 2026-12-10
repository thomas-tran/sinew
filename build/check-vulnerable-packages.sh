#!/usr/bin/env bash
# Usage: check-vulnerable-packages.sh <solution or project>
#
# Fails when a package anywhere in the dependency graph, direct or transitive, has a known vulnerability on nuget.org. It reads the
# JSON report, not the console text, and a listing that could not run is a failure, not a pass: `dotnet package list` exits 0 and
# prints no report when a source refuses it, and restore's own audit did not report GHSA-rqwp-67g9-2w53 on the day it was published.
set -euo pipefail

target=$1
python=${PYTHON:-python3}
report=$(mktemp)
errors=$(mktemp)
trap 'rm -f "$report" "$errors"' EXIT

if ! dotnet package list --project "$target" --vulnerable --include-transitive --format json > "$report" 2> "$errors" \
  || grep -qi "error" "$errors"; then
  cat "$errors" >&2
  echo "::error title=Vulnerability check did not run::The vulnerable-package listing failed, so nothing was checked."
  exit 1
fi

"$python" - "$report" <<'PY'
import json, sys

with open(sys.argv[1], encoding="utf-8") as f:
    report = json.load(f)

if "https://api.nuget.org/v3/index.json" not in report.get("sources", []) or not report.get("projects"):
    print("::error title=Vulnerability check did not run::The report did not come from nuget.org or lists no projects.")
    sys.exit(1)

problems = [p for project in report["projects"] for p in project.get("problems", [])] + report.get("problems", [])
for problem in problems:
    print(f"::error title=Vulnerability check problem::{problem.get('text', problem)}")

found = 0
for project in report["projects"]:
    for framework in project.get("frameworks", []):
        for package in framework.get("topLevelPackages", []) + framework.get("transitivePackages", []):
            for advisory in package.get("vulnerabilities", []):
                found += 1
                print(f"::error title=Vulnerable dependency::{project['path']} [{framework['framework']}]: "
                      f"{package['id']} {package['resolvedVersion']} ({advisory['severity']}) {advisory['advisoryurl']}")

print(f"Checked {len(report['projects'])} projects: {found} vulnerable package references, {len(problems)} problems.")
sys.exit(1 if found or problems else 0)
PY
