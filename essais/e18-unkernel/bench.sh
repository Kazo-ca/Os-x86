#!/bin/sh
# E18 bench: the same three workloads through a given busybox (prefix in "$@").
# Prints one line per workload: label seconds (from /proc/uptime, 10 ms resolution).
now() { read up idle < /proc/uptime; echo $up; }
run() {
	label=$1; shift
	t0=$(now); "$@" >/dev/null 2>&1; t1=$(now)
	echo "E18 $TAG $label $(echo "$t0 $t1" | ${AWK:-awk} '{printf "%.2f", $2-$1}')"
}
B="$*"
run start20 sh -c "for i in 1 2 3 4 5 6 7 8 9 10 11 12 13 14 15 16 17 18 19 20; do $B true; done"
run sha256-16M sh -c "$B dd if=/dev/zero bs=1M count=16 | $B sha256sum"
run awk-3M $B awk 'BEGIN{s=0;for(i=0;i<3000000;i++)s+=i%7;print s}'
run gzip-8M sh -c "$B dd if=/dev/urandom bs=1M count=8 | $B gzip -1 | $B wc -c"
