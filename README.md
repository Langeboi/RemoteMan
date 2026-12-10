# RemoteMan

A fast, lean remote connection manager for Windows: RDP, SSH, web and VNC in one window,
with a shared team database as an option. Built for labs, homelabs and schoolwork.

## Build

Requires Windows 10/11 and the .NET 10 SDK (`winget install Microsoft.DotNet.SDK.10`).

```powershell
dotnet build RemoteMan.sln -c Release
dotnet run --project src/RemoteMan.App
```

The first build downloads xterm.js (MIT) into `src/RemoteMan.App/Assets/terminal/vendor`.
WebView2 runtime ships with Windows 11 and current Windows 10.

## What works in this first cut

- **Dashboard** tab, pinned first and open at startup: totals, entries by protocol, largest folders, Zabbix
  host states, open problems and a 24 hour trend, your connections per day and by weekday/hour (a local
  log of the sessions you open), entry growth, favorites and recent (double-click to connect), housekeeping checks
  (missing credentials, duplicate hosts, entries that ask for a login, unused credentials). Widgets button
  turns each one on or off.
- Tree of folders, RDP, SSH, web, VNC and credential entries. Search box doubles as quick connect
  (`ssh host`, `rdp://host:3390`, `https://…`).
- Several hosts per entry: primary first, then fallbacks, each probed with a 2 s TCP check.
- **Ctrl+click** a credential while a connection is selected to link it.
- Pick several entries: **Ctrl+click** adds or removes one, **Shift+click** or **Shift+Up/Down** (and
  Shift+Home/End) takes a range from the anchor, like Explorer. Move them to a folder together.
- Login per entry or folder: none, inherited from the folder, a saved credential, your Windows login, or typed
  into the entry. Credential types: user name + password (+ domain), SSH key (stored, generated, or a key file
  on disk), client certificate (.pfx), secret / API key; "ask for the password when connecting" is optional.
- Built-in 2FA codes: give a password or SSH-key login its authenticator secret (the setup key, an
  `otpauth://` link, or paste a screenshot of the QR code) and the live code shows on the entry's overview with a
  countdown ring. Copy it in one click (near the end of a window you get the next code). SSH answers
  verification-code prompts, web entries fill code fields, and `{totp}` works in login scripts. SHA-1/256/512,
  6–8 digits and custom periods; the secret is encrypted like the password and shared through the database.
- Right-click menu: connect / connect with (mstsc, another credential, Windows login, admin session), edit,
  duplicate, move to, favorites, copy user / password / both / host, link credential, open with (mstsc,
  .rdp file, WinSCP, ping), properties and history, delete. Drag entries onto folders to move them.
- Duplicate (Ctrl+D) opens the editor on the copy so you change what differs before saving.
- Copy user name (Ctrl+Shift+U), password (Ctrl+Shift+P) or both (Ctrl+Shift+B: paste once for the user
  name, again for the password). Passwords stay out of clipboard history and are cleared after 30 s.
