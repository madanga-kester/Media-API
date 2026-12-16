#!/usr/bin/env bash
# Runs the full solution test suite and writes the output to the given file.
set -uo pipefail
source /home/ubuntu/env.sh
cd /home/ubuntu/work
out=${1:-validation/round4a1/test.txt}
dotnet test Mabiz.Media.sln --nologo -v q > "$out" 2>&1
status=$?
echo "TEST_EXIT=$status"
grep -E "Passed|Failed" "$out" | tail -20
exit $status
