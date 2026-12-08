"""Keeps the volume from filling up: old PostgreSQL logs, stale rows, unused replication slots. Also the disk report."""
import glob
import os
import sqlite3
import time

from . import common as C
from . import store
from .common import log

LOG_KEEP_DAYS = C.env_int("LOG_KEEP_DAYS", 3)
LOG_KEEP_MB = C.env_int("LOG_KEEP_MB", 200)
PRESENCE_KEEP_DAYS = 7          # "who's on what" rows the app didn't remove (it crashed or lost its network)


def run(primary):
    """Hourly, on every server. Database rows only on the primary (standbys get the result by replication)."""
    for name, fn in (("logs", prune_logs), ("history", store.prune), ("history file", compact_sqlite)):
        try:
            fn()
        except Exception as e:  # noqa: BLE001
            log.warning("Cleaning up %s failed: %s", name, e)
    if primary:
        try:
            prune_rows()
        except Exception as e:  # noqa: BLE001
            log.warning("Cleaning up old rows failed: %s", e)


def _log_files():
    files = []
    for f in glob.glob(os.path.join(C.LOG_DIR, "*")):
        if os.path.isfile(f):
            st = os.stat(f)
            files.append((st.st_mtime, st.st_size, f))
    return sorted(files)


def prune_logs():
    """PostgreSQL's log files: drop those older than LOG_KEEP_DAYS, then the oldest until the folder is under
    LOG_KEEP_MB. The newest file of each kind (.json, .log: the ones PostgreSQL writes to now, and the login history
    reads) always stays."""
    files = _log_files()
    current = {}
    for _, _, path in files:
        current[os.path.splitext(path)[1]] = path      # sorted oldest first, so the newest of each kind wins
    old = [f for f in files if f[2] not in current.values()]
    cutoff = time.time() - LOG_KEEP_DAYS * 86400
    total = sum(sz for _, sz, _ in files)
    freed = 0
    for mtime, size, path in old:
        over = total - freed > LOG_KEEP_MB * 1048576
        # Files touched in the last hour may still be read by the login history; leave them.
        if (mtime < cutoff or over) and mtime < time.time() - 3600:
            try:
                os.remove(path)
                freed += size
            except OSError:
                pass
    if freed:
        log.info("Removed %.0f MB of old PostgreSQL logs", freed / 1048576)
    return freed


def compact_sqlite():
    """The admin page's own history file: fold its write-ahead file back in so it doesn't keep growing."""
    if not os.path.exists(C.ADMIN_DB):
        return
    c = sqlite3.connect(C.ADMIN_DB, timeout=10)
    try:
        c.execute("PRAGMA wal_checkpoint(TRUNCATE)")
    finally:
        c.close()


def prune_rows():
    """Rows nobody needs any more: presence of apps that went away without saying so, long-expired session invites."""
    now_ms = int(time.time() * 1000)
    if C.q1("SELECT to_regclass('public.remoteman_presence') IS NOT NULL", db=C.DB_NAME):
        C.q("DELETE FROM remoteman_presence WHERE last_seen < %s", (now_ms - PRESENCE_KEEP_DAYS * 86400000,), db=C.DB_NAME)
    if C.q1("SELECT to_regclass('public.remoteman_shares') IS NOT NULL", db=C.DB_NAME):
        C.q("DELETE FROM remoteman_shares WHERE expires_at < %s", (now_ms - 86400000,), db=C.DB_NAME)


def cleanup_now(primary):
    """`remoteman-db cleanup`: everything above right away, plus a checkpoint so PostgreSQL can recycle WAL files."""
    before = du(C.BASE)
    run(primary)
    msgs = []
    if primary:
        lost = C.q("SELECT slot_name FROM pg_replication_slots WHERE NOT active AND wal_status = 'lost'") or []
        for (sl,) in lost:
            C.q("SELECT pg_drop_replication_slot(%s)", (sl,))
            msgs.append(f"Dropped replication slot {sl}: its server was away too long and will copy the database again.")
        if C.q1("SELECT to_regclass('public.remoteman_presence') IS NOT NULL", db=C.DB_NAME):
            C.q("VACUUM (ANALYZE) remoteman_presence", db=C.DB_NAME)
    C.q("CHECKPOINT")
    after = du(C.BASE)
    msgs.append(f"Volume: {fmt(before)} before, {fmt(after)} now.")
    return msgs


