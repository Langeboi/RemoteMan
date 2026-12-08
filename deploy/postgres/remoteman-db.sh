#!/usr/bin/env bash
# RemoteMan database pair: two PostgreSQL servers on Debian/Ubuntu, one primary and one hot standby
# that keeps a live copy over streaming replication. If the primary dies, the standby takes over
# (automatically with --auto-failover, or with "remoteman-db promote"). When the old primary comes
# back it notices it is out of date, rewinds itself and becomes the new standby.
#
#   Server 1:  sudo bash remoteman-db.sh first --peer <IP of server 2>
#              (prints the exact command for server 2, with a one-time join key)
#   Server 2:  sudo bash remoteman-db.sh second --primary <IP of server 1> --join <key> [--auto-failover]
#
# Afterwards, on either server:
#   remoteman-db status      who is primary, replication lag, whether automatic failover is ready
#   remoteman-db failover on|off   automatic failover (run on both servers; on = either one takes over)
#   remoteman-db promote     make this standby the primary (manual failover)
#   remoteman-db unfence     start a primary that set itself aside after losing the network (see watch)
#   remoteman-db rejoin      turn this server back into a standby of the other one
#   remoteman-db conn        the connection string to paste into RemoteMan
#   remoteman-db user ...    personal logins: add, list, passwd, remove (or RemoteMan: Data sources > Users)
#   remoteman-db relay ...   shared-session relay for teammates on other networks: install, status, remove
#
# RemoteMan gets one connection string with both hosts and "Target Session Attributes=primary",
# so it always talks to whichever server is the primary at the moment.

set -euo pipefail

# ---------------------------------------------------------------- settings
PG_VERSION="${PG_VERSION:-17}"
CLUSTER="${CLUSTER:-main}"
PORT="${PORT:-5432}"
CONF="${REMOTEMAN_DB_CONF:-/etc/remoteman-db.conf}"
HELPER=/usr/local/sbin/remoteman-db
SLOT=remoteman_standby
REPL_USER=remoteman_repl
FAILOVER_SECONDS="${FAILOVER_SECONDS:-30}"
STATE_DIR=/var/lib/remoteman-db

say()  { printf '\033[1;36m==>\033[0m %s\n' "$*"; }
warn() { printf '\033[1;33m!!\033[0m %s\n' "$*" >&2; }
die()  { printf '\033[1;31mxx\033[0m %s\n' "$*" >&2; exit 1; }

# To the system log (journalctl -t remoteman-db), or stderr where there is none.
log_event() { if [[ -S /dev/log ]]; then logger -t remoteman-db -- "$*"; else echo "$(date '+%F %T') $*" >&2; fi; }
need_root() { [[ $EUID -eq 0 ]] || die "Run as root (sudo bash $0 $*)."; }

load_conf() {
    [[ -f "$CONF" ]] || die "$CONF not found. Set this server up first with 'first' or 'second'."
    # shellcheck disable=SC1090
    source "$CONF"
}

data_dir()   { echo "/var/lib/postgresql/$PG_VERSION/$CLUSTER"; }
etc_dir()    { echo "/etc/postgresql/$PG_VERSION/$CLUSTER"; }
pg()         { runuser -u postgres -- env -u PGPASSWORD HOME=/var/lib/postgresql PGPASSFILE=/var/lib/postgresql/.pgpass "$@"; }
local_sql()  { pg psql -X -At -p "$PORT" -d postgres -c "$1"; }
peer_sql()   { pg psql -X -At "host=$PEER_HOST port=$PEER_PORT user=$REPL_USER dbname=postgres connect_timeout=3" -c "$1"; }
cluster()    { pg_ctlcluster "$PG_VERSION" "$CLUSTER" "$@"; }
is_running() { pg_lsclusters -h 2>/dev/null | awk -v v="$PG_VERSION" -v c="$CLUSTER" '$1==v && $2==c {print $4}' | grep -q online; }
in_recovery(){ [[ "$(local_sql 'SELECT pg_is_in_recovery()')" == t ]]; }
peer_role()  {  # primary | standby | down
    local r; r="$(peer_sql 'SELECT pg_is_in_recovery()' 2>/dev/null)" || { echo down; return; }
    [[ "$r" == f ]] && echo primary || echo standby
}
timeline_local() { local_sql 'SELECT timeline_id FROM pg_control_checkpoint()'; }
timeline_peer()  { peer_sql 'SELECT timeline_id FROM pg_control_checkpoint()'; }
# How the other server's machine looks when its database doesn't answer:
#   refused  the machine is up but nothing listens on the port (PostgreSQL stopped or crashed)
#   gone     no answer at all, not even to ping (machine off, or no network)
#   alive    the port or ping answers, yet the database doesn't: a firewall, a hang, or a half-broken link
peer_reach() {
    local err
    err="$(timeout 3 bash -c "exec 3<>/dev/tcp/$PEER_HOST/$PEER_PORT" 2>&1)" && { echo alive; return; }
    if [[ "$err" == *refused* ]]; then echo refused; return; fi
    if ping -c1 -W2 "$PEER_HOST" >/dev/null 2>&1; then echo alive; else echo gone; fi
}
# The witness (default: this server's gateway) answers: "host" is pinged, "host:port" is a TCP connect.
witness_ok() {
    [[ -z "${WITNESS:-}" || "$WITNESS" == off ]] && return 0
    if [[ "$WITNESS" == *:* ]]; then
        timeout 3 bash -c "exec 3<>/dev/tcp/${WITNESS%:*}/${WITNESS##*:}" >/dev/null 2>&1
    else
        ping -c1 -W2 "$WITNESS" >/dev/null 2>&1
    fi
}
default_witness() { ip route show default 2>/dev/null | awk '{print $3; exit}'; }
# Marks a primary that set itself aside after losing the network (see watch). Survives a reboot.
fence_file() { echo "$STATE_DIR/fenced-$PG_VERSION-$CLUSTER"; }
is_fenced() { [[ -f "$(fence_file)" ]]; }
# Synchronous replication: a save counts once the standby has it too, so a failover can't lose saves that
# RemoteMan was told succeeded. Only while the standby streams; the watcher turns it off when the standby is gone.
sync_standby() {  # on | off
    local want=""; [[ "$1" == on ]] && want='*'
    [[ "$(local_sql 'SHOW synchronous_standby_names' 2>/dev/null)" == "$want" ]] && return 0
    local_sql "ALTER SYSTEM SET synchronous_standby_names = '$want'" >/dev/null && local_sql "SELECT pg_reload_conf()" >/dev/null
    log_event "Synchronous replication $1"
}
# The slot that keeps the WAL the standby still needs; the primary always has it, whoever is primary.
ensure_slot() { local_sql "SELECT pg_create_physical_replication_slot('$SLOT') WHERE NOT EXISTS (SELECT FROM pg_replication_slots WHERE slot_name = '$SLOT')" >/dev/null; }
unfence_mark() { rm -f "$(fence_file)"; }
rand() { local s; s="$(head -c 600 /dev/urandom | tr -dc 'A-Za-z0-9')"; echo "${s:0:${1:-32}}"; }

# ---------------------------------------------------------------- install
install_postgres() {
    export DEBIAN_FRONTEND=noninteractive
    if dpkg -s "postgresql-$PG_VERSION" >/dev/null 2>&1; then say "PostgreSQL $PG_VERSION is already installed"; return; fi
    say "Installing PostgreSQL $PG_VERSION"
    apt-get update -qq
    apt-get install -y -qq postgresql-common ca-certificates curl iputils-ping >/dev/null
    # The PostgreSQL project's own repository has every version for every Debian/Ubuntu release,
    # so both servers get exactly the same version whatever release they run.
    if [[ -z "${NO_PGDG:-}" ]] && /usr/share/postgresql-common/pgdg/apt.postgresql.org.sh -y >/dev/null 2>&1 \
        && apt-get install -y -qq "postgresql-$PG_VERSION" >/dev/null 2>&1; then
        return
    fi
    warn "apt.postgresql.org can't be reached; trying the release's own PostgreSQL $PG_VERSION"
    apt-get install -y -qq "postgresql-$PG_VERSION" >/dev/null || die "postgresql-$PG_VERSION isn't available here. Run with PG_VERSION=<a version your release has> on both servers."
}

ensure_cluster() {
    if ! pg_lsclusters -h | awk '{print $1" "$2}' | grep -qx "$PG_VERSION $CLUSTER"; then
        pg_createcluster "$PG_VERSION" "$CLUSTER" --port "$PORT" >/dev/null
    fi
}

