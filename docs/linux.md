# RemoteMan on Linux

RemoteMan for Linux is the cross-platform app in `src/RemoteMan.Desktop`, built with Avalonia. It runs the same
view models, settings, data sources and protocol code as the Windows app (`src/RemoteMan.Client`,
`src/RemoteMan.Protocols`). Only the screens are new. Once it can do everything the WPF app can, Windows will use it
too.

## Install

Every release and test build has these files:

| Distribution | File | Install |
|---|---|---|
| Debian 13+, Ubuntu 24.04+, Mint 22+, Pop!_OS 24.04+ | `remoteman_<version>_amd64.deb` | `sudo apt install ./remoteman_<version>_amd64.deb` |
| Arch, Manjaro, EndeavourOS | `remoteman-<version>-1-x86_64.pkg.tar.zst` | `sudo pacman -U remoteman-<version>-1-x86_64.pkg.tar.zst` |
| Arch (build it yourself) | `PKGBUILD` | `makepkg -si` in a folder containing the PKGBUILD |
| Any other x86-64 distribution | `remoteman-<version>-linux-x64.tar.gz` | Unpack the archive and run `remoteman/remoteman` |

The app is self-contained, so .NET doesn't need to be installed. The packages pull in what the app uses from the
system:

| Used for | Debian / Ubuntu | Arch |
|---|---|---|
| RDP tabs | `freerdp3-x11` (on Debian 12, from bookworm-backports) | `freerdp` (3.x) |
| Saved passwords in the keyring | `libsecret-tools` | `libsecret` |
| Web and terminal tabs | `libwebkit2gtk-4.1-0` | `webkit2gtk-4.1` |
| Opening links and folders | `xdg-utils` | `xdg-utils` |

The app runs on X11 and on Wayland desktops. On Wayland it uses XWayland, because FreeRDP's window is docked into the
RDP tab through X11.

## Where things are kept

- Settings and the local database: `~/.config/RemoteMan/`
- The key that protects saved passwords: stored in the desktop keyring (GNOME Keyring or KWallet, through the
  Secret Service). On systems without a keyring it's kept in `~/.local/share/RemoteMan/local.key`, readable only by
  you.
- Files dropped on an RDP tab: `~/.config/RemoteMan/Transfer/<entry>/`, shown on the remote computer as
  `\\tsclient\RemoteMan`.

## What works in the test builds

- The entry tree, search and quick connect, the dashboard, and the overview of the selected entry.
- **The full entry editor**, the same as on Windows: every protocol's settings, fallback hosts, saved or typed logins
  (password, SSH key, certificate, secret), the password generator, 2FA secrets (also read from a copied screenshot or
  an image of the QR code), custom icons and vendor marks, tab colours, custom fields, folder defaults, Zabbix links,
  and "Pick on page" for web logins. The New menu lists every entry type and your templates, and the templates
  manager (make, change, starter templates, Save as template on an entry) works as on Windows.
- **SSH, Telnet and serial tabs**: the same xterm.js terminal as Windows, with jump hosts, port forwards, the session
  log, login scripts, copy on select, paste on right-click, and automatic reconnect.
  - **Files** (Ctrl+Shift+E): an SFTP side panel on the same login. Browse, upload (button, drag and drop, or paste
    copied files into the terminal), download to your download folder, delete.
  - **Snippets** (Ctrl+Shift+S): saved commands, filed by category and group, sent to this tab or to several SSH tabs
    at once. Add the built-in Debian and MikroTik snippets from the ⋯ menu.
  - **Broadcast** (Ctrl+Shift+M): type once into several SSH tabs. Esc twice stops it; pasting several lines into
    several tabs asks first.
  - **Aa**: terminal theme, font, size, scrollback, text highlighting, find and clear.
- **RDP tabs**: FreeRDP is docked in the tab and resizes with it, and the remote desktop follows the new size. The
  entry's RDP settings (RD Gateway, multi-monitor full screen, clipboard, drives, sound, microphone, printers,
  colour depth, speed) are passed to FreeRDP. It reconnects automatically when the connection drops.
- **Web tabs**: WebKitGTK with self-signed certificates accepted (per entry), the login filled in and submitted, and
  Proxmox console sign-in.
- Shared data sources (PostgreSQL, SQL Server, MySQL, RemoteMan server), the gateway and presence all work, because
  they run the same code as on Windows.
