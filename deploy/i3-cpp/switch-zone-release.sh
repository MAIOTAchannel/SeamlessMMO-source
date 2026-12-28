#!/usr/bin/env bash
set -euo pipefail

usage() {
    printf 'Usage: %s {stage BUNDLE RELEASE|activate RELEASE|rollback} [--apply]\n' "$0" >&2
    exit 64
}

apply=false
if [[ ${*: -1} == --apply ]]; then
    apply=true
    set -- "${@:1:$#-1}"
fi
action=${1:-}
case "$action" in
    stage) [[ $# == 3 ]] || usage; bundle=$2; release=$3 ;;
    activate) [[ $# == 2 ]] || usage; release=$2 ;;
    rollback) [[ $# == 1 ]] || usage; release= ;;
    *) usage ;;
esac
if [[ $action != rollback && ! $release =~ ^[a-zA-Z0-9][a-zA-Z0-9._-]{0,79}$ ]]; then
    usage
fi

assets=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
releases=/opt/seamless-cpp-releases
active=/opt/seamless-cpp
dropdir=/etc/systemd/system/seamless-zone@.service.d
dropin=$dropdir/90-seamless-cpp.conf
owner=$dropdir/.90-seamless-cpp.owner
journal=/opt/.seamless-cpp-transaction
zones=(StarterTown StarterTownEast StarterTownSouth StarterTownWest)
files=(seamless-zone skills.json world-pack/manifest.json world-pack/world.json world-pack/geometry.bin)

if ! "$apply"; then
    case "$action" in
        stage) printf 'Stage bundle %q in %s/%s with the supplied zone-launch.\n' "$bundle" "$releases" "$release" ;;
        activate) printf 'With all Zone units stopped, link %s to %s/%s, install %s and reload systemd.\n' "$active" "$releases" "$release" "$dropin" ;;
        rollback) printf 'With all Zone units stopped, remove owned %s and reload systemd. Retain staged assets.\n' "$dropin" ;;
    esac
    printf 'No services are started or stopped by this script.\n'
    exit 0
fi

[[ $EUID == 0 ]] || { printf 'Use sudo on the i3 host for --apply.\n' >&2; exit 77; }
exec 9>/run/lock/seamless-cpp-release.lock
flock -x 9
if [[ $action == stage ]]; then
    for file in "${files[@]}"; do
        [[ -f "$bundle/$file" && -s "$bundle/$file" && ! -L "$bundle/$file" ]] || {
            printf 'Missing or invalid bundle member: %s\n' "$file" >&2
            exit 66
        }
    done
    [[ $(uname -m) == x86_64 ]]
    install -d -m 0755 "$releases"
    [[ ! -e "$releases/$release" && ! -L "$releases/$release" ]]
    staging=$(mktemp -d "$releases/.stage.XXXXXXXX")
    trap 'rm -f -- "$staging"/{.ldd,seamless-zone,skills.json,zone-launch} "$staging"/world-pack/{manifest.json,world.json,geometry.bin,admin-catalog.json}; rmdir -- "$staging/world-pack" "$staging" 2>/dev/null || true' EXIT
    install -d -m 0755 "$staging/world-pack"
    chmod 0755 "$staging"
    install -m 0755 "$bundle/seamless-zone" "$staging/seamless-zone"
    install -m 0755 "$assets/zone-launch" "$staging/zone-launch"
    install -m 0644 "$bundle/skills.json" "$staging/skills.json"
    for file in manifest.json world.json geometry.bin; do
        install -m 0644 "$bundle/world-pack/$file" "$staging/world-pack/$file"
    done
    if [[ -f "$bundle/world-pack/admin-catalog.json" && ! -L "$bundle/world-pack/admin-catalog.json" ]]; then
        install -m 0644 "$bundle/world-pack/admin-catalog.json" "$staging/world-pack/admin-catalog.json"
    fi
    ldd "$staging/seamless-zone" > "$staging/.ldd"
    if grep -q 'not found' "$staging/.ldd"; then
        cat "$staging/.ldd" >&2
        rm -f -- "$staging/.ldd"
        exit 78
    fi
    rm -f -- "$staging/.ldd"
    mv -T --no-clobber "$staging" "$releases/$release"
    [[ ! -d "$staging" ]]
    exit 0
fi

for zone in "${zones[@]}"; do
    unit=seamless-zone@"$zone".service
    state=$(systemctl show "$unit" -p ActiveState --value)
    if [[ $state != inactive && $state != failed ]]; then
        printf 'Stop %s before switching (state: %s).\n' "$unit" "$state" >&2
        exit 78
    fi
done
install -d -m 0755 "$dropdir"
dropstate=$dropdir/.90-seamless-cpp.transaction

