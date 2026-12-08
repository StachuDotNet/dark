#!/usr/bin/env bash
# Builds Dark for the reMarkable 2 (armv7 hard-float, glibc 2.31) into rundir/rm2/dark-rm.
#
#   build/rm2/build.sh            from a clone, on the host (uses the dev container and docker)
#
# A NativeAOT build. .NET 11's linux-arm runtime needs glibc 2.34, newer than the device's, so it
# links against Debian bookworm's armhf glibc and ships that beside it: the executable's ELF
# interpreter and rpath point into dark-rm/lib. Nothing on the device is replaced and nothing
# needs an env var, but it ties the build to where deploy.sh puts it: /home/root/dark-rm.
set -euo pipefail

cd "$(dirname "$0")/../.."
ROOT=/home/root/dark-rm
OUT=rundir/rm2
SYSROOT="$OUT/sysroot"
DEBS="libc6 libc6-dev libgcc-s1 libgcc-12-dev libstdc++6 libstdc++-12-dev linux-libc-dev
  libcrypt1 libcrypt-dev libgomp1 libatomic1 libssl3 zlib1g"

echo "== bookworm armhf sysroot"
if [[ ! -f "$SYSROOT/.done" ]]; then
  rm -rf "$OUT/debs" "$SYSROOT"
  mkdir -p "$OUT/debs" "$SYSROOT"
  docker run --rm -v "$PWD/$OUT/debs:/out" debian:bookworm sh -c \
    "dpkg --add-architecture armhf && apt-get update -qq && cd /out \
     && apt-get download -qq $(for d in $DEBS; do printf '%s:armhf ' "$d"; done) patchelf \
     && chown -R $(id -u):$(id -g) /out"
  for deb in "$OUT"/debs/*.deb; do dpkg-deb -x "$deb" "$SYSROOT"; done
  touch "$SYSROOT/.done"
fi

echo "== seed and NativeAOT publish (dev container)"
scripts/dev/exec bash -c "
  set -euo pipefail
  if ! command -v clang > /dev/null || ! command -v ld.lld > /dev/null || ! command -v llvm-objcopy > /dev/null; then
    sudo apt-get update -qq && sudo DEBIAN_FRONTEND=noninteractive apt-get install -y -qq clang lld llvm > /dev/null
  fi
  scripts/build/_dotnet-wrapper build --configuration Debug src/LocalExec/LocalExec.fsproj
  scripts/build/run-migrations
  scripts/build/reload-packages
  sqlite3 rundir/data.db 'PRAGMA wal_checkpoint(TRUNCATE);' || true
  scripts/run-local-exec export-seed rundir/seed.db
  ./scripts/build/build-sqlite.sh --runtimes=linux-arm
  rm -rf $OUT/aot
  scripts/build/_dotnet-wrapper publish -c Release src/Cli/Cli.fsproj \
    /p:DebugType=None /p:DebugSymbols=false /p:PublishAot=true \
    /p:CppCompilerAndLinker=clang /p:LinkerFlavor=lld /p:ObjCopyName=llvm-objcopy \
    /p:SysRoot=/home/dark/app/$SYSROOT \
    --self-contained true --runtime linux-arm -o /home/dark/app/$OUT/aot
" < /dev/null

echo "== assemble $OUT/dark-rm"
rm -rf "$OUT/dark-rm"
mkdir -p "$OUT/dark-rm/app" "$OUT/dark-rm/lib" "$OUT/dark-rm/bin"
cp "$OUT/aot/Cli" "$OUT/dark-rm/app/dark"
for lib in ld-linux-armhf.so.3 libc.so.6 libm.so.6 libdl.so.2 libpthread.so.0 librt.so.1 \
  libgcc_s.so.1 libstdc++.so.6 libssl.so.3 libcrypto.so.3 libz.so.1; do
  cp -L "$(find "$SYSROOT/lib" "$SYSROOT/usr/lib" -name "$lib" | head -n 1)" "$OUT/dark-rm/lib/"
done
# RPATH, not RUNPATH: it also covers what the runtime dlopens (OpenSSL)
"$SYSROOT/usr/bin/patchelf" --set-interpreter "$ROOT/lib/ld-linux-armhf.so.3" \
  --force-rpath --set-rpath "$ROOT/lib" "$OUT/dark-rm/app/dark"
cp build/rm2/device/* "$OUT/dark-rm/bin/"
git rev-parse --short HEAD > "$OUT/dark-rm/app/commit"
du -sh "$OUT/dark-rm"