- External tools: VNC opens in TigerVNC, RealVNC, TightVNC or Remmina. Browse files opens FileZilla. Ping and
  PowerShell open in your terminal. WinBox uses the native Linux WinBox 4.
- **The ☰ menu** at the top right: duplicate, delete, copy the login, templates, the password generator
  (Ctrl+Shift+G), data sources, account, import, export and backup, restore, preferences, theme, updates and release
  notes.
- **Theme picker**: the same themes, shadings and terminal colours as Windows. A theme change asks to restart the app.
- **Data source manager**, including the Users tab for PostgreSQL logins, and the data source picker on the tree
  header (switch source, account, expand or collapse all).
- **Account sign-in** for RemoteMan server data sources, with the vault passphrase prompt.
- **Import** from Remote Desktop Manager exports, .rdp files and PuTTY (read from `~/.putty/sessions` or a .reg file).
- **Export, automatic backup and restore** of .rmx files.
- **First-run setup**, the same steps as Windows. Run it again from ☰ > Preferences.
- **Team chat** on shared data sources: direct messages, groups and Everyone, # links to entries (with Connect and
  Show in tree), code blocks, files and pictures (attach, drop or paste), animated GIFs and the GIPHY picker. The chat
  button in the title bar shows unread messages; Ctrl+Shift+M opens it, and clicking someone's avatar starts a chat.
- **Pop-up cards** in the bottom-right corner: chat messages while chat is closed, connection problems with Retry,
  Edit entry and Details, and shared-session invites with Join.
- **Sharing a terminal tab** with teammates (right-click the tab or the entry, or Ctrl+Shift+S): the amber share bar
  shows who's watching and who has control; give control, take it back, ask for it, invite more people, or stop.
  Joining a teammate's shared terminal opens it in a tab.
- **Zabbix**: settings (☰ > Integrations), test connection, import hosts into folders, link entries to hosts, health
  icons on entries and problem counts on folders, and the Zabbix button in the status bar.
- **Oxidized**: settings, linking entries to devices, the device list Oxidized gets from the RemoteMan server, and the
  **config backups** tab with every saved version, what changed between two versions, find, copy and save.
- **What's new** tab, opened after an update and from ☰ > What's new.
- **Network scan** (☰ > Scan network, or right-click a folder): finds machines on your subnets, tries saved and typed
  logins, and creates entries with their services.
- **AI apps (MCP)**: the AI button in the title bar (Ctrl+Shift+A) lets Claude Desktop, Claude Code or VS Code use
  RemoteMan, with the same permissions and activity log as Windows.
- **SFTP and FTP file tabs**: this computer on the left, the server on the right; drag between them, drag files in from
  your file manager, or use the arrow buttons. New folder and delete on the server.
- **Own window or full screen**: entries set to open in their own window (Misc > Open in) get one; F11 switches it to
  full screen and back.
- **Gateway**: ☰ > Integrations > Gateway settings takes an invite link, and the Gateway pill in the status bar shows
  the relay, sites, tunnels and traffic, and switches between Auto, Connected and Disconnected.
- **Updates**: the app checks the release page (stable or test channel), downloads the .deb or Arch package and
  installs it through `pkexec`. Without `pkexec` it shows the install command to copy.

## Differences from Windows that stay

Some Windows features have no Linux equivalent. Where a close substitute exists, the Linux app uses it:

| Windows | Linux |
|---|---|
| Sharing the picture of an RDP tab with teammates, or watching one shared from Windows (Windows Desktop Sharing) | No Linux equivalent yet. Sharing terminal tabs works the same both ways. |
| "Windows login" (single sign-on) for RDP, web and SQL Server | The entry needs a saved login. Kerberos (`kinit`) may stand in where it's set up, but it isn't tested yet. |
| Dropping files straight onto the remote desktop | Drop them on the strip at the top of the RDP tab. They appear in `\\tsclient\RemoteMan`. Copying and pasting files works too. |
| Code-signed installer and automatic updates (Velopack) | The app downloads the new .deb or Arch package and installs it with `pkexec` (it asks for your password). |
| Passwords protected with Windows DPAPI | Passwords are protected with a key kept in the desktop keyring. Passwords saved on Windows in a local data source can't be read on Linux. Shared data sources that use a vault passphrase work on both. |
| UltraVNC | Not available for Linux. VNC opens in TigerVNC, RealVNC, TightVNC or Remmina. |
| PowerShell remoting (WinRM) to Windows hosts | Needs PowerShell 7 with the PSWSMan module on Linux. |