# The prior files are moved back on recovery. The absence of a saved file plus
# its presence marker means this restore step already completed.
restore_path() {
    local backup=$1 target=$2
    if [[ -e $backup || -L $backup ]]; then
        if [[ ! -L $backup && ! -L $target && $backup -ef $target ]]; then return 0; fi
        mv -Tf -- "$backup" "$target" || return
    elif [[ ! -f "$backup.present" ]]; then
        rm -f -- "$target" || return
    fi
}

finish_transaction() {
    # An atomic rename keeps the presence markers available until commit.
    mv -T -- "$journal" "$swap/completed"
}

recover() {
    [[ -d $journal ]] || return 0
    printf 'Recovering interrupted Zone switch.\n' >&2
    restore_path "$journal/active" "$active" || return
    restore_path "$dropstate/dropin" "$dropin" || return
    restore_path "$dropstate/owner" "$owner" || return
    systemctl daemon-reload || return
    finish_transaction || return
}

clear_dropstate() {
    if [[ -d $dropstate && ! -L $dropstate ]]; then
        rm -f -- "$dropstate"/{new.conf,new.owner,dropin,dropin.present,owner,owner.present}
        rmdir -- "$dropstate"
    fi
}

clear_swap_state() {
    local directory=$1
    if [[ -d $directory ]]; then
        rm -f -- "$directory"/{active,active.present}
        rmdir -- "$directory"
    fi
}

swap=$(mktemp -d /opt/.seamless-cpp-switch.XXXXXXXX)
armed=false
cleanup() {
    local status=$?
    trap - EXIT HUP INT TERM
    if "$armed" && [[ -d $journal ]]; then
        recover || { printf 'Recovery incomplete. Retry rollback after correcting the error.\n' >&2; status=78; }
    fi
    if [[ ! -d $journal ]]; then clear_dropstate || status=78; fi
    rm -f -- "$swap/new.link"
    clear_swap_state "$swap/before"
    clear_swap_state "$swap/completed"
    rmdir -- "$swap"
    exit "$status"
}
trap cleanup EXIT
trap 'exit 129' HUP
trap 'exit 130' INT
trap 'exit 143' TERM
recover
clear_dropstate
clear_swap_state "$swap/completed"

if [[ -e $dropin || -L $dropin ]]; then
    [[ -f $dropin && ! -L $dropin ]] && {
        cmp -s "$assets/override.conf" "$dropin" ||
            [[ -f $owner && ! -L $owner && $owner -ef $dropin ]]
    } || { printf 'Unknown drop-in at %s.\n' "$dropin" >&2; exit 78; }
fi
if [[ -e $owner || -L $owner ]]; then
    [[ -f $owner && ! -L $owner && $owner -ef $dropin ]] ||
        { printf 'Unknown ownership marker at %s.\n' "$owner" >&2; exit 78; }
fi
if [[ -e $active || -L $active ]]; then
    [[ -L $active && $(readlink "$active") == "$releases/"* ]] ||
        { printf 'Existing unmanaged path: %s.\n' "$active" >&2; exit 78; }
fi

mkdir -m 0700 -- "$dropstate" "$swap/before"
for file in dropin owner; do
    if [[ -f ${!file} ]]; then
        ln -- "${!file}" "$dropstate/$file"
        touch "$dropstate/$file.present"
    fi
done
if [[ -L $active ]]; then
    cp -P -- "$active" "$swap/before/active"
    touch "$swap/before/active.present"
fi
if [[ $action == activate ]]; then
    [[ -x "$releases/$release/zone-launch" && -x "$releases/$release/seamless-zone" ]]
    ln -s -- "$releases/$release" "$swap/new.link"
    install -m 0644 "$assets/override.conf" "$dropstate/new.conf"
    cmp -s "$assets/override.conf" "$dropstate/new.conf"
    ln -- "$dropstate/new.conf" "$dropstate/new.owner"
fi
armed=true
mv -T -- "$swap/before" "$journal"
if [[ $action == activate ]]; then
    mv -Tf -- "$swap/new.link" "$active"
    mv -Tf -- "$dropstate/new.conf" "$dropin"
    mv -Tf -- "$dropstate/new.owner" "$owner"
else
    rm -f -- "$dropin" "$owner"
fi
systemctl daemon-reload
expected=/home/maiota/seamless/zone-launch
if [[ $action == activate ]]; then expected=/opt/seamless-cpp/zone-launch; fi
for zone in "${zones[@]}"; do
    command=$(systemctl show seamless-zone@"$zone".service -p ExecStart --value)
    printf '%s\n' "$command"
    [[ $command == *"path=$expected ;"* ]] || {
        printf 'Unexpected ExecStart for %s. Restoring the prior switch state.\n' "$zone" >&2
        exit 78
    }
done
finish_transaction
