#!/bin/bash
# rm2c.sh <entry> <target linux-x86_64|linux-armv7> <out name under rundir/rm2/> : compile with the rm2-compiled darkc
C=/home/stachu/code/dark/rm2-compiled
W=/home/stachu/code/compiler-rm2-compiled/_build/default/bin/dark.exe
if ! cmp -s $W $C/rundir/compiler/rm2-darkc; then cp $W $C/rundir/compiler/rm2-darkc.new; chmod u+w $C/rundir/compiler/rm2-darkc.new; mv -f $C/rundir/compiler/rm2-darkc.new $C/rundir/compiler/rm2-darkc; echo "darkc updated"; fi
mkdir -p $C/rundir/compiler/42d8bd3fb/builds-old; for f in "$C"/rundir/compiler/42d8bd3fb/builds/main-*; do [ -e "$f" ] && mv --backup=numbered "$f" $C/rundir/compiler/42d8bd3fb/builds-old/; done
echo "--target=$2" > $C/rundir/compiler/target
cd $C || exit 1
scripts/dev/exec --timeout 3000 bash -c "time ./scripts/run-cli compile $1 -o /home/dark/.darklang/rm2/$3 -v" < /dev/null 2>&1 | grep -v "^  \[" | tail -25