# Settings shared by both servers, in Debian's conf.d (outside the data directory, so a rewind or a
# base backup never overwrites them).
write_settings() {
    RO_GROUP="${APP_USER}_readonly"
    mkdir -p "$(etc_dir)/conf.d"
    cat > "$(etc_dir)/conf.d/remoteman.conf" <<EOF
# Written by remoteman-db.sh
listen_addresses = '*'
port = $PORT
wal_level = replica
max_wal_senders = 10
max_replication_slots = 10
wal_keep_size = '128MB'
max_slot_wal_keep_size = '1GB'   # a standby that is gone for days can't fill the disk
max_wal_size = '256MB'           # small database: keep pg_wal small too
min_wal_size = '64MB'
hot_standby = on
wal_sender_timeout = '10s'       # notice a standby that vanished (power cut) in seconds, not a minute
wal_receiver_timeout = '15s'
wal_log_hints = on               # lets the old primary rewind and rejoin after a failover
password_encryption = 'scram-sha-256'
primary_conninfo = 'host=$PEER_HOST port=$PEER_PORT user=$REPL_USER application_name=$(hostname -s) passfile=/var/lib/postgresql/.pgpass'
primary_slot_name = '$SLOT'
EOF
    grep -q "include_dir = 'conf.d'" "$(etc_dir)/postgresql.conf" || echo "include_dir = 'conf.d'" >> "$(etc_dir)/postgresql.conf"

    local hba; hba="$(etc_dir)/pg_hba.conf"
    sed -i '/# remoteman-db begin/,/# remoteman-db end/d' "$hba"
    cat >> "$hba" <<EOF
# remoteman-db begin
host  replication  $REPL_USER  $PEER_HOST/32  scram-sha-256
host  postgres     $REPL_USER  $PEER_HOST/32  scram-sha-256
host  $DB_NAME     +$APP_USER   0.0.0.0/0     scram-sha-256
host  $DB_NAME     +$APP_USER   ::/0          scram-sha-256
host  $DB_NAME     +$RO_GROUP   0.0.0.0/0     scram-sha-256
host  $DB_NAME     +$RO_GROUP   ::/0          scram-sha-256
# remoteman-db end
EOF
    # The peer's replication password, for streaming, status checks and rewinds.
    local pgpass=/var/lib/postgresql/.pgpass
    touch "$pgpass"
    sed -i "/^$PEER_HOST:$PEER_PORT:/d" "$pgpass"
    echo "$PEER_HOST:$PEER_PORT:*:$REPL_USER:$REPL_PASSWORD" >> "$pgpass"
    chown postgres:postgres "$pgpass"; chmod 600 "$pgpass"
}

# A base backup or rewind copies postgresql.auto.conf from the other server; its replication
# settings would point this server at itself, so they go (conf.d has the right ones).
clean_auto_conf() {
    local f; f="$(data_dir)/postgresql.auto.conf"
    [[ -f "$f" ]] && sed -i '/^primary_conninfo/d;/^primary_slot_name/d;/^synchronous_standby_names/d' "$f" || true
}

open_firewall() {
    if command -v ufw >/dev/null && ufw status 2>/dev/null | grep -q "Status: active"; then
        say "Opening port $PORT in ufw"; ufw allow "$PORT"/tcp >/dev/null
    fi
}

write_conf() {
    umask 077
    cat > "$CONF" <<EOF
# remoteman-db settings (root only: holds the replication password)
PG_VERSION=$PG_VERSION
CLUSTER=$CLUSTER
PORT=$PORT
PEER_HOST=$PEER_HOST
PEER_PORT=$PEER_PORT
DB_NAME=$DB_NAME
APP_USER=$APP_USER
REPL_PASSWORD=$REPL_PASSWORD
AUTO_FAILOVER=${AUTO_FAILOVER:-no}
WITNESS=${WITNESS:-}
FAILOVER_SECONDS=$FAILOVER_SECONDS
EOF
}

install_helper() {
    local self; self="$(readlink -f "$0")"
    [[ "$self" == "$HELPER" ]] || install -m 755 "$self" "$HELPER"
    # Before PostgreSQL starts: if the other server took over while this one was down, rewind and
    # come back as its standby instead of as a second primary.
    if [[ -d /run/systemd/system ]]; then
        mkdir -p "/etc/systemd/system/postgresql@$PG_VERSION-$CLUSTER.service.d"
        cat > "/etc/systemd/system/postgresql@$PG_VERSION-$CLUSTER.service.d/remoteman-db.conf" <<EOF
[Service]
ExecStartPre=-$HELPER pre-start
EOF
        cat > /etc/systemd/system/remoteman-db-watch.service <<EOF
[Unit]
Description=RemoteMan database pair watcher (failover and rejoin)
After=network-online.target postgresql.service
Wants=network-online.target

[Service]
ExecStart=$HELPER watch
Restart=always
RestartSec=5

[Install]
WantedBy=multi-user.target
EOF
        systemctl daemon-reload
        systemctl enable --now remoteman-db-watch.service >/dev/null 2>&1 || warn "Couldn't start the watcher service"
    else
        warn "No systemd here: start '$HELPER watch' yourself to get automatic failover and rejoin."
    fi
}

# ---------------------------------------------------------------- first server
cmd_first() {
    need_root first
    PEER_HOST=""; DB_NAME=remoteman; APP_USER=remoteman; APP_PASSWORD=""
    while [[ $# -gt 0 ]]; do
        case "$1" in
            --peer) PEER_HOST="$2"; shift 2 ;;
            --db) DB_NAME="$2"; shift 2 ;;
            --user) APP_USER="$2"; shift 2 ;;
            --password) APP_PASSWORD="$2"; shift 2 ;;
            --auto-failover) AUTO_FAILOVER=yes; shift ;;
            --witness) WITNESS="$2"; shift 2 ;;
            *) die "Unknown option $1" ;;
        esac
    done
    if [[ "${AUTO_FAILOVER:-no}" == yes && -z "${WITNESS:-}" ]]; then WITNESS="$(default_witness)"; fi
    if [[ -z "$PEER_HOST" ]]; then read -rp "IP address of the second server: " PEER_HOST; fi
    [[ -n "$PEER_HOST" ]] || die "The second server's IP address is needed (--peer)."
    [[ "$DB_NAME$APP_USER" =~ ^[a-z_][a-z0-9_]*$ ]] || die "Database and user names: lowercase letters, digits and _ only."
    PEER_PORT="${PEER_PORT:-$PORT}"
    APP_PASSWORD="${APP_PASSWORD:-$(rand 24)}"
    REPL_PASSWORD="$(rand 32)"

    install_postgres
    ensure_cluster
    write_settings
    write_conf
    open_firewall
    say "Starting PostgreSQL"
    cluster restart 2>/dev/null || cluster start

    say "Creating database $DB_NAME, login $APP_USER and the replication login"
    local_sql "DO \$\$ BEGIN
        IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = '$APP_USER') THEN CREATE ROLE $APP_USER LOGIN; END IF;
        IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = '$REPL_USER') THEN CREATE ROLE $REPL_USER LOGIN REPLICATION; END IF;
    END \$\$;" >/dev/null
    local_sql "ALTER ROLE $APP_USER PASSWORD '$APP_PASSWORD'" >/dev/null
    local_sql "ALTER ROLE $REPL_USER PASSWORD '$REPL_PASSWORD'" >/dev/null
    [[ "$(local_sql "SELECT 1 FROM pg_database WHERE datname = '$DB_NAME'")" == 1 ]] || local_sql "CREATE DATABASE $DB_NAME OWNER $APP_USER" >/dev/null
    # What pg_rewind and the status checks need, without making the login a superuser.
    local_sql "GRANT pg_monitor TO $REPL_USER;
        GRANT EXECUTE ON FUNCTION pg_ls_dir(text, boolean, boolean) TO $REPL_USER;
        GRANT EXECUTE ON FUNCTION pg_stat_file(text, boolean) TO $REPL_USER;
        GRANT EXECUTE ON FUNCTION pg_read_binary_file(text) TO $REPL_USER;
        GRANT EXECUTE ON FUNCTION pg_read_binary_file(text, bigint, bigint, boolean) TO $REPL_USER;" >/dev/null
    local_sql "SELECT pg_create_physical_replication_slot('$SLOT') WHERE NOT EXISTS (SELECT FROM pg_replication_slots WHERE slot_name = '$SLOT')" >/dev/null
    ensure_groups

    install_helper

    local me; me="$(hostname -I | awk '{print $1}')"
    local key; key="$(printf 'v=%s;port=%s;db=%s;user=%s;rp=%s' "$PG_VERSION" "$PORT" "$DB_NAME" "$APP_USER" "$REPL_PASSWORD" | base64 -w0)"
    echo
    say "Server 1 is ready as the primary."
    echo
    echo "  Now run this on server 2 ($PEER_HOST), with the script copied there:"
    echo
    echo "    sudo bash remoteman-db.sh second --primary $me --join $key --auto-failover"
    echo
    if [[ "${AUTO_FAILOVER:-no}" == yes ]]; then
        echo "  (Automatic failover is on here too, so either server can take over from the other.)"
    else
        echo "  (Leave out --auto-failover to switch over by hand with 'remoteman-db promote'. With it, also run"
        echo "   'sudo remoteman-db failover on' here, so this server can take over later too.)"
    fi
    echo
    echo "  RemoteMan data source (PostgreSQL), connection string:"
    echo
    echo "    Host=$me:$PORT,$PEER_HOST:$PEER_PORT;Database=$DB_NAME;Username=$APP_USER;Password=$APP_PASSWORD;Target Session Attributes=primary"
    echo
    echo "  The password for $APP_USER is shown only now. 'remoteman-db conn' prints the string without it."
    echo "  Give each person their own login instead with 'remoteman-db user add <name>'."
}

