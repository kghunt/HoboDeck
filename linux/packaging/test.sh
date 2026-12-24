#!/bin/sh
# Installs the packages in dist/ in clean containers and runs the tests on the installed copy:
#   ./test.sh ubuntu debian fedora arch opensuse
cd "$(dirname "$0")" || exit 1
image() { case $1 in ubuntu) echo ubuntu:24.04;; debian) echo debian:bookworm-slim;; fedora) echo fedora:latest;; arch) echo archlinux:latest;; opensuse) echo opensuse/tumbleweed:latest;; esac; }
out=${OUT:-$(mktemp -d)}
for d in "$@"; do
    docker run --rm -v "$PWD/../..:/repo:ro" "$(image "$d")" sh /repo/linux/packaging/test-inside.sh "$d" > "$out/$d.log" 2>&1 &
done
wait
bad=0
for d in "$@"; do
    if tail -n 1 "$out/$d.log" | grep -q '^ALL OK'; then echo "$d: OK"; else echo "$d: FAILED, see $out/$d.log"; bad=1; fi
done
exit $bad
