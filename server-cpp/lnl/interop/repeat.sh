#!/usr/bin/env bash
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
target=${1:?build directory required}
for seed in $(seq 1 20); do
    echo "ROUND $seed of 20"
    LNL_IMPAIRMENT_SEED=$seed LNL_CASES='loss wrap' LNL_INTEROP_PREBUILT=1 bash "$here/run.sh" "$target"
done
