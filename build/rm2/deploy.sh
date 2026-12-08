#!/usr/bin/env bash
# Copies rundir/rm2/dark-rm to the device's /home/root/dark-rm, keeping home/ (the store).
#
#   build/rm2/deploy.sh [ssh-host]      default host: rm2-tunnel
set -euo pipefail

cd "$(dirname "$0")/../.."
HOST="${1:-rm2-tunnel}"
SRC=rundir/rm2/dark-rm

ssh "$HOST" 'df -h /home | tail -n 1; mkdir -p /home/root/dark-rm/home && rm -rf /home/root/dark-rm/app.new'
tar -C "$SRC" -czf - app lib bin | ssh "$HOST" '
  set -e
  cd /home/root/dark-rm
  mkdir app.new && tar -xzf - -C app.new
  rm -rf app lib bin
  mv app.new/app app.new/lib app.new/bin . && rmdir app.new
  du -sh /home/root/dark-rm; df -h /home | tail -n 1'