# ---------------------------------------------------------------- second server
cmd_second() {
    need_root second
    PEER_HOST=""; local key=""
    while [[ $# -gt 0 ]]; do
        case "$1" in
            --primary) PEER_HOST="$2"; shift 2 ;;
            --join) key="$2"; shift 2 ;;
            --auto-failover) AUTO_FAILOVER=yes; shift ;;
            --witness) WITNESS="$2"; shift 2 ;;
            *) die "Unknown option $1" ;;
        esac
    done
    [[ -n "$PEER_HOST" && -n "$key" ]] || die "Use: second --primary <IP of server 1> --join <key printed by server 1>"
    local decoded; decoded="$(echo "$key" | base64 -d 2>/dev/null)" || die "That join key isn't valid."
    local kv
    IFS=';' read -ra kv <<< "$decoded"
    for p in "${kv[@]}"; do
        case "$p" in
            v=*) PG_VERSION="${p#v=}" ;; port=*) PEER_PORT="${p#port=}" ;; db=*) DB_NAME="${p#db=}" ;;
            user=*) APP_USER="${p#user=}" ;; rp=*) REPL_PASSWORD="${p#rp=}" ;;
        esac
    done
    [[ -n "${REPL_PASSWORD:-}" && -n "${DB_NAME:-}" ]] || die "That join key isn't valid."
    # Without a witness the watcher can't tell "server 1 is down" from "I lost the network":
    # the default gateway stands in (promote only while the gateway answers).
    if [[ "${AUTO_FAILOVER:-no}" == yes && -z "${WITNESS:-}" ]]; then
        WITNESS="$(ip route show default 2>/dev/null | awk '{print $3; exit}')"
    fi

    install_postgres
    ensure_cluster
    write_settings
    write_conf
    open_firewall

    say "Checking that server 1 answers"
    peer_sql 'SELECT 1' >/dev/null || die "Can't log in to $PEER_HOST:$PEER_PORT. Check the IP, the firewall and that 'first' finished there."

    say "Copying the database from server 1 (this can take a moment)"
    cluster stop >/dev/null 2>&1 || true
    local dd; dd="$(data_dir)"
    rm -rf "${dd:?}"/*
    pg pg_basebackup -h "$PEER_HOST" -p "$PEER_PORT" -U "$REPL_USER" -D "$dd" -X stream -S "$SLOT" -c fast -w
    clean_auto_conf
    pg touch "$dd/standby.signal"
    cluster start

    install_helper
    sleep 2
    echo
    say "Server 2 is ready as the hot standby of $PEER_HOST."
    "$HELPER" status || true
    if [[ "${AUTO_FAILOVER:-no}" == yes ]]; then
        echo "  Automatic failover is on: it takes over when server 1 is gone for ${FAILOVER_SECONDS}s${WITNESS:+ and $WITNESS still answers}."
    fi
}

# ---------------------------------------------------------------- day two
cmd_status() {
    load_conf
    local role peer
    if ! is_running; then role="stopped"; elif in_recovery; then role="standby"; else role="primary"; fi
    is_fenced && role="$role (set aside: it lost the network while primary, see 'remoteman-db unfence')"
    peer="$(peer_role)"
    echo "This server ($(hostname -s), PostgreSQL $PG_VERSION): $role"
    echo "Other server ($PEER_HOST):                  $peer"
    if [[ "$role" == primary ]]; then
        local_sql "SELECT '  streaming to ' || client_addr || ', ' || state || ', lag ' || COALESCE(replay_lag::text, '0') FROM pg_stat_replication" | sed '/^$/d'
        [[ "$peer" == primary ]] && warn "Both servers are primary. The one with the older timeline must rejoin: 'remoteman-db rejoin' on it."
    elif [[ "$role" == standby* ]]; then
        local_sql "SELECT '  replaying, last change ' || COALESCE(now() - pg_last_xact_replay_timestamp(), '0'::interval)::text || ' ago'"
        local_sql "SELECT '  receiving from the primary: ' || COALESCE((SELECT status FROM pg_stat_wal_receiver), 'not connected')"
    fi
    if [[ "${AUTO_FAILOVER:-no}" == yes ]]; then
        local w="${WITNESS:-none}"
        witness_ok && w="$w (answers)" || w="$w (NOT answering: no automatic takeover until it does)"
        echo "Automatic failover: on, after ${FAILOVER_SECONDS}s; witness $w"
    else
        echo "Automatic failover: off ('sudo remoteman-db failover on' on both servers to turn it on)"
    fi
}

# Automatic failover is a setting of each server: turn it on on both, so whichever is the standby can take over,
# and whichever is the primary sets itself aside when it loses the network (so two primaries can't both take writes).
cmd_failover() {
    need_root failover; load_conf
    local mode="${1:-}"; shift || true
    case "$mode" in
        on|off) ;;
        *) die "Use: remoteman-db failover on [--witness <IP or IP:port>] [--after <seconds>] | off" ;;
    esac
    local witness="" after=""
    while [[ $# -gt 0 ]]; do
        case "$1" in
            --witness) witness="$2"; shift 2 ;;
            --after) after="$2"; shift 2 ;;
            *) die "Unknown option $1" ;;
        esac
    done
    if [[ "$mode" == on ]]; then
        command -v ping >/dev/null || { say "Installing ping"; apt-get install -y -qq iputils-ping >/dev/null; }
        WITNESS="${witness:-${WITNESS:-$(default_witness)}}"
        if [[ -n "$after" ]]; then
            [[ "$after" =~ ^[0-9]+$ ]] && (( after >= 15 && after <= 3600 )) || die "--after takes 15 to 3600 seconds."
            FAILOVER_SECONDS="$after"
        fi
        [[ -n "$WITNESS" ]] || die "No default gateway to use as the witness here. Name one: --witness <IP of an always-on machine>."
        witness_ok || die "The witness $WITNESS doesn't answer from here. Pick another with --witness <IP> (or <IP:port> where ping is blocked)."
        AUTO_FAILOVER=yes
    else
        AUTO_FAILOVER=no
        is_running && ! in_recovery && sync_standby off
    fi
    write_conf
    systemctl restart remoteman-db-watch.service 2>/dev/null || true
    if [[ "$mode" == on ]]; then
        say "Automatic failover is on here: a standby takes over after ${FAILOVER_SECONDS}s without a primary, while $WITNESS answers."
        say "Run the same on $PEER_HOST, so it works in both directions."
    else
        say "Automatic failover is off here. Switch over by hand with 'sudo remoteman-db promote' on the standby."
    fi
}

cmd_promote() {
    need_root promote; load_conf
    is_running || die "PostgreSQL isn't running here."
    in_recovery || { say "This server is already the primary."; return; }
    [[ "$(peer_role)" == primary ]] && [[ "${1:-}" != --force ]] && die "$PEER_HOST is still the primary. Stop it first, or use 'promote --force' if you know it's gone."
    say "Promoting this server to primary"
    unfence_mark
    local_sql "SELECT pg_promote(true, 60)" >/dev/null
    sync_standby off   # no standby streams from this one yet; the watcher turns it on again once one does
    local_sql "CHECKPOINT" >/dev/null
    # A slot for the other server, so it can come back as the standby.
    ensure_slot
    say "Done. RemoteMan switches over by itself within seconds."
}

cmd_rejoin() {
    need_root rejoin; load_conf
    [[ "$(peer_role)" == primary ]] || die "$PEER_HOST isn't a primary right now, so there's nothing to rejoin."
    # On the same timeline as the other server, a rewind finds nothing to undo even if both took writes as primary
    # (two servers promoted at the same moment): then only a full copy makes this server a true copy again.
    local full=""
    if [[ "${1:-}" == --full ]] || { is_running && [[ "$(timeline_local 2>/dev/null)" == "$(timeline_peer 2>/dev/null)" ]]; }; then full=yes; fi
    say "Turning this server into the standby of $PEER_HOST${full:+ (copying the whole database)}"
    cluster stop -m fast 2>/dev/null || true
    rewind_from_peer "$full"
    unfence_mark
    cluster start
    say "Done."
}

# A primary that set itself aside (see watch) and should take writes again: only when you know the other server
# isn't the primary (status shows it as standby or down).
cmd_unfence() {
    need_root unfence; load_conf
    is_fenced || { say "This server isn't set aside."; return; }
    [[ "$(peer_role)" == primary ]] && die "$PEER_HOST is the primary now. Use 'remoteman-db rejoin' to make this server its standby."
    unfence_mark
    if is_running && in_recovery; then local_sql "SELECT pg_promote(true, 60)" >/dev/null; local_sql "CHECKPOINT" >/dev/null
    elif ! is_running; then rm -f "$(data_dir)/standby.signal"; cluster start; fi
    say "This server takes writes again."
}

rewind_from_peer() {  # [full]
    local dd; dd="$(data_dir)"
    if [[ -n "${1:-}" ]] || ! pg "/usr/lib/postgresql/$PG_VERSION/bin/pg_rewind" -D "$dd" \
            --source-server="host=$PEER_HOST port=$PEER_PORT user=$REPL_USER dbname=postgres" -R --progress >/dev/null 2>&1; then
        [[ -n "${1:-}" ]] || warn "Rewind wasn't possible; copying the whole database from $PEER_HOST instead"
        rm -rf "${dd:?}"/*
        pg pg_basebackup -h "$PEER_HOST" -p "$PEER_PORT" -U "$REPL_USER" -D "$dd" -X stream -S "$SLOT" -c fast -w
    fi
    # The rewind copied the other server's slots and replication settings; neither belongs here.
    rm -rf "${dd:?}"/pg_replslot/*
    clean_auto_conf
    pg touch "$dd/standby.signal"
}

# Runs before PostgreSQL starts (systemd drop-in). This server was a primary, the other one is a
# primary now on a newer timeline: it took over while this one was down, so rewind first.
# A primary that set itself aside starts read-only (as a standby) until the watcher sorts out who is primary.
# When this server was the primary and the other one doesn't answer yet (both coming back after a power cut,
# or this server's network still coming up), it waits up to 20 s for an answer before starting as primary.
cmd_pre_start() {
    load_conf
    local dd; dd="$(data_dir)"
    if is_fenced; then pg touch "$dd/standby.signal"; return 0; fi
    [[ -f "$dd/standby.signal" ]] && return 0
    local role i
    role="$(peer_role)"
    if [[ "$role" == down && "${AUTO_FAILOVER:-no}" == yes ]]; then
        for i in 1 2 3 4 5; do sleep 4; role="$(peer_role)"; [[ "$role" != down ]] && break; done
    fi
    [[ "$role" == primary ]] || return 0
    local mine theirs
    mine="$(pg "/usr/lib/postgresql/$PG_VERSION/bin/pg_controldata" "$dd" | awk -F: '/Latest checkpoint.s TimeLineID/ {gsub(/ /,"",$2); print $2}')"
    theirs="$(timeline_peer)"
    if [[ -n "$mine" && -n "$theirs" && "$theirs" -gt "$mine" ]]; then
        log_event "$PEER_HOST took over while this server was down; rejoining as its standby"
        rewind_from_peer
    fi
}

# Every 5 seconds, with automatic failover on:
#
# On the standby: take over when the primary has been gone for FAILOVER_SECONDS, but only when all of these hold,
# so a takeover never leaves two primaries taking writes:
#   - the primary's machine is really gone (no answer at all), or up with PostgreSQL stopped (port refused).
#     A machine that still answers on the port or to ping, while its database doesn't, is left alone: that is
#     a firewall or a half-broken link, and the primary may well still be serving everyone else;
#   - the witness (default: the gateway) answers, so it isn't this server that lost the network;
#   - this server was streaming from the primary right before it went, so it has (nearly) everything.
#
# On the primary: when neither the standby nor the witness has answered for half of FAILOVER_SECONDS, this server
# has lost the network and the standby is about to take over. It sets itself aside before that happens: it
# restarts read-only (as a standby), so nobody who can still reach it writes changes that the new primary
# won't have. Once it can see the other server again it rejoins it as standby, or, if the other server never
# took over, becomes the primary again.
#
# On either: a primary that finds the other server is primary on a newer timeline steps down.
cmd_watch() {
    load_conf
    set +e   # a check that fails now and then (the database restarting) must not end the watcher
    mkdir -p "$STATE_DIR"
    # Times are wall-clock seconds: one round of checks can take several seconds when the other server is gone.
    local gone_since=0 isolated_since=0 peer_standby=0 last_stream=0 lost_at=0 witness_seen=0 no_standby_since=0 said=""
    note() { [[ "$said" == "$1" ]] || { log_event "$1"; said="$1"; }; }
    local fence_after=$(( FAILOVER_SECONDS / 2 )); (( fence_after < 10 )) && fence_after=10
    while true; do
        sleep 5
        local auto="${AUTO_FAILOVER:-no}" role now; now=$(date +%s)
        is_running || continue

        # ---- set aside: wait for the other server to decide who is primary
        if is_fenced; then
            role="$(peer_role)"
            if [[ "$role" == primary ]]; then
                note "$PEER_HOST took over while this server was set aside: rejoining as its standby"
                "$HELPER" rejoin || true
                peer_standby=0
            elif [[ "$role" == standby ]]; then
                # Seen as a standby for 20 s in a row: it can see this server again, so it stopped counting towards
                # a takeover (and any round of checks it had under way has finished). This one carries on as primary.
                (( peer_standby )) || peer_standby=$now
                if (( now - peer_standby >= 20 )); then
                    note "$PEER_HOST is back and still a standby: this server takes writes again"
                    unfence_mark
                    local_sql "SELECT pg_promote(true, 60)" >/dev/null 2>&1 || true
                    local_sql "CHECKPOINT" >/dev/null 2>&1 || true
                    peer_standby=0; isolated_since=0
                fi
            else
                peer_standby=0
                note "Set aside (read-only) until $PEER_HOST answers again, or 'remoteman-db unfence'"
            fi
            continue
        fi

        if in_recovery; then
            # ---- standby
            isolated_since=0
            [[ "$(local_sql "SELECT status FROM pg_stat_wal_receiver" 2>/dev/null)" == streaming ]] && last_stream=$now
            if [[ "$auto" != yes ]] || [[ "$(peer_role)" != down ]]; then gone_since=0; lost_at=0; said=""; continue; fi
            (( lost_at )) || lost_at=$now
            local reach; reach="$(peer_reach)"
            if [[ "$reach" == alive ]]; then
                gone_since=0; note "$PEER_HOST's machine answers but its database doesn't: not taking over (check the firewall, or promote by hand)"
                continue
            fi
            if ! witness_ok; then
                gone_since=0; note "$PEER_HOST is gone, but so is the witness $WITNESS: this server may be the one cut off, so it doesn't take over"
                continue
            fi
            (( gone_since )) || { gone_since=$now; note "$PEER_HOST is gone ($reach): taking over in ${FAILOVER_SECONDS}s unless it comes back"; }
            (( $(date +%s) - gone_since >= FAILOVER_SECONDS )) || continue
            if (( last_stream + 15 < lost_at )); then
                note "$PEER_HOST is gone, but this server wasn't receiving its changes before that: not taking over on its own (promote by hand if you accept the loss)"
                continue
            fi
            # Last look, right before: the checks above took a while, and the other server may be back by now.
            if [[ "$(peer_role)" != down ]]; then gone_since=0; continue; fi
            log_event "$PEER_HOST gone for $(( $(date +%s) - gone_since ))s ($reach): promoting this server"
            "$HELPER" promote --force || true
            gone_since=0; said=""
        else
            # ---- primary
            gone_since=0
            ensure_slot 2>/dev/null || true
            sync_role_settings 2>/dev/null || true
            role="$(peer_role)"
            if [[ "$role" == primary ]]; then
                local mine theirs
                mine="$(timeline_local)"; theirs="$(timeline_peer 2>/dev/null || echo 0)"
                if [[ -n "$theirs" && "$theirs" -gt "$mine" ]]; then
                    log_event "$PEER_HOST is primary on a newer timeline: stepping down"
                    "$HELPER" rejoin || true
                fi
                continue
            fi
            if [[ "$auto" != yes ]]; then sync_standby off; continue; fi
            if [[ "$role" != down ]] && [[ "$(local_sql "SELECT count(*) FROM pg_stat_replication WHERE state = 'streaming'" 2>/dev/null)" =~ ^[1-9] ]]; then
                no_standby_since=0; sync_standby on
            else
                (( no_standby_since )) || no_standby_since=$now
            fi
            local wok=no; witness_ok && { wok=yes; witness_seen=1; }
            # The standby is gone while this server still has the network (or there is no witness to ask): saves
            # stop waiting for it after 5 s. Without the network, they keep waiting, so nothing is saved here that
            # the standby won't have if it takes over.
            if [[ "$wok" == yes || "$witness_seen" == 0 ]]; then
                isolated_since=0
                (( no_standby_since && now - no_standby_since >= 5 )) && sync_standby off
                continue
            fi
            if [[ "$role" != down ]]; then isolated_since=0; continue; fi
            (( isolated_since )) || isolated_since=$now
            if (( $(date +%s) - isolated_since >= fence_after )); then
                log_event "Neither $PEER_HOST nor the witness $WITNESS answered for $(( $(date +%s) - isolated_since ))s: setting this server aside (read-only) so it can't take writes the new primary won't have"
                touch "$(fence_file)"
                pg touch "$(data_dir)/standby.signal"
                cluster restart -m fast >/dev/null 2>&1 || true   # pre-start sees the mark and starts it read-only
                isolated_since=0; peer_standby=0
            fi
        fi
    done
}

cmd_conn() {
    load_conf
    local me; me="$(hostname -I | awk '{print $1}')"
    echo "Host=$me:$PORT,$PEER_HOST:$PEER_PORT;Database=$DB_NAME;Username=$APP_USER;Password=<password>;Target Session Attributes=primary"
}

# ---------------------------------------------------------------- personal logins
# Everyone with edit rights is a member of the shared login ($APP_USER), which owns the database
# and its tables, and switches to it on connect (so tables RemoteMan creates stay owned by it).
# Read-only people are members of ${APP_USER}_readonly instead. RemoteMan records the login you
# connect with (session_user), so changes and "who's connected" show the person's own name.
# Logins live in the database, so they reach the standby by replication: add them once, on the primary.

valid_name() { [[ "$1" =~ ^[a-z_][a-z0-9_]{0,62}$ ]] || die "Login names: lowercase letters, digits and _ only (got '$1')."; }
sql_quote()  { printf "%s" "${1//\'/\'\'}"; }
db_sql()     { pg psql -X -At -v ON_ERROR_STOP=1 -p "$PORT" -d "$DB_NAME" -c "$1"; }
role_exists(){ [[ "$(local_sql "SELECT 1 FROM pg_roles WHERE rolname = '$1'")" == 1 ]]; }

need_primary() {
    is_running || die "PostgreSQL isn't running here."
    in_recovery && die "This server is the standby. Run this on the primary ($PEER_HOST); logins reach this server by themselves."
    return 0
}

# The read-only and admin groups, what they may touch, and the login functions RemoteMan's Users tab
# calls. Safe to run again any time.
ensure_groups() {
    local ro="${APP_USER}_readonly" adm="${APP_USER}_admins"
    role_exists "$ro" || local_sql "CREATE ROLE $ro NOLOGIN" >/dev/null
    role_exists "$adm" || local_sql "CREATE ROLE $adm NOLOGIN" >/dev/null
    db_sql "GRANT CONNECT ON DATABASE $DB_NAME TO $ro;
        GRANT USAGE ON SCHEMA public TO $ro;
        GRANT SELECT ON ALL TABLES IN SCHEMA public TO $ro;
        ALTER DEFAULT PRIVILEGES FOR ROLE $APP_USER IN SCHEMA public GRANT SELECT ON TABLES TO $ro;" >/dev/null
    # Read-only people still show up as connected in RemoteMan.
    if [[ "$(db_sql "SELECT to_regclass('public.remoteman_presence') IS NOT NULL")" == t ]]; then
        db_sql "GRANT SELECT, INSERT, UPDATE, DELETE ON remoteman_presence TO $ro" >/dev/null
    fi
    install_login_functions
    sync_role_settings
}

# Logins in the shared login's group act as it once connected ("SET role" for this database); logins that
# aren't (read-only, or moved there in RemoteMan's Users tab) don't. The Users tab can't set this itself,
# so the watcher calls this every few seconds on the primary. Only touches roles whose state is wrong.
sync_role_settings() {
    db_sql "SELECT format('ALTER ROLE %I IN DATABASE %I SET role = %L', r.rolname, '$DB_NAME', '$APP_USER')
              FROM pg_auth_members m JOIN pg_roles r ON r.oid = m.member
              WHERE m.roleid = '$APP_USER'::regrole AND NOT r.rolsuper
                AND NOT EXISTS (SELECT FROM pg_db_role_setting s WHERE s.setrole = r.oid
                                AND s.setdatabase = (SELECT oid FROM pg_database WHERE datname = '$DB_NAME')
                                AND 'role=$APP_USER' = ANY (s.setconfig))
            UNION ALL
            SELECT format('ALTER ROLE %I IN DATABASE %I RESET role', r.rolname, '$DB_NAME')
              FROM pg_db_role_setting s JOIN pg_roles r ON r.oid = s.setrole
              WHERE s.setdatabase = (SELECT oid FROM pg_database WHERE datname = '$DB_NAME')
                AND 'role=$APP_USER' = ANY (s.setconfig) AND NOT pg_has_role(r.oid, '$APP_USER', 'MEMBER')" \
        | while IFS= read -r stmt; do [[ -n "$stmt" ]] && db_sql "$stmt" >/dev/null; done
}

# Functions behind RemoteMan's Users tab (Data sources > Users). They run as postgres (SECURITY DEFINER),
# so admins can manage RemoteMan logins without being superusers or having CREATEROLE, and they only
# ever touch RemoteMan logins: never postgres, the replication login or any other role on the server.
# Admin = the shared login, or a login in ${APP_USER}_admins. Everyone may change their own password.
# They live in their own schema, owned by postgres, so nobody else can replace or shadow them.
install_login_functions() {
    sed -e "s/__APP__/$APP_USER/g" -e "s/__RO__/${APP_USER}_readonly/g" -e "s/__ADM__/${APP_USER}_admins/g" \
        -e "s/__REPL__/$REPL_USER/g" -e "s/__DB__/$DB_NAME/g" <<'SQL' | pg psql -X -q -At -v ON_ERROR_STOP=1 -p "$PORT" -d "$DB_NAME" -f - >/dev/null
SET client_min_messages = warning;
CREATE SCHEMA IF NOT EXISTS remoteman_admin AUTHORIZATION postgres;
REVOKE ALL ON SCHEMA remoteman_admin FROM PUBLIC;
GRANT USAGE ON SCHEMA remoteman_admin TO __APP__, __RO__;

-- 'shared', 'admin', 'edit', 'read-only', or NULL for a role that isn't a RemoteMan login.
CREATE OR REPLACE FUNCTION remoteman_admin.access_of(p_name text) RETURNS text
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $f$
    SELECT CASE
        WHEN r.rolname = '__APP__' THEN 'shared'
        WHEN r.rolsuper OR r.rolname IN ('__RO__', '__ADM__', '__REPL__') THEN NULL
        WHEN pg_has_role(r.oid, '__ADM__', 'MEMBER') THEN 'admin'
        WHEN pg_has_role(r.oid, '__APP__', 'MEMBER') THEN 'edit'
        WHEN pg_has_role(r.oid, '__RO__', 'MEMBER') THEN 'read-only'
    END
    FROM pg_roles r WHERE r.rolname = p_name
$f$;

CREATE OR REPLACE FUNCTION remoteman_admin.is_admin() RETURNS boolean
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $f$
    SELECT COALESCE(remoteman_admin.access_of(session_user) IN ('shared', 'admin'), false)
        OR (SELECT rolsuper FROM pg_roles WHERE rolname = session_user)
$f$;

-- Who am I, and does this server have the functions (version) RemoteMan expects.
CREATE OR REPLACE FUNCTION remoteman_admin.me(OUT login text, OUT access text, OUT is_admin boolean, OUT version int)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $f$
    SELECT session_user::text, remoteman_admin.access_of(session_user), remoteman_admin.is_admin(), 2
$f$;

CREATE OR REPLACE FUNCTION remoteman_admin.require_admin() RETURNS void
LANGUAGE plpgsql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $f$
BEGIN
    IF NOT remoteman_admin.is_admin() THEN
        RAISE EXCEPTION 'Only RemoteMan admins can manage logins.' USING ERRCODE = 'insufficient_privilege';
    END IF;
END $f$;

-- A RemoteMan login someone may change: exists, and is one of ours (not postgres, the groups or replication).
CREATE OR REPLACE FUNCTION remoteman_admin.require_login(p_name text) RETURNS text
LANGUAGE plpgsql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $f$
DECLARE a text;
BEGIN
    IF NOT EXISTS (SELECT FROM pg_roles WHERE rolname = p_name) THEN
        RAISE EXCEPTION 'There''s no login called %.', p_name USING ERRCODE = 'undefined_object';
    END IF;
    a := remoteman_admin.access_of(p_name);
    IF a IS NULL THEN
        RAISE EXCEPTION '% isn''t a RemoteMan login.', p_name USING ERRCODE = 'insufficient_privilege';
    END IF;
    RETURN a;
END $f$;

CREATE OR REPLACE FUNCTION remoteman_admin.check_password(p_password text) RETURNS void
LANGUAGE plpgsql IMMUTABLE SET search_path = pg_catalog, pg_temp AS $f$
BEGIN
    IF p_password IS NULL OR length(p_password) < 8 THEN
        RAISE EXCEPTION 'The password must be at least 8 characters.' USING ERRCODE = 'invalid_parameter_value';
    END IF;
END $f$;

CREATE OR REPLACE FUNCTION remoteman_admin.apply_access(p_name text, p_access text) RETURNS void
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $f$
DECLARE g text;
BEGIN
    IF p_access NOT IN ('read-only', 'edit', 'admin') THEN
        RAISE EXCEPTION 'Access must be read-only, edit or admin.' USING ERRCODE = 'invalid_parameter_value';
    END IF;
    -- Direct grants only, so a role that is in a group through another role isn't touched by mistake.
    FOREACH g IN ARRAY ARRAY['__RO__', '__APP__', '__ADM__'] LOOP
        IF EXISTS (SELECT FROM pg_auth_members m WHERE m.roleid = g::regrole AND m.member = p_name::regrole) THEN
            EXECUTE format('REVOKE %I FROM %I', g, p_name);
        END IF;
    END LOOP;
    -- Editors also get "SET role = __APP__" for this database (so tables RemoteMan creates stay owned by the
    -- shared login). PostgreSQL refuses that inside a SECURITY DEFINER function, so the watcher service
    -- applies it within a few seconds (sync_role_settings in remoteman-db).
    IF p_access = 'read-only' THEN
        EXECUTE format('GRANT %I TO %I', '__RO__', p_name);
    ELSE
        EXECUTE format('GRANT %I TO %I', '__APP__', p_name);
        IF p_access = 'admin' THEN EXECUTE format('GRANT %I TO %I', '__ADM__', p_name); END IF;
    END IF;
END $f$;

CREATE OR REPLACE FUNCTION remoteman_admin.list()
RETURNS TABLE (login text, access text, can_login boolean, connections int)
LANGUAGE plpgsql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $f$
BEGIN
    PERFORM remoteman_admin.require_admin();
    RETURN QUERY
        SELECT r.rolname::text, remoteman_admin.access_of(r.rolname), r.rolcanlogin,
               (SELECT count(*)::int FROM pg_stat_activity a WHERE a.usename = r.rolname AND a.datname = current_database())
        FROM pg_roles r
        WHERE remoteman_admin.access_of(r.rolname) IS NOT NULL
        ORDER BY r.rolname <> '__APP__', r.rolname;
END $f$;

-- This server and the standbys streaming from it, for the status dots.
CREATE OR REPLACE FUNCTION remoteman_admin.servers()
RETURNS TABLE (address text, role text, state text, lag_bytes bigint)
LANGUAGE plpgsql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $f$
BEGIN
    PERFORM remoteman_admin.require_admin();
    RETURN QUERY
        SELECT COALESCE(host(inet_server_addr()), 'local'), CASE WHEN pg_is_in_recovery() THEN 'standby' ELSE 'primary' END, 'up', 0::bigint
        UNION ALL
        SELECT COALESCE(host(s.client_addr), 'local'), 'standby', s.state::text,
               COALESCE(pg_wal_lsn_diff(pg_current_wal_lsn(), s.replay_lsn), 0)::bigint
        FROM pg_stat_replication s;
END $f$;

-- Where the primary is, for any RemoteMan login. A client that was given only the standby's address asks
-- this and adds the primary to its connection, instead of failing on the standby's read-only tables.
-- On the primary: its own address. On a standby: the server it streams from (NULL while it isn't streaming).
CREATE OR REPLACE FUNCTION remoteman_admin.primary_address(OUT host text, OUT port int)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $f$
    SELECT host(inet_server_addr()), inet_server_port() WHERE NOT pg_is_in_recovery()
    UNION ALL
    SELECT w.sender_host, w.sender_port FROM pg_stat_wal_receiver w WHERE pg_is_in_recovery() AND w.sender_host IS NOT NULL
    LIMIT 1
$f$;

-- For RemoteMan following a failover, for any RemoteMan login: is this server a standby, its timeline (the newer
-- one wins if two servers ever answer as primary), and the other server of the pair. On the primary the other
-- server is the standby streaming from it, so a client given one address learns the second while all is well
-- and can still find the database after this server dies.
CREATE OR REPLACE FUNCTION remoteman_admin.pair_status(OUT in_recovery boolean, OUT timeline int, OUT peer_host text, OUT peer_port int)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $f$
    SELECT pg_is_in_recovery(),
        CASE WHEN pg_is_in_recovery() THEN (SELECT c.timeline_id FROM pg_control_checkpoint() c)::int
             ELSE ('x' || substr(pg_walfile_name(pg_current_wal_lsn()), 1, 8))::bit(32)::int END,
        CASE WHEN pg_is_in_recovery() THEN (SELECT w.sender_host FROM pg_stat_wal_receiver w WHERE w.sender_host IS NOT NULL LIMIT 1)
             ELSE (SELECT host(r.client_addr) FROM pg_stat_replication r WHERE r.client_addr IS NOT NULL ORDER BY r.backend_start LIMIT 1) END,
        CASE WHEN pg_is_in_recovery() THEN (SELECT w.sender_port FROM pg_stat_wal_receiver w WHERE w.sender_host IS NOT NULL LIMIT 1)
             ELSE inet_server_port() END
$f$;

CREATE OR REPLACE FUNCTION remoteman_admin.add(p_name text, p_password text, p_access text) RETURNS void
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $f$
BEGIN
    PERFORM remoteman_admin.require_admin();
    IF p_name IS NULL OR p_name !~ '^[a-z_][a-z0-9_]{0,62}$' THEN
        RAISE EXCEPTION 'Login names: lowercase letters, digits and _ only.' USING ERRCODE = 'invalid_name';
    END IF;
    IF p_name IN ('postgres', 'public', '__APP__', '__RO__', '__ADM__', '__REPL__') OR p_name LIKE 'pg\_%' THEN
        RAISE EXCEPTION '% is reserved.', p_name USING ERRCODE = 'reserved_name';
    END IF;
    IF EXISTS (SELECT FROM pg_roles WHERE rolname = p_name) THEN
        RAISE EXCEPTION '% already exists.', p_name USING ERRCODE = 'duplicate_object';
    END IF;
    PERFORM remoteman_admin.check_password(p_password);
    EXECUTE format('CREATE ROLE %I LOGIN PASSWORD %L', p_name, p_password);
    PERFORM remoteman_admin.apply_access(p_name, p_access);
END $f$;

CREATE OR REPLACE FUNCTION remoteman_admin.set_access(p_name text, p_access text) RETURNS void
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $f$
BEGIN
    PERFORM remoteman_admin.require_admin();
    IF remoteman_admin.require_login(p_name) = 'shared' THEN
        RAISE EXCEPTION 'The shared login''s access can''t be changed.' USING ERRCODE = 'insufficient_privilege';
    END IF;
    IF p_name = session_user THEN
        RAISE EXCEPTION 'You can''t change your own access. Ask another admin.' USING ERRCODE = 'insufficient_privilege';
    END IF;
    PERFORM remoteman_admin.apply_access(p_name, p_access);
END $f$;

-- Admins may set anyone's password (which also turns a disabled login back on); anyone may set their own.
CREATE OR REPLACE FUNCTION remoteman_admin.set_password(p_name text, p_password text) RETURNS void
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $f$
BEGIN
    IF p_name IS DISTINCT FROM session_user THEN PERFORM remoteman_admin.require_admin(); END IF;
    PERFORM remoteman_admin.require_login(p_name);
    PERFORM remoteman_admin.check_password(p_password);
    EXECUTE format('ALTER ROLE %I LOGIN PASSWORD %L', p_name, p_password);
END $f$;

CREATE OR REPLACE FUNCTION remoteman_admin.set_enabled(p_name text, p_enabled boolean) RETURNS void
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $f$
BEGIN
    PERFORM remoteman_admin.require_admin();
    PERFORM remoteman_admin.require_login(p_name);
    IF p_name = session_user AND NOT p_enabled THEN
        RAISE EXCEPTION 'You can''t disable the login you''re using.' USING ERRCODE = 'insufficient_privilege';
    END IF;
    EXECUTE format('ALTER ROLE %I %s', p_name, CASE WHEN p_enabled THEN 'LOGIN' ELSE 'NOLOGIN' END);
    IF NOT p_enabled THEN
        PERFORM pg_terminate_backend(pid) FROM pg_stat_activity WHERE usename = p_name AND pid <> pg_backend_pid();
    END IF;
END $f$;

-- Returns true when the login is gone, false when it owns something and was only disabled.
CREATE OR REPLACE FUNCTION remoteman_admin.remove(p_name text) RETURNS boolean
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $f$
BEGIN
    PERFORM remoteman_admin.require_admin();
    IF remoteman_admin.require_login(p_name) = 'shared' THEN
        RAISE EXCEPTION 'The shared login owns the data and can''t be removed. Disable it instead.' USING ERRCODE = 'insufficient_privilege';
    END IF;
    IF p_name = session_user THEN
        RAISE EXCEPTION 'You can''t remove the login you''re using.' USING ERRCODE = 'insufficient_privilege';
    END IF;
    EXECUTE format('ALTER ROLE %I NOLOGIN', p_name);
    PERFORM pg_terminate_backend(pid) FROM pg_stat_activity WHERE usename = p_name;
    BEGIN
        EXECUTE format('DROP ROLE %I', p_name);
        RETURN true;
    EXCEPTION WHEN dependent_objects_still_exist THEN
        RETURN false;
    END;
END $f$;

-- Shared settings (the Zabbix and Oxidized connections everyone on this database uses). Owned by postgres so
-- nobody can drop the guard below; everyone reads, only admins (and the shared login) may change them.
-- RemoteMan creates the same table on its own when it connects first, so ownership is taken over here.
CREATE TABLE IF NOT EXISTS public.remoteman_settings (
    name VARCHAR(100) PRIMARY KEY, value TEXT NOT NULL, updated_at BIGINT NOT NULL, updated_by VARCHAR(200) NULL);
ALTER TABLE public.remoteman_settings OWNER TO postgres;
GRANT SELECT, INSERT, UPDATE, DELETE ON public.remoteman_settings TO __APP__;
GRANT SELECT ON public.remoteman_settings TO __RO__;

CREATE OR REPLACE FUNCTION remoteman_admin.guard_settings() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $f$
BEGIN
    IF NOT remoteman_admin.is_admin() THEN
        RAISE EXCEPTION 'Only RemoteMan admins can change shared settings.' USING ERRCODE = 'insufficient_privilege';
    END IF;
    RETURN CASE WHEN TG_OP = 'DELETE' THEN OLD ELSE NEW END;
END $f$;
DROP TRIGGER IF EXISTS remoteman_settings_admins_only ON public.remoteman_settings;
CREATE TRIGGER remoteman_settings_admins_only BEFORE INSERT OR UPDATE OR DELETE ON public.remoteman_settings
    FOR EACH ROW EXECUTE FUNCTION remoteman_admin.guard_settings();

DO $d$
DECLARE f text;
BEGIN
    FOR f IN SELECT p.oid::regprocedure::text FROM pg_proc p WHERE p.pronamespace = 'remoteman_admin'::regnamespace LOOP
        EXECUTE format('REVOKE ALL ON FUNCTION %s FROM PUBLIC', f);
    END LOOP;
END $d$;
GRANT EXECUTE ON FUNCTION remoteman_admin.me(), remoteman_admin.list(), remoteman_admin.servers(),
    remoteman_admin.add(text, text, text), remoteman_admin.set_access(text, text), remoteman_admin.set_password(text, text),
    remoteman_admin.set_enabled(text, boolean), remoteman_admin.remove(text),
    remoteman_admin.primary_address(), remoteman_admin.pair_status() TO __APP__, __RO__;
SQL
}

print_conn() {  # name password
    local me pw="$2"; me="$(hostname -I | awk '{print $1}')"
    [[ "$pw" =~ [\;\'\"[:space:]] ]] && pw="\"${pw//\"/\"\"}\""   # quoted when it has ; ' " or spaces
    echo "    Host=$me:$PORT,$PEER_HOST:$PEER_PORT;Database=$DB_NAME;Username=$1;Password=$pw;Target Session Attributes=primary"
}

cmd_user() {
    need_root "user $*"; load_conf
    RO_GROUP="${APP_USER}_readonly"; ADM_GROUP="${APP_USER}_admins"
    local sub="${1:-list}"; shift || true
    case "$sub" in
        add)
            local name="${1:-}" ro=no admin=no pw=""; shift || true
            while [[ $# -gt 0 ]]; do
                case "$1" in
                    --read-only) ro=yes; shift ;;
                    --admin) admin=yes; shift ;;
                    --password) pw="$2"; shift 2 ;;
                    *) die "Unknown option $1" ;;
                esac
            done
            [[ -n "$name" ]] || die "Use: remoteman-db user add <name> [--read-only|--admin] [--password <pw>]"
            valid_name "$name"; need_primary; ensure_groups
            [[ "$name" == "$APP_USER" || "$name" == "$REPL_USER" || "$name" == "$RO_GROUP" || "$name" == "$ADM_GROUP" || "$name" == postgres ]] && die "'$name' is reserved."
            [[ "$ro$admin" == yesyes ]] && die "Pick --read-only or --admin, not both."
            role_exists "$name" && die "$name already exists. Use 'remoteman-db user passwd $name' for a new password."
            pw="${pw:-$(rand 20)}"
            local_sql "CREATE ROLE $name LOGIN PASSWORD '$(sql_quote "$pw")'" >/dev/null
            if [[ "$ro" == yes ]]; then
                local_sql "GRANT $RO_GROUP TO $name" >/dev/null
            else
                local_sql "GRANT $APP_USER TO $name; ALTER ROLE $name IN DATABASE $DB_NAME SET role = '$APP_USER'" >/dev/null
                [[ "$admin" == yes ]] && local_sql "GRANT $ADM_GROUP TO $name" >/dev/null
            fi
            say "Added $name ($( [[ $ro == yes ]] && echo read-only || { [[ $admin == yes ]] && echo admin; } || echo can edit ))."
            echo
            echo "  $name's connection string for RemoteMan (the password is shown only now):"
            echo
            print_conn "$name" "$pw"
            echo
            ;;
        list)
            is_running || die "PostgreSQL isn't running here."
            printf '%-24s %-10s %-10s %s\n' LOGIN ACCESS "ONLINE" "LAST CHANGE IN REMOTEMAN"
            local has_entries; has_entries="$(db_sql "SELECT to_regclass('public.remoteman_entries') IS NOT NULL")"
            local last="NULL"
            [[ "$has_entries" == t ]] && last="(SELECT to_char(to_timestamp(max(updated_at) / 1000.0), 'YYYY-MM-DD HH24:MI') FROM remoteman_entries WHERE updated_by = r.rolname)"
            db_sql "SELECT r.rolname,
                       CASE WHEN NOT r.rolcanlogin THEN 'disabled'
                            WHEN r.rolname = '$APP_USER' THEN 'shared'
                            WHEN pg_has_role(r.oid, '$ADM_GROUP', 'MEMBER') THEN 'admin'
                            WHEN pg_has_role(r.oid, '$APP_USER', 'MEMBER') THEN 'edit'
                            ELSE 'read-only' END,
                       (SELECT count(*) FROM pg_stat_activity a WHERE a.usename = r.rolname AND a.datname = '$DB_NAME'),
                       COALESCE($last, '-')
                FROM pg_roles r
                WHERE NOT r.rolsuper AND (r.rolname = '$APP_USER' OR pg_has_role(r.oid, '$APP_USER', 'MEMBER') OR pg_has_role(r.oid, '$RO_GROUP', 'MEMBER'))
                ORDER BY r.rolname <> '$APP_USER', r.rolname" \
                | awk -F'|' '$1 != "'"$RO_GROUP"'" && $1 != "'"$ADM_GROUP"'" { printf "%-24s %-10s %-10s %s\n", $1, $2, ($3 > 0 ? "yes (" $3 ")" : "no"), $4 }'
            if in_recovery; then echo "(This is the standby: the list is the same as on the primary.)"; fi
            ;;
        passwd)
            local name="${1:-}" pw=""; shift || true
            [[ "${1:-}" == --password ]] && pw="${2:-}"
            [[ -n "$name" ]] || die "Use: remoteman-db user passwd <name> [--password <pw>]"
            valid_name "$name"; need_primary
            role_exists "$name" || die "There's no login called $name."
            [[ "$name" == "$REPL_USER" || "$name" == "$RO_GROUP" || "$name" == "$ADM_GROUP" ]] && die "'$name' isn't a person's login."
            pw="${pw:-$(rand 20)}"
            local_sql "ALTER ROLE $name LOGIN PASSWORD '$(sql_quote "$pw")'" >/dev/null
            say "New password for $name. Their connection string (shown only now):"
            echo
            print_conn "$name" "$pw"
            echo
            ;;
        remove)
            local name="${1:-}"
            [[ -n "$name" ]] || die "Use: remoteman-db user remove <name>"
            valid_name "$name"; need_primary
            role_exists "$name" || die "There's no login called $name."
            [[ "$name" == "$REPL_USER" || "$name" == "$RO_GROUP" || "$name" == "$ADM_GROUP" || "$name" == postgres ]] && die "'$name' can't be removed."
            if [[ "$name" == "$APP_USER" ]]; then
                # It owns the data, so it stays; it just can't be logged in with any more.
                local_sql "ALTER ROLE $APP_USER NOLOGIN" >/dev/null
                local_sql "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE usename = '$APP_USER'" >/dev/null
                say "The shared login $APP_USER is disabled. 'remoteman-db user passwd $APP_USER' turns it back on."
                return
            fi
            local_sql "ALTER ROLE $name NOLOGIN" >/dev/null
            local_sql "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE usename = '$name'" >/dev/null
            if local_sql "DROP ROLE $name" >/dev/null 2>&1; then
                say "Removed $name and closed their open connections. Their name stays on the changes they made."
            else
                say "Disabled $name and closed their open connections (they own something in the database, so the login is kept but can't log in)."
            fi
            ;;
        *) die "Use: remoteman-db user add|list|passwd|remove" ;;
    esac
}

# After copying a newer remoteman-db.sh to a server that is already set up: refresh the helper,
# the access rules and the watcher. Run it on both servers.
cmd_update() {
    need_root update; load_conf
    write_settings
    install_helper
    systemctl restart remoteman-db-watch.service 2>/dev/null || true
    is_running && cluster reload
    if is_running && ! in_recovery; then ensure_groups; fi
    say "Updated $(hostname -s)."
}

# ---------------------------------------------------------------- shared-session relay
# Lets teammates join each other's shared RDP/SSH sessions from different networks. Both sides connect
# out to it; it only pipes bytes (the session is TLS end to end). RemoteMan looks for it on the database
# servers at port 47120 by itself, so nothing needs setting up in the app. Install it on both servers.
RELAY_PORT="${RELAY_PORT:-47120}"
RELAY_FILE=/usr/local/lib/remoteman/remoteman-relay.py

write_relay() {
    mkdir -p "$(dirname "$RELAY_FILE")"
    cat > "$RELAY_FILE" <<'PYEOF'
#!/usr/bin/env python3
"""RemoteMan shared-session relay.

Lets a teammate join a shared session when they can't reach the host directly (different networks,
no VPN). Both sides connect *out* to this relay, which only splices bytes: TLS runs end to end between
guest and host, pinned to the host's certificate, so the relay can't read or change anything.

Protocol (one ASCII line, then raw bytes):
  host  -> HOST <share>           relay -> OK; later CONN <id> per guest, PING now and then
  guest -> JOIN <share>           relay -> OK once spliced to the host, or NOHOST
  host  -> ACCEPT <share> <id>    relay -> OK, then this connection is the guest's pipe
  STATS (from loopback only)      relay -> one JSON line of counters, for the server admin page

Standard library only (Python 3.8+). Usage: remoteman-relay.py [--port 47120] [--bind 0.0.0.0]
"""
import argparse
import asyncio
import json
import secrets
import time

MAX_LINE = 200
MAX_PENDING = 200
JOIN_WAIT = 10

hosts = {}      # share -> writer of the host's control connection
pending = {}    # conn id -> (share, future that gets the host's (reader, writer))
stats = {"bytes": 0, "pipes": 0, "joins": 0, "started": time.time()}


async def read_line(reader):
    line = await asyncio.wait_for(reader.readuntil(b"\n"), 15)
    if len(line) > MAX_LINE:
        raise ValueError("line too long")
    return line.decode("ascii", "replace").strip()


async def send(writer, text):
    writer.write((text + "\n").encode("ascii"))
    await writer.drain()


async def pipe(reader, writer):
    try:
        while True:
            data = await reader.read(65536)
            if not data:
                break
            stats["bytes"] += len(data)
            writer.write(data)
            await writer.drain()
    except (ConnectionError, asyncio.CancelledError, OSError):
        pass
    finally:
        try:
            writer.close()
        except Exception:
            pass


async def serve(reader, writer):
    keep = False
    try:
        parts = (await read_line(reader)).split()
        if len(parts) == 2 and parts[0] == "HOST":
            share = parts[1]
            old = hosts.get(share)
            if old is not None and old is not writer:
                old.close()
            hosts[share] = writer
            await send(writer, "OK")
            keep = True
            try:
                while True:
                    try:
                        data = await asyncio.wait_for(reader.read(256), 30)
                        if not data:
                            break
                    except asyncio.TimeoutError:
                        await send(writer, "PING")
            finally:
                if hosts.get(share) is writer:
                    del hosts[share]
                keep = False
        elif len(parts) == 2 and parts[0] == "JOIN":
            share = parts[1]
            host = hosts.get(share)
            if host is None or len(pending) >= MAX_PENDING:
                await send(writer, "NOHOST")
                return
            conn = secrets.token_hex(6)
            fut = asyncio.get_running_loop().create_future()
            pending[conn] = (share, fut)
            try:
                await send(host, "CONN " + conn)
                h_reader, h_writer = await asyncio.wait_for(fut, JOIN_WAIT)
            finally:
                pending.pop(conn, None)
            await send(writer, "OK")
            keep = True
            stats["pipes"] += 1
            stats["joins"] += 1
            try:
                await asyncio.gather(pipe(reader, h_writer), pipe(h_reader, writer))
            finally:
                stats["pipes"] -= 1
            keep = False
        elif parts == ["STATS"]:
            # Counters for the admin page next door; only on loopback, and nothing that names a share.
            peer = writer.get_extra_info("peername") or ("",)
            if peer[0] in ("127.0.0.1", "::1"):
                await send(writer, json.dumps({"hosts": len(hosts), "guests": stats["pipes"], "bytes": stats["bytes"],
                                               "joins": stats["joins"], "up_since": stats["started"]}))
        elif len(parts) == 3 and parts[0] == "ACCEPT":
            share, conn = parts[1], parts[2]
            item = pending.get(conn)
            if item is None or item[0] != share or item[1].done():
                await send(writer, "NOCONN")
                return
            await send(writer, "OK")
            keep = True
            item[1].set_result((reader, writer))
    except Exception:
        keep = False
    finally:
        if not keep:
            try:
                writer.close()
            except Exception:
                pass


async def main():
    ap = argparse.ArgumentParser(description="RemoteMan shared-session relay")
    ap.add_argument("--port", type=int, default=47120)
    ap.add_argument("--bind", default="0.0.0.0")
    args = ap.parse_args()
    server = await asyncio.start_server(serve, args.bind, args.port)
    print(f"RemoteMan relay listening on {args.bind}:{args.port}", flush=True)
    async with server:
        await server.serve_forever()


if __name__ == "__main__":
    asyncio.run(main())
PYEOF
    chmod 755 "$RELAY_FILE"
}

cmd_relay() {
    case "${1:-}" in
        install)
            need_root "relay install"
            command -v python3 >/dev/null || { say "Installing python3"; apt-get install -y -qq python3 >/dev/null; }
            id remoteman-relay >/dev/null 2>&1 || useradd --system --no-create-home --shell /usr/sbin/nologin remoteman-relay
            write_relay
            cat > /etc/systemd/system/remoteman-relay.service <<EOF
[Unit]
Description=RemoteMan shared-session relay
After=network-online.target
Wants=network-online.target

[Service]
User=remoteman-relay
ExecStart=/usr/bin/python3 $RELAY_FILE --port $RELAY_PORT
Restart=always
RestartSec=2
NoNewPrivileges=true
ProtectSystem=strict
ProtectHome=true
PrivateTmp=true

[Install]
WantedBy=multi-user.target
EOF
            systemctl daemon-reload
            systemctl enable --now remoteman-relay.service >/dev/null 2>&1
            systemctl restart remoteman-relay.service
            if command -v ufw >/dev/null && ufw status 2>/dev/null | grep -q "Status: active"; then
                say "Opening port $RELAY_PORT in ufw"; ufw allow "$RELAY_PORT"/tcp >/dev/null
            fi
            sleep 1
            systemctl is-active --quiet remoteman-relay.service || die "The relay didn't start: journalctl -u remoteman-relay"
            say "Relay running on port $RELAY_PORT. RemoteMan finds it on its own; teammates on other networks can now join shared sessions."
            say "Teammates must be able to reach this server on TCP $RELAY_PORT (open it on any firewall or port forward in front of it)."
            ;;
        status)
            systemctl --no-pager status remoteman-relay.service 2>/dev/null | head -5 || say "The relay isn't installed."
            ;;
        remove)
            need_root "relay remove"
            systemctl disable --now remoteman-relay.service >/dev/null 2>&1 || true
            rm -f /etc/systemd/system/remoteman-relay.service "$RELAY_FILE"
            systemctl daemon-reload
            say "Relay removed."
            ;;
        *) die "Use: remoteman-db relay install|status|remove" ;;
    esac
}

usage() { sed -n '2,20p' "$0" | sed 's/^# \{0,1\}//'; }

case "${1:-}" in
    first) shift; cmd_first "$@" ;;
    second) shift; cmd_second "$@" ;;
    status) cmd_status ;;
    promote) shift; cmd_promote "$@" ;;
    failover) shift; cmd_failover "$@" ;;
    unfence) cmd_unfence ;;
    rejoin) shift; cmd_rejoin "$@" ;;
    pre-start) cmd_pre_start ;;
    watch) cmd_watch ;;
    conn) cmd_conn ;;
    user) shift; cmd_user "$@" ;;
    update) cmd_update ;;
    relay) shift; cmd_relay "$@" ;;
    *) usage ;;
esac
