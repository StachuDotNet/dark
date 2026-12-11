#!/bin/bash
# set up the experiment in packages/, build, compile both targets, time them, then take it out again
C=/home/stachu/code/dark/rm2-compiled
E=$C/build/rm2/format-experiment
R=$C/rundir/rm2
cd $R/store || exit 1
{ find fn -name '*.json' | sort | head -300; find type -name '*.json' | sort | head -60; find value -name '*.json' | sort | head -60; } > "$R/fb-b.txt"
[ -e $R/fb-a.txt ] || cp $R/fb-b.txt $R/fb-a.txt
mkdir -p $R/fb-bin
python3 $E/tobin.py $R/store $R/fb-b.txt $R/fb-bin
python3 $E/tobin.py $R/store $R/fb-a.txt $R/fb-bin $C/packages/darklang/rm2/formatBenchBaked.dark
cp $E/formatBench.dark $C/packages/darklang/rm2/formatBench.dark
cd $C || exit 1
cp packages/darklang/compiler/access.dark /tmp/fb-access.dark
sed -i 's/"Darklang.Rm2.batch" ]/"Darklang.Rm2.batch", "Darklang.Rm2.FormatBench.main" ]/' packages/darklang/compiler/access.dark
scripts/dev/exec --timeout 2400 scripts/dev/build | tail -1
bash build/rm2/compile.sh Darklang.Rm2.FormatBench.main linux-x86_64 fb-x64 | tail -1
bash build/rm2/compile.sh Darklang.Rm2.FormatBench.main linux-armv7 fb-armv7 | tail -1
cp /tmp/fb-access.dark packages/darklang/compiler/access.dark
mv packages/darklang/rm2/formatBench.dark packages/darklang/rm2/formatBenchBaked.dark $R/
scripts/dev/exec --timeout 2400 scripts/dev/build | tail -1
bash $E/time.sh x64 50 5
bash $E/time.sh armv7 5 1
