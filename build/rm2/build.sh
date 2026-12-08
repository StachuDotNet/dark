#!/usr/bin/env bash
# Builds Dark for the reMarkable 2 (armv7 hard-float, glibc 2.31) into rundir/rm2/dark-rm.
#
#   build/rm2/build.sh            from a clone, on the host (uses the dev container and docker)
#
# .NET 11 on linux-arm needs glibc 2.34 and a newer libstdc++ than the device has, so the
# publish is a plain self-contained directory (ReadyToRun, trimmed) beside Debian bookworm's
# armhf glibc and libstdc++. The executable's ELF interpreter and rpath point into that
# directory, so nothing on the device is replaced and nothing needs an env var. That ties the
# build to where deploy.sh puts it: /home/root/dark-rm.
set -euo pipefail

cd "$(dirname "$0")/../.."
ROOT=/home/root/dark-rm
OUT=rundir/rm2
DEBS="libc6:armhf libstdc++6:armhf libgcc-s1:armhf libssl3:armhf zlib1g:armhf patchelf"

mkdir -p "$OUT"
rm -rf "$OUT/publish" "$OUT/dark-rm"

echo "== seed and publish (dev container)"
scripts/dev/exec bash -c "
  set -euo pipefail
  scripts/build/_dotnet-wrapper build --configuration Debug src/LocalExec/LocalExec.fsproj
  scripts/build/run-migrations
  scripts/build/reload-packages
  sqlite3 rundir/data.db 'PRAGMA wal_checkpoint(TRUNCATE);' || true
  scripts/run-local-exec export-seed rundir/seed.db
  scripts/build/_dotnet-wrapper publish -c Release src/Cli/Cli.fsproj \
    /p:DebugType=None /p:DebugSymbols=false \
    /p:PublishSingleFile=false /p:PublishTrimmed=true /p:PublishReadyToRun=true \
    --self-contained true --runtime linux-arm -o /home/dark/app/$OUT/publish
" < /dev/null

echo "== bookworm armhf runtime"
if [[ ! -d "$OUT/sysroot" ]]; then
  mkdir -p "$OUT/debs" "$OUT/sysroot"
  docker run --rm -v "$PWD/$OUT/debs:/out" debian:bookworm sh -c \
    "dpkg --add-architecture armhf && apt-get update -qq && cd /out && apt-get download -qq $DEBS; chown -R $(id -u):$(id -g) /out"
  for deb in "$OUT"/debs/*.deb; do dpkg-deb -x "$deb" "$OUT/sysroot"; done
fi
patchelf="$OUT/sysroot/usr/bin/patchelf"

echo "== assemble $OUT/dark-rm"
mkdir -p "$OUT/dark-rm/lib" "$OUT/dark-rm/bin"
cp -a "$OUT/publish" "$OUT/dark-rm/app"
# the debugger and tracing pieces need libraries the device lacks, and nothing loads them
rm -f "$OUT"/dark-rm/app/{libcoreclrtraceptprovider.so,libmscordaccore.so,libmscordbi.so,createdump}
for lib in ld-linux-armhf.so.3 libc.so.6 libm.so.6 libdl.so.2 libpthread.so.0 librt.so.1   libgcc_s.so.1 libstdc++.so.6 libssl.so.3 libcrypto.so.3 libz.so.1; do
  cp -L "$(find "$OUT/sysroot" -name "$lib" | head -n 1)" "$OUT/dark-rm/lib/"
done
mv "$OUT/dark-rm/app/Cli" "$OUT/dark-rm/app/dark"
# RPATH, not RUNPATH: it also covers what the runtime dlopens (libcoreclr and the rest)
"$patchelf" --set-interpreter "$ROOT/lib/ld-linux-armhf.so.3" --force-rpath --set-rpath "$ROOT/lib" \
  "$OUT/dark-rm/app/dark"
cp build/rm2/device/* "$OUT/dark-rm/bin/"
du -sh "$OUT/dark-rm"
