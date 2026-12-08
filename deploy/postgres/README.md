# Redundant database for RemoteMan (two Debian/Ubuntu servers)

> Prefer Docker? The same setup, plus an admin web page, is in [deploy/docker](../docker/README.md).

Two PostgreSQL servers: the **first** is the primary, the **second** keeps a live copy (streaming
replication) and takes over if the first one dies. RemoteMan is given both hosts in one connection
string and always uses whichever is the primary, so a failover needs nothing from the users.

Why PostgreSQL: it's the only one of RemoteMan's databases that pushes changes to every client
instantly (LISTEN/NOTIFY), its replication is built in and free, and it's light enough for two small VMs.

## Set up

Copy `remoteman-db.sh` to both servers.

**Server 1**

```bash
sudo bash remoteman-db.sh first --peer 10.0.0.12 --auto-failover       # IP of server 2
```

It installs PostgreSQL 17, creates the `remoteman` database and login, and prints two things: the
command to run on server 2 (with a one-time join key), and the connection string for RemoteMan.

**Server 2**: run the command server 1 printed, for example

```bash
sudo bash remoteman-db.sh second --primary 10.0.0.11 --join <key> --auto-failover
```

**RemoteMan**: the Data sources button at the bottom of the left icon rail, then Add, type PostgreSQL, and paste the connection string:

```
Host=10.0.0.11:5432,10.0.0.12:5432;Database=remoteman;Username=remoteman;Password=…;Target Session Attributes=primary
```

(Two lines, one per server, work too: RemoteMan joins them into the string above.)

## Day to day

Both servers get a `remoteman-db` command:

| Command | What it does |
| --- | --- |
| `remoteman-db status` | Which server is primary, how far behind the standby is, and whether automatic failover is ready |
| `sudo remoteman-db failover on` / `off` | Automatic failover on this server (turn it on on both) |
| `sudo remoteman-db promote` | Make the standby the primary (manual failover) |
| `sudo remoteman-db rejoin` | Turn this server into the standby of the other one (`--full` copies everything) |
| `sudo remoteman-db unfence` | Let a primary that set itself aside take writes again (see below) |
| `remoteman-db conn` | The connection string for RemoteMan (without the password) |
| `sudo remoteman-db user …` | Personal logins, see below |

## Logins: one per person

Setup creates one shared login, `remoteman`. Give each person their own instead, so RemoteMan shows
their name on what they change and on who's connected, and so you can shut one person out without
changing everyone's password.

### From RemoteMan (Data sources > Users)

Sign in with the shared `remoteman` login (or any login with Admin access), open Data sources, pick the
PostgreSQL data source and switch to the **Users** tab. There you can:

- **Add login**: name, password (generated, or your own) and access: *Read only*, *Can edit* or *Admin*.
  RemoteMan then shows that person's connection string once, with copy buttons.
- **Reset password**, **Change access**, **Disable / Enable** and **Remove** a login.
- See who is connected now, everyone's last change, and whether the standby is in sync.

Admins are the only ones who see the list. Everyone else gets *Change my password* on that tab, and
RemoteMan saves the new password in their data source for them.

A good start: sign in as `remoteman`, add yourself as Admin, switch your data source to your own login,
add the rest of the team, then disable `remoteman` on the same tab.

