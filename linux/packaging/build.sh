#!/bin/sh
# Builds the packages into linux/packaging/dist:  ./build.sh [version]   (needs Go, or nfpm itself; Python with Pillow; unzip)
set -eu
cd "$(dirname "$0")"
VERSION=${1:-$(sed -n 's/.*const string Version = "\(.*\)".*/\1/p' ../../companion/Updater.cs)}
export VERSION
rm -rf build dist
mkdir -p build/app/hobodeck dist
cp ../hobodeck/*.py build/app/hobodeck/
cp start.py build/app/__main__.py
echo "$VERSION" > build/app/hobodeck/version
${PYTHON:-python3} ../hobodeck/firmware.py ../../release/HoboDeck.zip ../../HoboDeck.ino build/app/hobodeck
unzip -p ../../release/HoboDeck.zip THIRD-PARTY-NOTICES.txt > build/THIRD-PARTY-NOTICES.txt
${PYTHON:-python3} make_icon.py ../../companion/HoboDeck.ico build/icon.png
find build -type f -exec chmod 644 {} +
pack() { if command -v nfpm >/dev/null; then nfpm "$@"; else go run github.com/goreleaser/nfpm/v2/cmd/nfpm@v2.49.2 "$@"; fi; }
for kind in deb rpm archlinux; do pack package --packager $kind --target dist/; done
ls -l dist
