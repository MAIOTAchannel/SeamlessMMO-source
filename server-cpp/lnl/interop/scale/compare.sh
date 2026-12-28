#!/usr/bin/env bash
# Check namespace-wide UDP receive drops for one matched pair of measurements.
set -euo pipefail
[[ $# == 2 ]]
errors() {
    awk '$1 == "Udp:" && $2 ~ /^[0-9]+$/ {print $6; found=1} END {if (!found) exit 1}' "$1"
}
measure() {
    local before pre_stop after
    before=$(errors "$1/udp-before") || return 1
    pre_stop=$(errors "$1/udp-before-server-stop") || return 1
    after=$(errors "$1/udp-after") || return 1
    [[ $after -ge $pre_stop && $pre_stop -ge $before ]] || return 1
    echo "$((after - before)) $((after - pre_stop))"
}
cpp=$(measure "$1")
cs=$(measure "$2")
read -r cpp_total cpp_shutdown <<<"$cpp"
read -r cs_total cs_shutdown <<<"$cs"
echo "RcvbufErrors total cpp=$cpp_total cs=$cs_total; shutdown cpp=$cpp_shutdown cs=$cs_shutdown"
((cpp_total <= cs_total && cpp_shutdown <= cs_shutdown))
