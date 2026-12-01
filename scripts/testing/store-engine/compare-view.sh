#!/usr/bin/env bash
# compare-view.sh (in the dev container, after a build): a scenario store made from the dev store
# (a branch, drafts, commits, deprecations, doc edits) at /tmp/cv-scen, its ops imported into an
# engine at /tmp/cv-eng, then compare-view.dark on main and on the branch. Full output of each
# view goes to /tmp/cv-<branch>.txt; the summary lines to stdout.
set -u
H=/tmp/cv-scen
APP=/home/dark/app
CLI=$APP/backend/Build/out/Cli/Debug/net11.0/Cli
T=$APP/scripts/testing/store-engine
rm -rf $H /tmp/cv-eng; mkdir -p $H/.darklang/logs
cp /home/dark/.darklang/data.db* /home/dark/.darklang/build-index.json /home/dark/.darklang/build-state.json $H/.darklang/
d() { echo "+ $*"; HOME=$H $CLI "$@" < /dev/null 2>&1 | tail -2; }
d val Scen.M.a 1
d val Scen.M.b 2
d fn Scen.M.f '(x: Int64): Int64 = x * 2' --description "First words."
d commit "scen c1" -y
d branch create feat
d val Scen.M.a 10
d deprecate value Scen.M.b --reason old --yes
d fn Scen.M.f '(x: Int64): Int64 = x * 2' --description "Feat words."
d val Scen.M.c 3
d commit "scen c2" -y
d val Scen.M.d 4
d switch main
d val Scen.M.e 5
d val Scen.M.a 7
d fn Scen.M.f '(x: Int64): Int64 = x * 2' --description "Main draft words."
d deprecate value Scen.M.e --reason dup --yes
d fn Scen.M.g '(x: Int64): Int64 = Scen.M.f(x) + 1'
d deprecate fn Scen.M.f --replacement Scen.M.g --yes
d fn Scen.M.h '(x: Int64): Int64 = x * 3'
d deprecate fn Scen.M.h --block-execution --reason bad --yes
d branch create side
d val Scen.N.x 1
d commit "side c1" -y
d branch create sub
d val Scen.M.a 12
d switch main
d branch create tmp
d val Scen.T.t 1
d switch main
d branch archive tmp -y
d branch create finished
d val Scen.D.d 1
d commit "finished c1" -y
d merge finished -y
d rename Scen.M.f Scen.M.f2
d val Scen.C.k 1
d commit "conflict base" -y
d branch create cbr
d val Scen.C.k 2
d commit "cbr k" -y
d switch main
d val Scen.C.k 3
d commit "main k" -y
d switch cbr
d rebase cbr
d switch main
python3 $T/dump.py $H/.darklang/data.db /tmp/cv-ops.bin
HOME=$H $CLI run --allow "file read /tmp; file write /tmp" $T/import.dark /tmp/cv-eng /tmp/cv-ops.bin < /dev/null 2>&1 | tail -2
FEAT=$(cut -f1 /tmp/cv-ops.bin.branches | head -1)
for B in 00000000-0000-0000-0000-000000000001 $FEAT; do
  echo "== view of $B"
  HOME=$H $CLI run --allow "file read /tmp" $T/compare-view.dark /tmp/cv-eng $B < /dev/null > /tmp/cv-$B.txt 2>&1
  grep -E "asked|saved|error|Error" /tmp/cv-$B.txt
done
