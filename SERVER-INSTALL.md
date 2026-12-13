# Installing ZeroLag on a dedicated server

ZeroLag replaces one file of an OpenRA **release-20250330** dedicated server:
`OpenRA.Game.dll`. Players need nothing and notice nothing except that the game no longer
freezes for everyone when one player lags.

On Linux under systemd, `tools/openra-update` does all of the steps below, and every later
update, with one command: see "Updating with one command" in the worked example further down.

## 1. Get the file

Download `OpenRA.Game.dll` and `OpenRA.Game.dll.sha256` from the
[Releases](../../releases) page, or build it yourself (see the README). Check the hash:

```sh
sha256sum -c OpenRA.Game.dll.sha256
```

## 2. Find your server's copy

| Install | Location of `OpenRA.Game.dll` |
|---|---|
| Linux, extracted AppImage | `<extracted>/usr/lib/openra/` |
| Linux, distribution package | usually `/usr/lib/openra/` or `/usr/lib64/openra/` |
| Windows | the game's install folder (next to `OpenRA.Server.exe`) |
| macOS | `OpenRA.app/Contents/Resources/` |
| Built from source | `bin/` |

If in doubt, look at the server's log: the first lines of `Logs/dedicated-server.log` (or
the console) print the paths it loaded.

## 3. Swap it in

Keep the original so you can go back:

```sh
L=/path/to/lib/openra
cp "$L/OpenRA.Game.dll" "$L/OpenRA.Game.dll.stock"
mv OpenRA.Game.dll "$L/OpenRA.Game.dll"
```

Use `mv` (or `install`), never `cp` over the existing file: a running server has the file
mapped into memory, and overwriting it in place can crash the game in progress, while `mv`
puts a new file in its place and the running server keeps the old one until it restarts.
So do this any time and restart the server when nobody is playing. On Windows, stop the
server first; the file is locked while it runs.

## 4. Restart and check

After a restart, start a game and look for this line in `Logs/dedicated-server.log`:

```
Netcode: dynamic.
```

That confirms ZeroLag is active. (`Netcode: classic.` means `Server.Netcode=classic` was
set; no line at all means the stock file is still in use.)

## 5. Optional settings

Passed like any other server setting (command line, `settings.yaml`, or your service's
environment file):

```
Server.VoteKickSlowest=True         # players can type !kickslow, or just kickslow (recommended)
Server.NameSlowestPlayer=True       # chat messages name the slow player
Server.AnnounceSpeedChanges=True    # tell everyone of every speed change (default: only the slow player is told, privately; !speed on opts in)
Server.AnnounceGameSpeed=False      # no chat messages about game speed at all (log only; players can also !quiet)
Server.MinGameSpeed=0               # no floor: follow the slowest PC however slow (default 85: a PC needing less is left behind)
Server.MinGameSpeedByPlayers=10:80,12:75,14:72   # lower floors for bigger games (this is the default; empty for MinGameSpeed always)
Server.MaxPlayerLag=0               # slow everyone as soon as a PC falls behind (default: it may lag alone for 3 s first)
Server.PaceLog=True                 # Logs/zerolag-pace.log: one CSV line per player per second of the server's measurements (default off; a few MB an hour)
Server.MaxPlayerBuffer=1500         # buffer up to 1.5 s automatically for a player whose connection keeps dropping out (default 0: only on request, !buffer)
Server.LobbyOptions=none            # the maps' own lobby options (default: explored map, reusable engineers and bounties preferred on every map)
Server.LobbyOptions=explored=True,startingcash=10000   # other preferences, id=value pairs, in place of the default three
Server.MaxCatchUpSpeed=200          # ask a player far behind for at most 2x (default 400)
Server.MaxWaitForStalledPlayer=0    # never pause for a player who stops responding (default 3000 ms)
Server.StartDelay=0                 # start the moment the last player has loaded (default 2000 ms: let their graphics warm up first)
Server.LastPlayerTimeLimit=0        # never end a game because one human player is left (default 20: the minutes it may go on after that)
Server.Netcode=classic              # original behaviour, without swapping the file back
Server.ZeroLagNotice=False          # no "server: type !help for special server info and commands." line when players join
```

The README explains each one. Defaults are: announcements on, nobody named, no vote, a 30%
floor, a 3 s lag budget, buffering up to 1.5 s, catch-up up to 4x, a 3 s pause at most, join
notice off, 20 minutes for a game that is down to one human player.

## Rolling back

```sh
mv "$L/OpenRA.Game.dll.stock" "$L/OpenRA.Game.dll"
```

and restart. Or set `Server.Netcode=classic`, which keeps the file but restores the
original scheduling.

## Worked example: several instances under systemd (Linux)

This is the layout the ZeroLag test servers use: one extracted AppImage per machine, one
systemd instance per port, and one state directory per instance. Most Linux hosts have
something like it.

