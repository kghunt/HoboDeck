#!/bin/sh
# An rpm upgrade runs this after the new version is in, with 1.
[ "${1:-}" = 1 ] || rm -rf /usr/lib/hobodeck/__pycache__ /usr/lib/hobodeck/hobodeck/__pycache__
exit 0
