#!/bin/sh
# Starts the player as a user with no rights over anything but its own folders. A disc's Java menus are programs, and
# VLC and ffmpeg read whatever a disc holds: what goes wrong in them stays with that user.
#
# The container starts as root only to give that user the folders of the volumes, which an older player wrote as root.
# Of root's powers the player keeps one: reading any file, since the discs may be readable by their owner alone.
# Without the capabilities for it (an older compose file), the player runs as root, as it did.
set -eu
player=/app/streamiso-player
[ "$(id -u)" = 0 ] || exec "$player" "$@" # the compose file chose a user

# the groups that may open the graphics chip, by number: they are the host's
groups=$(stat -c %g /dev/dri/renderD* /dev/dri/card* 2>/dev/null | grep -vx 0 | sort -un | paste -sd, -)
if [ -n "$groups" ]; then groups=--groups=$groups; else groups=--clear-groups; fi
drop="setpriv --reuid=player --regid=player $groups --inh-caps=-all,+dac_read_search --ambient-caps=-all,+dac_read_search"

if $drop true 2>/dev/null; then
    for folder in /info /hls; do
        chown -Rh player:player "$folder" || echo "[player] $folder stays as it is: the player may not write to it"
    done
    export HOME=/tmp/player
    mkdir -p "$HOME" && chown player:player "$HOME"
    exec $drop "$player" "$@"
fi
echo "[player] running as root: the compose file does not give CHOWN, SETUID, SETGID and DAC_READ_SEARCH (see the README)"
exec "$player" "$@"