The tab needs a one-time update of the servers (RemoteMan tells you if it's missing): copy the new
`remoteman-db.sh` to both servers and run `sudo bash remoteman-db.sh update` on each. That installs a few
functions in the database that can only create, change or remove RemoteMan logins (never `postgres`, the
replication login or anything else), and only admins may call them, so nobody needs to be a database
superuser. Logins live in the database, so the standby gets every change by replication.

### Shared Zabbix and Oxidized settings

The Zabbix and Oxidized connections (URL, API token, jump host, refresh and matching) are kept in the
database, so everyone on it gets them without setting anything up. The token and password are encrypted
with the team vault passphrase like every other secret. Everyone can read them; only **Admin** logins
(and the shared `remoteman` login) can change them, in More > Integrations > Zabbix settings / Oxidized settings.
The server enforces that, so an editor can't change them with another client either.

Servers set up before this need the same `sudo bash remoteman-db.sh update` on each (it adds the
`remoteman_settings` table and the admins-only guard). Until then the settings still work, but anyone who
can edit could change them. The first admin who opens RemoteMan after updating is asked whether to share the
Zabbix and Oxidized settings their PC already has.

### From the command line

Run these on the **primary** (logins reach the standby by themselves):

| Command | What it does |
| --- | --- |
| `sudo remoteman-db user add anna` | New login that can edit. Prints a password and Anna's connection string |
| `sudo remoteman-db user add bo --read-only` | New login that can see everything but change nothing |
| `sudo remoteman-db user add lange --admin` | New login that can edit and manage the other logins in RemoteMan |
| `sudo remoteman-db user list` | Everyone, their access, whether they're connected now, and their last change |
| `sudo remoteman-db user passwd anna` | New password (prints a new connection string) |
| `sudo remoteman-db user remove anna` | Removes the login and closes their open connections. Their name stays on past changes |

Add `--password <pw>` to `add` or `passwd` to choose the password instead of getting a random one.

Each person puts their own connection string into RemoteMan's data source. The saved passwords in
RemoteMan are still encrypted with the team vault passphrase, so everyone also needs that. A
read-only person gets a short "can only read" message if they try to save.

When everyone has their own login, turn the shared one off with `sudo remoteman-db user remove remoteman`.
It keeps owning the data but can't log in any more; `user passwd remoteman` turns it back on.

**Already set up before logins existed?** Copy the new `remoteman-db.sh` to both servers and run
`sudo bash remoteman-db.sh update` on each. It updates the `remoteman-db` command and lets the new
logins through.

**Someone typed only one server's address?** RemoteMan copes: whichever server it reaches tells it about the other one
(the standby names its primary, the primary its standby), and RemoteMan adds it, so it still finds the database after a
failover. If only the standby can be reached from that PC it keeps working read-only instead of showing offline. This
needs a `remoteman-db.sh` from December 2026 or later, run with `update` on the primary. Giving both addresses
(`Host=server1:5432,server2:5432;…;Target Session Attributes=primary`) is still best.

## Automatic failover

Turn it on on **both** servers (setups from before December 2026 had it on the second one only):

```bash
sudo bash remoteman-db.sh update        # the new script, on each server
sudo remoteman-db failover on           # on each server
remoteman-db status                     # the last line says whether the witness answers
```

`failover on` uses the server's default gateway as the *witness* and refuses if it doesn't answer ping. Name another
always-on machine with `--witness 10.0.0.1`, or `--witness 10.0.0.1:53` where ping is blocked (a TCP port is then tried
instead). `--after 60` waits 60 seconds instead of 30 before a takeover.

Before planned work on the primary (a reboot for updates is fine, it's back within 30 seconds), run
`sudo remoteman-db failover off` on the standby, and `on` again afterwards.

### What happens when a server goes down

- **Standby down**: saves pause for up to 10 seconds, then carry on without it. When it comes back it catches up by
  itself and saves wait for it again (see *No lost saves* below).
- **Primary down** (machine off, crashed, or PostgreSQL stopped): after 30 seconds the standby takes over. RemoteMan
  works read-only on the standby meanwhile, and saves again within a few seconds of the takeover. Nobody has to do
  anything. Without automatic failover, run `sudo remoteman-db promote` on the standby.
- **Old primary comes back**: before PostgreSQL starts it sees that the other server took over, rewinds itself and
  starts as the new standby. The watcher checks every 5 seconds as well, so two primaries never stay side by side.

### Why two primaries can't both take saves (split-brain)

The standby only takes over when all of these hold:

- the primary's machine doesn't answer at all, or answers with PostgreSQL stopped. If it still answers ping or its
  port, but its database doesn't, the standby leaves it alone and logs why (that's a firewall or a half-broken link,
  and the primary may still be serving everyone else);
- the witness answers, so it isn't the standby that lost the network;
- it was receiving the primary's changes right up to the moment the primary went away.

And the primary watches itself: when it can reach neither the standby nor the witness for 15 seconds, it has lost the
network and the standby is about to take over, so it **sets itself aside**: it restarts read-only. Anyone who can
still reach it can read, but nobody can save there. When the network is back it either rejoins the new primary as its
standby, or, if the standby never took over, becomes the primary again by itself. `remoteman-db status` shows when a
server is set aside, and `sudo remoteman-db unfence` ends it by hand.

### No lost saves

While the standby is connected, replication is synchronous: a save only counts once the standby has it too, so a
takeover never loses a save that RemoteMan was told succeeded. When the standby goes away (and the primary still has
the network), the primary stops waiting for it after a few seconds, so saves never hang on a dead standby.

The log of every decision: `journalctl -t remoteman-db`.

## Notes

- Tested on Debian and Ubuntu with systemd. PostgreSQL comes from apt.postgresql.org so both servers get
  the same version; set `PG_VERSION=16` (on both) to use another one.
- The firewall must let the two servers reach each other, and RemoteMan reach both, on TCP 5432.
  An active `ufw` is opened automatically.
- Settings live in `/etc/postgresql/<version>/main/conf.d/remoteman.conf` and `/etc/remoteman-db.conf`
  (root only; it holds the replication password).
- Two servers can't tell "the other one is dead" from "the link between us is down" with certainty. The witness and
  the checks above cover what happens in a homelab: a server or its network going away. The one case they can't
  settle is both servers reaching the witness but not each other at all, not even by ping (a firewall rule that
  cuts just those two off from each other). If only port 5432 is blocked between them, the standby sees the primary
  still answers ping and stays a standby.
- Both servers use the same PostgreSQL port (the script's default); RemoteMan assumes so when it learns the second
  server's address from the first.

## Shared sessions across networks (relay)

RemoteMan's shared sessions (right-click an RDP or SSH entry > Shared session…) connect teammates
straight to the host when they're on the same LAN or VPN. For teammates on other networks, install
the relay on the database servers:

```bash
sudo remoteman-db relay install     # on both servers
remoteman-db relay status
```

It listens on TCP 47120 and only pipes bytes between the two RemoteMans; the session itself is
encrypted end to end and pinned to the host's certificate, so the relay can't read it. RemoteMan
looks for it on the database servers by itself, so there's nothing to set in the app. Make sure
teammates can reach port 47120 (firewall, port forward). It needs only `python3`.