# ---------------------------------------------------------------- disk report
def du(path):
    total = 0
    for root, _, files in os.walk(path):
        for f in files:
            try:
                total += os.lstat(os.path.join(root, f)).st_blocks * 512
            except OSError:
                pass
    return total


def fmt(n):
    n = float(n or 0)
    for unit in ("B", "KB", "MB", "GB"):
        if n < 1024 or unit == "GB":
            return f"{n:.0f} {unit}" if unit in ("B", "KB") else f"{n:.1f} {unit}"
        n /= 1024


def report():
    """What takes the space in this server's volume, biggest first, and the biggest tables."""
    parts = {
        "WAL (pg_wal)": os.path.join(C.PGDATA, "pg_wal"),
        "PostgreSQL logs": C.LOG_DIR,
        "Backups": C.BACKUP_DIR,
    }
    sizes = {k: du(v) for k, v in parts.items()}
    data = du(C.PGDATA) - sizes["WAL (pg_wal)"]
    sizes["Database files (pgdata without WAL)"] = data
    sizes["Admin page history (admin.sqlite)"] = sum(
        os.path.getsize(f) for f in glob.glob(C.ADMIN_DB + "*") if os.path.isfile(f))
    total = du(C.BASE)
    lines = [f"Volume {C.BASE}: {fmt(total)}"]
    try:
        st = os.statvfs(C.BASE)
        free = st.f_bavail * st.f_frsize
        lines[0] += f" (disk: {fmt(free)} free of {fmt(st.f_blocks * st.f_frsize)})"
    except OSError:
        pass
    for k, v in sorted(sizes.items(), key=lambda kv: -kv[1]):
        lines.append(f"  {fmt(v):>10}  {k}")
    try:
        slots = C.q("""SELECT slot_name, active, wal_status,
                COALESCE(pg_wal_lsn_diff(CASE WHEN pg_is_in_recovery() THEN pg_last_wal_receive_lsn() ELSE pg_current_wal_lsn() END,
                                         restart_lsn), 0)
            FROM pg_replication_slots ORDER BY 4 DESC""") or []
        if slots:
            lines.append("\nReplication slots (WAL each one keeps for its server):")
            for name, active, status, held in slots:
                lines.append(f"  {fmt(held):>10}  {name}  {'streaming' if active else 'not connected'}  {status or ''}")
        tables = C.q("""SELECT n.nspname || '.' || c.relname, pg_total_relation_size(c.oid), s.n_live_tup, s.n_dead_tup,
                    s.last_autovacuum
                FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                LEFT JOIN pg_stat_user_tables s ON s.relid = c.oid
                WHERE c.relkind IN ('r', 'm') AND n.nspname NOT IN ('pg_catalog', 'information_schema')
                ORDER BY 2 DESC LIMIT 10""", db=C.DB_NAME) or []
        lines.append(f"\nDatabase {C.DB_NAME}: {fmt(C.q1('SELECT pg_database_size(%s)', (C.DB_NAME,)))}. Biggest tables:")
        for name, size, live, dead, vac in tables:
            lines.append(f"  {fmt(size):>10}  {name}  ({live or 0} rows, {dead or 0} dead"
                         f"{', vacuumed ' + vac.strftime('%Y-%m-%d %H:%M') if vac else ''})")
    except Exception as e:  # noqa: BLE001
        lines.append(f"\n(Couldn't ask PostgreSQL: {str(e).strip()})")
    return "\n".join(lines)
