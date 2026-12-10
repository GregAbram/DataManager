#!/usr/bin/env bash
# Builds the DataManager for Linux x86_64 in a Rocky Linux 9 container, and
# runs its tests there. Rocky 9 has glibc 2.34, so what it builds runs on
# Rocky/RHEL 9 (the TACC display walls) and on anything newer, including
# Ubuntu 22.04 and later. The C++ runtime is linked in, so nothing else is
# needed on the machine that runs it. libgcc stays shared: the static one's
# unwinder needs _dl_find_object (glibc 2.35, backported only to Rocky 9.6+),
# and every Linux system has libgcc_s.
#
#   scripts/build-linux.sh           build into build-linux/ and run the tests
#   scripts/build-linux.sh --plugin  also copy libdmcore.so into the Unity package
#
# Needs Docker. From the repository root, on any host that can run
# linux/amd64 containers.
set -euo pipefail
cd "$(dirname "$0")/.."

docker run --rm --platform linux/amd64 -v "$PWD:/src" -w /src rockylinux:9 bash -euo pipefail -c '
  dnf -y -q install dnf-plugins-core >/dev/null
  dnf -y -q config-manager --set-enabled crb
  dnf -y -q install gcc-c++ cmake ninja-build git libstdc++-static >/dev/null
  static="-static-libstdc++"
  cmake -S . -B build-linux -G Ninja -DCMAKE_BUILD_TYPE=Release \
    -DCMAKE_EXE_LINKER_FLAGS="$static" -DCMAKE_SHARED_LINKER_FLAGS="$static"
  cmake --build build-linux
  (cd build-linux && ctest --output-on-failure)
  strip --strip-unneeded build-linux/libdmcore.so
  # Fail if a glibc newer than 2.34 (Rocky 9.0) is needed.
  for f in build-linux/libdmcore.so build-linux/dm; do
    if objdump -T "$f" | grep -qE "GLIBC_2\.(3[5-9]|[4-9][0-9])"; then
      echo "$f needs a glibc newer than 2.34:"; objdump -T "$f" | grep -E "GLIBC_2\.(3[5-9]|[4-9][0-9])"; exit 1
    fi
  done
'

if [[ "${1:-}" == "--plugin" ]]; then
  dest=unity/com.tacc.datamanager/Plugins/Linux/x86_64
  mkdir -p "$dest"
  cp build-linux/libdmcore.so "$dest/"
  echo "Copied libdmcore.so to $dest"
fi
