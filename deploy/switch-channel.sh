#!/bin/sh
# Switches every RemoteMan container on this machine (database server, shared-session relay, gateway relay,
# gateway connector) between stable releases and test builds, then pulls the new image and restarts them.
#
#   curl -fsSL https://raw.githubusercontent.com/langeboi/remoteman/main/deploy/switch-channel.sh | sudo sh -s stable
#   curl -fsSL https://raw.githubusercontent.com/langeboi/remoteman/main/deploy/switch-channel.sh | sudo sh -s test
#
# stable = the :latest image (the newest release), test = the :test image (the newest test build).
# Containers started with docker compose get their compose file edited (a .bak copy is kept) and are recreated
# with docker compose; a connector started with the admin console's docker run line is recreated with the same
# settings. Run it on each machine; for a database pair, do the standby first and the primary last.
# The Windows app has its own switch: More > Updates > Update channel.
set -eu

case "${1:-}" in
    stable|release|releases|latest) TAG=latest; WHAT="stable releases" ;;
    test) TAG=test; WHAT="test builds" ;;
    *) echo "Use: switch-channel.sh stable|test"; exit 2 ;;
esac

say() { printf '%s\n' "$*"; }
command -v docker >/dev/null 2>&1 || { say "Docker isn't installed here, so there is nothing to switch."; exit 1; }

PATTERN='ghcr\.io/langeboi/remoteman-\(server\|gateway\)'
found=0
done_projects=" "

for id in $(docker ps -aq); do
    image=$(docker inspect -f '{{.Config.Image}}' "$id")
    case $(echo "$image" | tr 'A-Z' 'a-z') in
        ghcr.io/langeboi/remoteman-server*|ghcr.io/langeboi/remoteman-gateway*) ;;
        *) continue ;;
    esac
    found=1
    name=$(docker inspect -f '{{.Name}}' "$id" | sed 's#^/##')
    project=$(docker inspect -f '{{index .Config.Labels "com.docker.compose.project"}}' "$id")

    if [ -n "$project" ]; then
        case "$done_projects" in *" $project "*) continue ;; esac
        done_projects="$done_projects$project "
        dir=$(docker inspect -f '{{index .Config.Labels "com.docker.compose.project.working_dir"}}' "$id")
        files=$(docker inspect -f '{{index .Config.Labels "com.docker.compose.project.config_files"}}' "$id")
        args=""
        old_ifs=$IFS; IFS=','
        for f in $files; do
            [ -f "$f" ] || { IFS=$old_ifs; say "Skipped $project: its compose file $f is gone."; continue 2; }
            cp "$f" "$f.bak"
            sed -i "s#\($PATTERN\):[A-Za-z0-9._-]*#\1:$TAG#gI" "$f"
            args="$args -f $f"
        done
        IFS=$old_ifs
        say "Switching $project ($dir) to $WHAT..."
        # shellcheck disable=SC2086
        (cd "$dir" && docker compose -p "$project" $args pull -q && docker compose -p "$project" $args up -d)
    else
        # A connector from the admin console's docker run line: recreate it with the same settings.
        new=$(echo "$image" | sed "s#:[^:/]*\$##"):$TAG
        say "Switching container $name to $WHAT..."
        docker pull -q "$new" >/dev/null
        envs=$(docker inspect -f '{{range .Config.Env}}{{println .}}{{end}}' "$id" | grep -E '^(RELAY_URL|SITE_TOKEN|NAME|ALLOW|TZ)=' || true)
        mounts=$(docker inspect -f '{{range .Mounts}}{{if eq .Type "volume"}}{{.Name}}:{{.Destination}} {{else}}{{.Source}}:{{.Destination}} {{end}}{{end}}' "$id")
        net=$(docker inspect -f '{{.HostConfig.NetworkMode}}' "$id")
        restart=$(docker inspect -f '{{.HostConfig.RestartPolicy.Name}}' "$id")
        cmd=$(docker inspect -f '{{join .Config.Cmd " "}}' "$id")
        set -- docker run -d --name "$name" --restart "${restart:-unless-stopped}" --network "$net"
        for e in $envs; do set -- "$@" -e "$e"; done
        for m in $mounts; do set -- "$@" -v "$m"; done
        set -- "$@" "$new"
        # shellcheck disable=SC2086
        set -- "$@" $cmd
        docker rm -f "$id" >/dev/null
        "$@" >/dev/null
    fi
done

if [ "$found" = 0 ]; then
    say "No RemoteMan containers on this machine. (A database set up with remoteman-db.sh has no channel: it updates with 'sudo bash remoteman-db.sh update'.)"
else
    say "Done: this machine now follows $WHAT. Old compose files were kept as .bak."
fi
