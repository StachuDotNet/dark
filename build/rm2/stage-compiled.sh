#!/bin/bash
# stage.sh: rundir/rm2/compiled-repl.tar.gz = what goes to rm2:/home/root/dark-rm/compiled-repl/
R=/home/stachu/code/dark/rm2-compiled/rundir/rm2
S=$R/stage/compiled-repl
mkdir -p $S
cp $R/repl-armv7 $S/repl.new && mv -f $S/repl.new $S/repl
tar -C $R -cf - store | tar -C $S -xf -
cp /home/stachu/code/dark/rm2-compiled/build/rm2/COMPILED.md $S/README.md 2>/dev/null
tar -C $R/stage -czf $R/compiled-repl.tar.gz compiled-repl
ls -la $R/compiled-repl.tar.gz; du -sh $S
