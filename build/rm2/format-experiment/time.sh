#!/bin/bash
# time.sh <x64|armv7> <repsA> <repsB>: wall seconds per mode; reps 0 = startup alone
R=/home/stachu/code/dark/rm2-compiled/rundir/rm2
cd "$R" || exit 1
if [ "$1" = armv7 ]; then RUN=(/home/stachu/code/compiler-rm2-tools/root/usr/bin/qemu-arm-static "./fb-$1"); else RUN=("./fb-$1"); fi
t() { /usr/bin/time -f "%e s %M KB" "${RUN[@]}" "$@" 2>&1 | tr '\n' ' '; echo; }
echo "== $1  A=$2 reps  B=$3 reps"
t read store fb-a.txt 0
for m in read json; do t "$m" store fb-a.txt "$2"; done
for m in readbytes bin; do t "$m" fb-bin fb-a.txt "$2"; done
t baked store fb-a.txt 1
for m in read json; do t "$m" store fb-b.txt "$3"; done
for m in readbytes bin; do t "$m" fb-bin fb-b.txt "$3"; done
ls -la "fb-$1"