```
/opt/openra/release-20250330/          the extracted AppImage
/opt/openra/current -> release-20250330 what the service runs
    usr/bin/openra-ra-server           the launcher
    usr/lib/openra/OpenRA.Game.dll     <- ZeroLag goes here (one copy, shared by all instances)
    usr/lib/openra/OpenRA.Game.dll.stock  the original

/etc/systemd/system/openra-ra@.service            one template unit, instantiated per port
/etc/systemd/system/openra-ra@.service.d/override.conf   log rotation (below)
/etc/openra/1234.env, 1235.env, ...               name and settings per instance

/var/lib/openra/1234/                  state directory of the instance on port 1234
    Logs/dedicated-server.log          truncated at every start by the stock server
    Logs/archive/<timestamp>/          the previous runs' logs (from the rotation below)
    Replays/ra/release-20250330/       one server-side replay per game
    maps/, motd.txt
```

The unit:

```ini
# /etc/systemd/system/openra-ra@.service
[Unit]
Description=OpenRA Red Alert dedicated server (port %i)
After=network-online.target
Wants=network-online.target

[Service]
User=openra
Group=openra
EnvironmentFile=/etc/openra/%i.env
StateDirectory=openra/%i
ExecStart=/opt/openra/current/usr/bin/openra-ra-server Engine.SupportDir=/var/lib/openra/%i Server.ListenPort=%i "Server.Name=${SERVER_NAME}" $EXTRA_ARGS
Restart=always
RestartSec=5

[Install]
WantedBy=multi-user.target
```

The settings go in the instance's environment file:

```sh
# /etc/openra/1234.env
SERVER_NAME=My server (ZeroLag)
EXTRA_ARGS=Server.VoteKickSlowest=True Server.AdvertiseOnline=True
```

The stock server empties `dedicated-server.log` every time the process starts. (After a
game, the launcher starts a fresh server inside the same process, so the log and the process
carry on; the process itself only starts anew when it exits or is restarted, which is when
`Restart=always` matters.) This override moves the previous run's logs aside first (note `%%`
for `%` inside a unit file; `|| true` so a hiccup here never stops the server from starting):

```ini
# /etc/systemd/system/openra-ra@.service.d/override.conf
[Service]
ExecStartPre=
ExecStartPre=/bin/sh -c 'L=/var/lib/openra/%i/Logs; A=$L/archive/$(date +%%F-%%H%%M%%S); ls $L/dedicated-*.log >/dev/null 2>&1 && mkdir -p "$A" && mv $L/dedicated-*.log $L/zerolag-pace.log "$A"/ 2>/dev/null || true'
```

(`zerolag-pace.log` is only there with `Server.PaceLog=True`; listing it keeps it with the
rest instead of losing it.)

### Updating with one command

`tools/openra-update` installs and updates ZeroLag on this layout and fetches the build
itself, with git, so there is nothing to download or copy between machines:

```sh
# once per machine
sudo curl -fsSLo /usr/local/bin/openra-update https://raw.githubusercontent.com/enfilade6500/OpenRA-ZeroLag/zerolag/tools/openra-update
sudo chmod 755 /usr/local/bin/openra-update

openra-update zerolag     # follow the released version and install its newest build now
openra-update             # from then on: update to the newest build of the channel followed
openra-update status      # what is installed, what each instance runs, who is connected
```

A channel is a branch of the repository: `zerolag` is the released version, `v1.6` and the like
are versions in testing (`openra-update channels` lists those that have builds). GitHub builds
`OpenRA.Game.dll` on every push to such a branch and publishes it as the one commit of branch
`build/<channel>`, with its SHA-256, a `BUILD` file saying what it is, and the tools; that
commit is what the script fetches. It then does what the manual steps below do:

- It checks the hash, and that the build is for the OpenRA release in the install directory.
- It keeps the file it replaces as `OpenRA.Game.dll.previous` (and the original, the first
  time, as `OpenRA.Game.dll.stock`) and renames the new one into place. Running instances keep
  the old file until they restart, so a game in progress is not touched.
- It restarts each instance that nobody is connected to: no one in its lobby, no one in a
  game. An instance in use is left running and reported.
- It refreshes `openra-grab`, `openra-replay-digest` and itself from the same build.

```
$ openra-update
Channel v1.6: zerolag-v1.6-dev24-g1a2b3c4 (commit 1a2b3c4d, built 2026-12-13T01:10:44Z)
Installed: zerolag-v1.6-dev22-g295fa43 (commit 295fa437, built 2026-12-12T23:02:10Z, channel v1.6)
Installed zerolag-v1.6-dev24-g1a2b3c4; the file it replaced is OpenRA.Game.dll.previous.
  openra-ra@1234         port 1234   zerolag-v1.6-dev22-g295fa43      nobody connected   restarted
  openra-ra@1235         port 1235   zerolag-v1.6-dev22-g295fa43      9 connected        in use, left running on the older file
  openra-ra@1236         port 1236   zerolag-v1.6-dev22-g295fa43      nobody connected   restarted
1 still on the older file. "openra-update restart" once they are free, or "openra-update wait" to restart each as it empties.
```