- RDP embedded (Windows' own mstscax control), resizes with the tab, no certificate prompts. A session that drops on
  its own (server restart, network gone) reconnects quietly in the background for up to a minute, then the tab closes.
- Many RDP sessions stay light: the client offers the RDP 8+ graphics pipeline so servers with H.264/AVC
  enabled stream video-coded frames that Windows decodes on the GPU; background tabs are hidden at the
  window level and drop their mouse hook.
- SSH in an xterm.js terminal: host keys accepted automatically (trust on first use, changes logged),
  modern and legacy algorithms, password / keyboard-interactive / key auth (OpenSSH, PEM, PuTTY .ppk).
- Web in embedded Chromium (WebView2) with certificate errors skipped and automatic login (finds the user
  and password boxes, fills them, presses login; handles late-loading and two-step login pages, with
  optional CSS selectors per entry), or opened
  in Edge, Chrome or Brave in a separate window.
- Copy on select in SSH, RDP and web tabs (no Ctrl+C needed); right click pastes in SSH.
- RDP file transfer over the RDP clipboard: copy files on one side, paste on the other, drag files from this PC
  straight onto the remote desktop or an open remote folder, or drop them on the tab's side strip and press Ctrl+V
  in the remote folder.
- SSH **Files** panel (Ctrl+Shift+F): SFTP over the same login, browse, upload/download files and whole
  folders, drop files on the terminal or panel to upload.
- VNC through an installed viewer (TigerVNC, TightVNC, RealVNC, UltraVNC).
- SSH **jump hosts**: pick another SSH entry to connect through (chains, each hop with its own login and
  fallback hosts). The terminal and the Files panel both go through it.
- **Snippets** panel in SSH tabs (Ctrl+Shift+S): saved commands sent to this tab or to several open SSH
  tabs at once, with `{host}`, `{user}` and `{name}` filled in per session. Snippets are filed as
  `Category/Group`; the panel shows one category at a time with collapsible groups, and the filter searches
  them all. 111 built-in snippets for Debian (40), FortiOS 7.6 (34) and MikroTik RouterOS 7.25 (37) are
  added on first run. Snippets are typed, not run: you check them, fill in an IP or interface where one is
  marked "fill in", and press Enter (tick "Also press Enter" to run one straight away). Snippets
  live in the data source, so a team shares them.
- **Network scan** (More > Scan network, or right-click a folder): saved subnets (CIDR, ranges, single hosts), scanned
  from this PC or through a gateway site's connector, for SSH, RDP, HTTPS, HTTP, VNC, Telnet, WinRM, Proxmox, WinBox and
  any ports you add. Every open port is checked by talking its protocol, so a firewall that accepts everything doesn't
  show up as a device. Names come from the device itself (after an SSH login), DNS checked both ways, the RDP
  certificate, NetBIOS and web certificates; vendor and OS from SSH banners and web pages. Ticked logins (saved credentials, or user
  names, passwords and domains typed right in the scan window) are tried in order on
  SSH, RDP with NLA (stopped right after the server's verdict, no session) and web login pop-ups, and the one that works
  is linked to the new entry (a typed one is saved as a credential first, or typed into the entry). Services that already have an entry (by IP, name or a DNS name resolving to the IP) are
  shown but can't be ticked. Tick devices and press Create: entries get the name, address, port, login, vendor icon,
  gateway site and MAC address (for Wake-on-LAN), in the folder you pick or a folder per subnet.
- **Import** (File > Import): Devolutions RDM exports (.rdm XML or JSON), .rdp files, PuTTY saved sessions
  (from the registry or a .reg export, with .ppk keys). Preview with tick boxes, duplicates skipped.
- **Export and backup** (File > Export and backup): password-encrypted `.rmx` files (AES-256-GCM, PBKDF2
  600k) that open on any PC into any data source; optional daily automatic backup keeping the newest N;
  restore into a new folder or merge back in place.
- Data sources: local SQLite (default), or shared PostgreSQL, SQL Server or MySQL/MariaDB with
  multi-server failover, live updates and presence (who is viewing, editing or connected).
- **Team chat** on shared databases: a contact list of groups and people, direct messages, and `#` links to
  entries, folders, credentials (name only), snippets and config backups that open in the reader's tree.
  Messages are stored encrypted with the team vault key. Files, pictures and GIFs (up to 10 MB) are sent
  with the paperclip, by dropping them from Explorer or by pasting; pictures and GIFs show inline, other
  files get Open and Save. Each file is encrypted with a key of its own that only the message carries.
  With a GIPHY API key (More, Chat GIFs), a GIF button searches GIPHY; the picked GIF is sent as a file.
- **AI apps over MCP** (AI button at the top right, Ctrl+Shift+A): RemoteMan is an MCP server for Claude
  Desktop, Claude Code, VS Code and other MCP apps. Switch it on, then "Add to Claude Desktop" (writes its
  config) or copy the setup for Claude Code, VS Code or anything else. The app can list and look up entries,
  see open sessions, read an SSH, Telnet or serial terminal, type into it (you press Enter, unless you allow
  running commands), open entries, see who on the team is where, and check Zabbix problems and Oxidized
  backups (configs only if you allow it). Passwords, keys, stored usernames and secret fields are never
  shared, and every tool call shows in the box's activity list.
- Users are the database login (local files: your Windows account). Every entry records when it was
  created and last modified, and by whom (shown in the properties pane).
- Optional single sign-on: a shared database can use your Windows login (SQL Server integrated security,
  PostgreSQL/MySQL Kerberos), and RDP and web entries can log in as "(my Windows login)".
- Offline mode: if the database drops, the database icon (stacked layers) in the status bar turns red, entries keep working from memory (or from an
  encrypted local cache at startup), edits wait, and RemoteMan retries every 15 s. When the database is
  back the icon turns green and everything missed shows up live.

## Shared database server (Docker)

The team database (PostgreSQL with a hot standby, automatic failover, an admin page and the shared-session
relay) runs as one container per server. Save this as `compose.yaml` on the first server and run
`docker compose up -d`:

```yaml
services:
  remoteman:
    image: ghcr.io/langeboi/remoteman-server:latest     # :test for test builds
    container_name: remoteman
    network_mode: host            # PostgreSQL on 5432, admin page on 4433
    restart: unless-stopped
    stop_grace_period: 60s
    environment:
      NAME: db1                   # this server's name in the cluster
      TZ: Europe/Copenhagen       # times in the admin page and the nightly backup
      # REMOTEMAN_PASSWORD: change-me   # password of the shared "remoteman" login (random and printed in the log if left out)
      # ADVERTISE: 10.0.0.11            # address others reach this server on (found by itself)
      # BACKUP_AT: "03:00"              # nightly backup on the primary ("off" to turn off), BACKUP_KEEP: 7
    volumes:
      - remoteman-data:/var/lib/remoteman
    logging:                      # keep Docker's own log of this container small
      options: {max-size: "10m", max-file: "3"}

  relay:                          # shared sessions for teammates on other networks (optional)
    image: ghcr.io/langeboi/remoteman-server:latest
    command: relay
    network_mode: host            # port 47120
    restart: unless-stopped
    logging:
      options: {max-size: "10m", max-file: "3"}

volumes:
  remoteman-data:
```

Then open `https://<server>:4433`, sign in as `remoteman` (the password is in `docker compose logs remoteman`)
and add the second server under **Servers > Add server**: it gives you that server's `compose.yaml`,
join key included. Use `:test` instead of `:latest` to follow test builds; `deploy/switch-channel.sh` switches an existing server either way. More in [deploy/docker](deploy/docker/README.md);
the script for servers without Docker is still in [deploy/postgres](deploy/postgres/README.md).

## Gateway: other networks without a VPN

Reach the database and the machines at school, in a friend's homelab or behind CG-NAT over 443, with no port
forwarding on their side. A relay runs at home (or anywhere with a public IP) and a connector runs in each remote
network; both only connect out, and RemoteMan's traffic is encrypted end to end through them.

- **Set up the relay with one command** on any Linux box:
  `curl -fsSL https://raw.githubusercontent.com/langeboi/remoteman/main/deploy/gateway/install-relay.sh | sudo sh`.
  It prints a one-time link that creates your admin.
- **Manage everything in the relay's web admin console** at `https://<your relay>/rmrelay/`: add sites, start
  connectors with a one-line install, set which subnets each site may reach, invite people and PCs, pause or remove
  devices, and watch connectors, tunnels and activity live. Sign-in is a password plus an optional authenticator code.
- **In RemoteMan**, paste the invite link under **More > Integrations > Gateway settings**, then pick a site on a folder, an entry or the
  data source. A **Gateway** pill appears at the bottom left; its light shows the relay's state, and clicking it opens
  a live status box (relay latency, open tunnels, traffic, sites).

Full guide, proxy examples and the CLI in [deploy/gateway](deploy/gateway/README.md).

## Install

Download `RemoteMan-win-Setup.exe` from the [latest release](https://github.com/Langeboi/RemoteMan/releases/latest)
and run it. It installs for your Windows user (no admin prompt) into `%LocalAppData%\RemoteMan`, adds
Start menu and desktop shortcuts, registers RemoteMan in **Settings > Apps > Installed apps** for uninstalling,
and installs the .NET 10 desktop runtime first if the PC doesn't have it. Your entries and settings in
`%AppData%\RemoteMan` are kept across updates.

To try a build before it's released, open a run of the
[build workflow](https://github.com/Langeboi/RemoteMan/actions/workflows/build.yml) and download the
`RemoteMan-Setup-…` artifact (sign in to GitHub first). Test builds are numbered below the next release
(`0.3.0-ci.42` while 0.3.0 is the next release), so an installed test build updates to the real release when it comes out.

### Linux

Debian/Ubuntu (`.deb`) and Arch (`.pkg.tar.zst` and `PKGBUILD`) packages are on every release and test build. To build them yourself, run `build/linux/package.sh <version>`. See [docs/linux.md](docs/linux.md) for how to install them, what the Linux app does so far, and where it differs from Windows.

### Build the installer yourself

Useful when SmartScreen stops the downloaded installer (it is unsigned for now): a file you build on your own
PC isn't marked as downloaded from the internet, so SmartScreen doesn't flag it. Company rules such as
AppLocker, WDAC or Intune can still block it; that's your IT department's call, and code signing is the
lasting fix.

You need Windows 10/11 with:

- Git: `winget install Git.Git`
- .NET 10 SDK: `winget install Microsoft.DotNet.SDK.10` (it asks for admin; without admin rights, Microsoft's
  [dotnet-install script](https://learn.microsoft.com/dotnet/core/tools/dotnet-install-script) installs it
  for your user only)
- Internet access to NuGet and jsDelivr (the first build downloads packages and xterm.js)

Then, in a new PowerShell window:

```powershell
git clone -b test/all-features https://github.com/Langeboi/RemoteMan.git
cd RemoteMan
.\build\build-installer.ps1 -Install
```

The script does what the CI build does: runs the tests, publishes the app, installs the Velopack CLI (`vpk`)
for your user if needed, and builds `releases\RemoteMan-test-Setup.exe` with `build\pack.ps1`. `-Install` runs
the installer when it's done. Other options: `-SkipTests`, `-Channel ''` (follow normal releases instead of
test builds) and `-Version 0.1.0-local.1`. The default version, `<version>-local.<date>.<time>`, sits above
the test builds of the same version, so an installed local build updates itself to the next release or the
next test build after a version bump. To build again later: `git pull`, then run the script again.

If PowerShell says running scripts is disabled, allow it for this window only with
`Set-ExecutionPolicy -Scope Process RemoteSigned` and run the script again. If that is refused because your
company sets the policy, ask IT rather than working around it.

The same steps by hand:

```powershell
dotnet test tests/RemoteMan.Tests -c Release
dotnet publish src/RemoteMan.App -c Release -r win-x64 --self-contained false -p:Version=0.1.0-local.1 -o publish
dotnet tool install -g vpk --version 1.2.161
.\build\pack.ps1 -Version 0.1.0-local.1 -Channel test
```

## Updates

The installed app checks GitHub Releases 15 seconds after start and every 4 hours after that. When a new
version exists, a banner under the menu bar offers **Update**; it downloads in the background (only the
changes, when a delta is available) and then offers **Restart now**. Choosing **On next launch** applies it the next
time RemoteMan starts. **Help > Check for updates** checks on demand, and **Help > Check automatically**
turns the background checks off. A copy run from the build folder isn't installed and doesn't self-update.

To publish a release, push a version tag:

```
git tag v0.2.0
git push origin v0.2.0
```

The `release` workflow builds the installer and update packages with [Velopack](https://velopack.io),
writes release notes from the commits since the previous tag, and publishes the GitHub release. A tag with
a suffix such as `v0.2.0-beta.1` becomes a prerelease, which installed copies skip.

See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) for the design.
