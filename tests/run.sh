#!/bin/bash
# Sable test runner: builds each case, runs it, compares the exit code with
# the "// expect NN" comment in the first line of the file.
SABLEC=${SABLEC:-/tmp/t/sablec}
pass=0; fail=0
for f in "$(dirname "$0")"/cases/*.sable; do
  f=$(readlink -f "$f")
  grep -q "KNOWN-BUG" "$f" && continue
  want=$(head -1 "$f" | grep -oE "// expect [0-9]+" | grep -oE "[0-9]+")
  out="/tmp/sable_test_$(basename "$f" .sable)"
  $SABLEC build "$f" -o "$out" >/dev/null 2>&1 || { echo "FAIL(build) $(basename "$f")"; fail=$((fail+1)); continue; }
  chmod +x "$out"; "$out" >/dev/null 2>&1
  got=$?
  if [ "$got" -eq "$want" ] 2>/dev/null; then echo "ok   $(basename "$f") ($got)"; pass=$((pass+1));
  else echo "FAIL $(basename "$f") got=$got want=$want"; fail=$((fail+1)); fi
  rm -f "$out" "$out.map" "$out.patches"
done
echo "passed $pass, failed $fail"
