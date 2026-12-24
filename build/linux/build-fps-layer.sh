#!/bin/sh
# Native Vulkan headers + a C compiler are build-only dependencies; no Vulkan library is linked.
# For a cross build set CC to the target compiler. VULKAN_HEADERS may name an include directory.
set -eu
root=$(cd "$(dirname "$0")/../.." && pwd)
out=${1:?Usage: build-fps-layer.sh output.so}
mkdir -p "$(dirname "$out")"
# Keep the header search separate from host libc headers for cross-compilation.
headers=$(mktemp -d)
trap 'rm -rf "$headers"' EXIT HUP INT TERM
inc=${VULKAN_HEADERS:-/usr/include}
cp -R "$inc/vulkan" "$headers/"
[ ! -d "$inc/vk_video" ] || cp -R "$inc/vk_video" "$headers/"
"${CC:-cc}" -std=c11 -O2 -fPIC -fvisibility=hidden -Wall -Wextra -Werror \
    -I"$headers" -shared -pthread -Wl,-z,relro,-z,now,-z,defs \
    "$root/src/AmpTray.FpsLayer/fps_layer.c" -o "$out"
