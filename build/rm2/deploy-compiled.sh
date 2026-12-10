#!/bin/bash
# deploy-compiled.sh: unpack rundir/rm2/compiled-repl.tar.gz into rm2:/home/root/dark-rm/compiled-repl
R=/home/stachu/code/dark/rm2-compiled/rundir/rm2
scp -q $R/compiled-repl.tar.gz rm2-tunnel:/home/root/dark-rm/compiled-repl.tar.gz || exit 1
ssh rm2-tunnel 'cd /home/root/dark-rm && tar -xzf compiled-repl.tar.gz && ls -la compiled-repl && df -h /home | tail -1'
