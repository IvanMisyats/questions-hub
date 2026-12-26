#!/bin/bash
# Builds the solution and runs all tests: the unit tests, and next to them the integration tests in parts that run at once.
# Usage, with Docker running: tools/run-tests.sh
# The logs stay in QuestionsHub.IntegrationTests/bin/parts/. Exit code 0 = everything passed and no integration test was skipped.
#
# Every part is a process with a PostgreSQL container of its own and a copy of the output folder of its own, in a folder of its
# own: the tests keep uploads next to the output (../uploads), and processes that share them delete each other's files. The
# copies are inside the repository, because some tests look for its files in the parent folders.

cd "$(dirname "$0")/.." || exit 1

# One part per line: what the names of its test classes start with. A last part takes every class that no line names, so a
# new class is never left out. The parts should take about the same time; no name may be the beginning of another.
parts=(
  "Agent"
  "Editor"
  "Changeset Favorites"
  "ManageI ManageE Import"
  "ManageC ManageM ManageP ManageR"
  "Training Uploaded"
  "Shvager Home PackageS PackageO"
  "PackageV"
  "Search"
)

docker info > /dev/null 2>&1 || { echo "Docker isn't running: the integration tests would be skipped." >&2; exit 1; }
dotnet build --nologo -v quiet || exit 1

work=QuestionsHub.IntegrationTests/bin/parts
rm -rf "$work"
mkdir -p "$work"

# With "IntegrationTests." in front the filter matches the names of classes, not of methods
filters=()
rest=""
for part in "${parts[@]}"; do
  filter=""
  for name in $part; do
    filter+="${filter:+|}FullyQualifiedName~IntegrationTests.$name"
    rest+="${rest:+&}FullyQualifiedName!~IntegrationTests.$name"
  done
  filters+=("$filter")
done
filters+=("$rest")

pids=()
dotnet test QuestionsHub.UnitTests --no-build --nologo > "$work/unit.log" 2>&1 &
pids+=($!)
for i in "${!filters[@]}"; do
  (
    mkdir "$work/$i" && cp -r QuestionsHub.IntegrationTests/bin/Debug/net10.0 "$work/$i/out" && cd "$work/$i/out" &&
      dotnet test QuestionsHub.IntegrationTests.dll --nologo --filter "${filters[$i]}" > "../../part$i.log" 2>&1
  ) &
  pids+=($!)
done

failed=0
for pid in "${pids[@]}"; do
  wait "$pid" || failed=1
done
for i in "${!filters[@]}"; do
  rm -rf "${work:?}/$i"
done

grep -hE "\[FAIL\]|^No test matches" "$work"/*.log | sort -u

# The totals of the last lines: "Passed!  - Failed:     0, Passed:  2233, Skipped:     2, Total: …"
totals() {
  cat "$@" | grep -E "^(Passed|Failed|Skipped)! +- Failed:" | tr -d ',' |
    awk '{ for (i = 1; i < NF; i++) { if ($i == "Failed:") f += $(i + 1); if ($i == "Passed:") p += $(i + 1); if ($i == "Skipped:") s += $(i + 1) } }
         END { printf "%d %d %d\n", p, f, s }'
}
read -r passed broken skipped < <(totals "$work/unit.log")
echo "Unit tests:        $passed passed, $broken failed, $skipped skipped"
read -r passed broken skipped < <(totals "$work"/part*.log)
echo "Integration tests: $passed passed, $broken failed, $skipped skipped"

[ "$failed" -eq 0 ] && [ "$skipped" -eq 0 ] && [ "$passed" -gt 0 ]
