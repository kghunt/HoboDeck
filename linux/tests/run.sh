#!/bin/sh
# Runs every test, each class at the same time as the others.
cd "$(dirname "$0")" || exit 1
out=$(mktemp -d); trap 'rm -rf "$out"' EXIT
classes=$(sed -n 's/^class \([A-Za-z]*\)(\(WithDeck\|unittest.TestCase\)):.*/\1/p' test_hobodeck.py | grep -v '^WithDeck$')
more=$(ls test_*.py | sed 's/\.py$//' | grep -v -e '^test_hobodeck$' -e '^test_tray$')
for c in $classes; do
    (python3 -m unittest "test_hobodeck.$c" > "$out/$c" 2>&1; echo $? > "$out/$c.code") &
done
for c in $more; do
    (python3 -m unittest "$c" > "$out/$c" 2>&1; echo $? > "$out/$c.code") &
done
(dbus-run-session --config-file=quiet-bus.conf -- python3 -m unittest test_tray > "$out/Tray" 2>&1; echo $? > "$out/Tray.code") &
classes="$classes $more Tray"
wait
bad=0
for c in $classes; do
    echo "$c: $(tail -n 1 "$out/$c") ($(grep '^Ran' "$out/$c"))"
    [ "$(cat "$out/$c.code")" = 0 ] || { bad=1; cat "$out/$c"; }
done
exit $bad