`openra-update restart` restarts the ones that have emptied since; `openra-update wait` keeps
checking every 20 s and restarts each as it empties, until none is left. `openra-update
rollback` puts the previous file back (and, run again, the newer one). For another layout,
`/etc/openra/update.conf` sets `LIB=` (the directory with the server's `OpenRA.Game.dll`),
`UNIT=` (the units' name up to the instance, default `openra-ra@`), `REPO=` or `STATE=`.

### Updating by hand

Installing or updating ZeroLag on this layout without the script:

```sh
mkdir zerolag && cd zerolag        # a fresh directory, so an old .sha256 can't be picked up
wget https://github.com/enfilade6500/OpenRA-ZeroLag/releases/latest/download/OpenRA.Game.dll
wget https://github.com/enfilade6500/OpenRA-ZeroLag/releases/latest/download/OpenRA.Game.dll.sha256
sha256sum -c OpenRA.Game.dll.sha256

L=/opt/openra/current/usr/lib/openra
sudo cp "$L/OpenRA.Game.dll" "$L/OpenRA.Game.dll.stock"     # first time only
sudo cp "$L/OpenRA.Game.dll" "$L/OpenRA.Game.dll.previous"  # to roll back to
sudo install -m 644 OpenRA.Game.dll "$L/OpenRA.Game.dll.new" && sudo mv -f "$L/OpenRA.Game.dll.new" "$L/OpenRA.Game.dll"
# mv, not cp over the file: a running instance has the file mapped and can crash mid-game if it is overwritten in place

# when nobody is playing; each instance picks the file up as it restarts
sudo systemctl restart openra-ra@1234 openra-ra@1235 openra-ra@1236
```

The state directories belong to the service user, so reading them takes `sudo`. Two small
tools in `tools/` collect what is worth looking at:

```sh
sudo install -m 755 tools/openra-grab        /usr/local/bin/openra-grab
sudo install -m 755 tools/replay-digest.py   /usr/local/bin/openra-replay-digest
```

(`openra-update` installs both and keeps them current.)

`openra-grab` writes one `.tgz` to your home directory with every instance's `Logs/` and, for
the games, a digest of each replay (`openra-grab 6` for the past six hours, `openra-grab` for
all of them, `-f` to include the `.orarep` files themselves). Replays are megabytes a game,
nearly all of it unit orders; the digest keeps what the logs do not have and drops the rest:
map, players and teams, outcomes and when, game length, every chat line with its time into the
game, the server's announcements, defeats, surrenders, pauses and departures, each player's
orders per minute, and whether the game went out of sync and which client diverged (every
client's world hash is in the replay). A 10 MB replay becomes 10 KB, as
`<instance>/Digests/<game>.json` and `.txt`.

`openra-replay-digest` works on its own too (Python 3, standard library only):

```sh
sudo openra-replay-digest --since 48h -o ~/digests /var/lib/openra/*/Replays   # one JSON per game
sudo openra-replay-digest --text /var/lib/openra/1234/Replays/ra/release-20250330/ra-Server-2026-11-14T063102Z.orarep
```

A replay without its metadata footer is one the server did not finish writing (killed or died
mid-game); the digest says so and reports everything up to the last packet. Players' IP
addresses are left out unless `--ips` is given.

### Keeping the host from restarting the server under a game

On Ubuntu, `unattended-upgrades` runs daily between 06:00 and 07:00 UTC, and `needrestart`
then restarts every service whose process is using a library that was just replaced. A .NET
server uses libc, OpenSSL, ICU and the .NET runtime, all of which get security updates, so
sooner or later every instance on the machine is restarted in the same second, with whatever
games are on. The journal shows it plainly (`apt-daily-upgrade.service` starting, then a sweep
of `Stopping ...` lines for unrelated services and the game units together). Tell needrestart
to leave the game servers alone:

```perl
# /etc/needrestart/conf.d/50-openra.conf
# Never restart the game servers behind players' backs; restart them by hand at a quiet time.
$nrconf{override_rc}{qr(^openra-ra@)} = 0;
```

It is read on every run, nothing to reload. Updates then wait until you restart the units
yourself (`needrestart` lists them as pending when you log in), because the launcher's
between-games restart stays inside the old process and picks nothing up. Two companions:
`grep Automatic-Reboot /etc/apt/apt.conf.d/50unattended-upgrades` should be `"false"`, or a
kernel update reboots the box under the players instead; and if you would rather the upgrades
ran at a dead hour anyway, `sudo systemctl edit apt-daily-upgrade.timer` with

```ini
[Timer]
OnCalendar=
OnCalendar=*-*-* 10:00
RandomizedDelaySec=30m
```

moves them (10:00 UTC is 2–3 am on the US west coast; pick your own quiet hour).

Two more things the launcher does not do for you. It only starts a fresh server when a
started game has no connections left, so a single spectator who stays after everyone else
has gone keeps a finished game "running" indefinitely, and a process that dies or hangs mid-game
is not restarted by it; `Restart=always` in the unit covers a death, nothing covers a hang
short of someone noticing the server has vanished from the list.

## Reading the log

```sh
grep -E "Netcode:|Slowing|too slow|caught up|full speed|behind|dropped out|buffer|waiting|waited|paused|Summary for|Server not keeping up|Server summary|vote|is down to|Ending the game" Logs/dedicated-server.log
```

- `Slowing the game to 78% ... so that Name can keep up (their computer is managing 80% ...)` —
  a player's PC couldn't keep up and the game was slowed. The game then sits just under
  that speed and edges up while the player keeps up; `Name has kept up at 83% for 15s;
  probing for more speed.` means it is being sped back up properly, and `Speeding the game
  up to 92% was too much for Name (0.4s behind and falling further); back to 82%.` means
  that attempt found the ceiling again and the game went back to what the player managed.
- `Name has left; speeding the game back up.` — the player the game was slowed down for is
  gone; the game speeds up from where it is and stops wherever the next-slowest computer's
  ceiling turns out to be.
- `Name's connection dropped out for 1.2s; buffering 1.4s for them from now on.` — a
  dropout was turned into buffer for that player; nobody else is affected.
- `Name is 3.4s behind because of connection dropouts (2.1s in the last 3s), not their
  computer; the game is not slowed down for them.` — what it says.
- `Players behind: ...` — every 10 s while anyone is more than 0.5 s behind.
- `The game is down to one human player (Name): the server will end it in 20 minutes
  (Server.LastPlayerTimeLimit).` — a player's leaving left one human player in the game (or
  `no human players`, with spectators still watching). Nearly every game logs this seconds
  before it ends, as the last two players leave one after the other. `Ending the game: one
  human player (Name) for 20 minutes (Server.LastPlayerTimeLimit). Disconnecting Name, Other.`
  is the rare case where someone stayed: they were told at 5 minutes and again 5 minutes
  before the end, and the server is free again.
- `Everyone is waiting for Name, who has stopped responding.` then either `Game resumed after
  waiting 1.8s` or `Everyone waited 3.0s for Name ...; the game continues without them.` —
  a dead connection; the only thing that still pauses the game, and only for up to
  `Server.MaxWaitForStalledPlayer`.
- `Summary for Name: worst 2.1s behind, average 0.3s; caused 1 slowdown(s). Their computer
  managed 80% while it was slowing the game, and at least 143% at best. Their connection
  dropped out 12 time(s), 6.1s in total, longest 1.4s; buffered up to 1.5s for them. Their
  packets were delayed 40 time(s), 15.2s in total (their game kept running).` — one line per
  player when they leave. "Dropped out" stopped their game; "delayed" only held up their
  packets (a bursty or congested line) and cost nobody anything but their own commands.
- `Server not keeping up: delivered 87% of frames in the last 10s; frames closed 21 ms late
  on average (max 338 ms); incoming packets waited 0 ms on average (max 5 ms). The host is
  overloaded, or not scheduling the server on time.` (v1.6) — the server measuring itself, at
  most once per 30 s. This is the machine, not a player: everyone sees stutter at "full
  speed", and no player is named because none is to blame. A shared-core cloud VM that has
  run out of CPU credit looks exactly like this. `Server summary: delivered 83.7% of frames in
  real time; ... The server was not keeping up in 5 of 6 10-second windows.` closes the game.
  `Server.ReportServerSpeed=admins` (or `on`) lets `!speed` tell the lobby admin (or everyone)
  the same; off by default.

A server that is running but missing from the server list is a different matter from all of
the above: its pings to the master server are failing (`grep "Master server"` in the log, and
look for exceptions naming `master.openra.net`). The stock server has one way of staying
there: a connection to the master server that is accepted and then never answered or closed
has no time limit, the runtime waits for it instead of opening another, and every later ping
of that process times out until it is restarted, while the other instances on the same
machine stay listed. Since v1.6 such a connection is given up after 15 seconds and the next
ping opens a new one.

Note that the stock server truncates `dedicated-server.log` every time the process starts;
copy it, or rotate it from your service manager, if you want to keep it. Server-side replays
(`Replays/`) accumulate and are the most useful thing to keep alongside the log: they record
when every packet arrived, which is how the patterns in NETCODE.md were found.
