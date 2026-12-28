#!/usr/bin/env bash
# Delete old files from the off-box copy by the UTC time in their names. Run by ows-pg-backup and ows-log-archive
# after their upload, which never deletes: a rebuilt host doesn't have the history the remote has.
# Usage: ows-remote-expire.sh REMOTE LOCAL_DIR CUTOFF KEEP_MIN NAME_REGEX RSYNC_FILTER...
# A file goes only when its name matches NAME_REGEX and ends in a time (-<time>.<ext>) before CUTOFF, it is not one
# of the KEEP_MIN newest on the remote, and LOCAL_DIR no longer has it (the next upload would bring it back).
# RSYNC_RSH sets the ssh command. Everything goes through rsync: a Storage Box has no find and no pipes.
set -euo pipefail
export LC_ALL=C # sort and < must agree on order

remote="$1" dir="$2" cutoff="$3" keep_min="$4" name_regex="$5"
shift 5
[[ "$cutoff" =~ ^[0-9]{8}(T[0-9]{6}Z)?$ ]] || { echo "Bad cutoff: $cutoff" >&2; exit 1; }
[[ "$keep_min" =~ ^[0-9]+$ ]] || { echo "Bad minimum to keep: $keep_min" >&2; exit 1; }

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
mkdir "$work/empty"

rsync -r --list-only "$@" "$remote/" > "$work/listing"
while read -r _ _ _ _ name; do
  if [[ "$name" =~ $name_regex ]]; then
    time="${name##*-}"
    echo "${time%%.*} $name"
  fi
done < "$work/listing" | sort -r > "$work/newest-first"

expired=0
: > "$work/filter"
while read -r time name; do
  if [[ ! "$time" < "$cutoff" || -e "$dir/$name" ]]; then continue; fi
  # The empty folder gets the file's parent folders, so rsync looks inside them and doesn't delete them.
  mkdir -p "$(dirname "$work/empty/$name")"
  echo "+ /$name" >> "$work/filter"
  expired=$((expired + 1))
done < <(tail -n "+$((10#$keep_min + 1))" "$work/newest-first")

# Mirroring an empty folder deletes exactly the files the filter names; --exclude protects everything else.
if [ "$expired" -gt 0 ]; then
  find "$work/empty" -mindepth 1 -type d -printf '+ /%P/\n' >> "$work/filter"
  rsync -r --delete --include-from="$work/filter" --exclude='*' "$work/empty/" "$remote/"
fi
echo "expired $expired old files on $remote"
