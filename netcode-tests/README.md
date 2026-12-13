# OpenRA netcode test harness

Runs a real OpenRA dedicated server (stock or patched) against headless fake
clients over simulated bad network connections, and measures what players would
experience.

## What the fake clients do

`src/FakeClient.cs` speaks the release network protocol using the release's own
`OpenRA.Game.dll` for every packet it builds or parses, and reproduces the
release client's pacing logic line by line:

- `Game.Loop` / `Game.InnerLogicTick` (logic ticks, the 250ms "don't catch up" rule)
- `OrderManager.TryTick` / `ProcessOrders` (lockstep gating, net frames, the
  "Attempted to process orders ... for frame N on frame M" crash check)
- `TickTime` (the release class itself) and TickScale handling
- `NetworkConnection.Receive` (acks, sync packets, pings with queue length)

The game world is replaced by a configurable per-tick CPU cost (with optional
random hitches), and the world sync hash is replaced by a hash of the order stream.
The clients exchange these hashes through the server exactly like real sync
hashes, so if the server ever delivers different orders to different clients, or
delivers them out of order, the run reports a desync or the release client's
crash.

Players issue orders at random (default 180 APM); each order carries a timestamp so
input delay can be measured.

## Simulated networks

`src/Link.cs` puts a userspace TCP proxy between each client and the server with
separate settings per direction: fixed delay, jitter, and random "freezes" that
hold back all traffic for a while (what a TCP retransmit after packet loss, or a
Wi-Fi hiccup, looks like to the game). Byte order is always preserved, like TCP.

## Scenarios

| name | what it simulates |
|---|---|
| clean | 4 players, all ~30ms round trip |
| slowlink | p4 has ~300ms round trip with +/-30ms jitter |
| spikes | p4 has ~80ms round trip plus 300ms freezes about every 3s each way |
| hitch | p4's PC stalls for 400ms about every 5s |
| slowcpu | p4's PC needs 44ms per 40ms tick (~90% speed at best) |
| chaos | every player has a different problem, 600 APM |
| leave | p4 quits mid-game; a 5th client never readies and is kicked at start |
| rogue | a 5th client sends a frame-stamped order packet from the lobby (the release client crashes on receiving one); the server must drop it and relay nothing |
| desync | p4's game diverges at net frame 200 (a wrong world hash from then on); the server must drop p4 with a message before its hash reaches anyone, tell the other three, who play on in sync, and keep recording the replay |
| desync2 | the same with two players: no majority, so both get every hash and end their game as on a stock server, and both are named |
| desynclate, synclate | p4's hashes reach the server 15 s after its orders (frames resolved without them): dropped alone when they are wrong, relayed when they are right |
| desyncburst | as desync, but p4's hashes arrive several frames per write, so its reports for the frames after the bad one are already held when it is dropped |
| lastplayer | three players and a spectator; p2 and p3 quit, p1 and the spectator stay. With `Server.LastPlayerTimeLimit=N` on the server and `--lastplayerlimit N` here (default 20), both must get the limit's lines on schedule and be disconnected with the reason N minutes after p3 left (run N*60+40 s) |
| lastplayer2 | the same, and p1 quits 30 s later: the clock keeps running for the spectator alone |
| lastplayer0 | only the spectator quits: three human players remain, so with `Server.LastPlayerTimeLimit=1` nothing may be said or done (run 100 s) |
| holetrain, decline, lossload, outage8, deadlink, plateau, floorreturn | patterns measured in real games (see NETCODE.md, v1.1) |
| melo | the 14-player game from v1.1's first day: p4's PC fine, then ~60% for two minutes, then ~85%, then fine (run 420s) |
| wander | a PC whose ceiling wanders between ~66% and ~92% for eight minutes (run 480s) |
| nextslowest | p4 at ~60% and p3 at ~80%; p4 leaves after two minutes and p3's ceiling must be found gently (run 240s) |
| offsethold | the stuck hold of v1.2 (NETCODE.md, v1.3): p4's PC is at ~70% for a minute and then fine, but hands frames to its game 600ms late while answering pings at once, so its lateness reads 600ms high (run 240s) |

`tools/score12.py v11,v12,v13` scores these (and the regression suite) per server build;
`tools/policysim.py` is the one-second model of the control loop the v1.2 and v1.3 policies
were chosen with (`--sweep` and `--trend-sweep` run the variants, `--trace dip v1.3` prints a
timeline). `CpuSpec.ReceiveDelayMs` is the harness knob behind `offsethold`.

## Metrics (per client, after a 5s warm-up)

- **speed%**: game time simulated / wall time. 100% = the game runs at full speed.
- **freezes/min**: gaps of 100ms or more between world ticks (a visible freeze).
- **frozen-ms/min**: total time lost to those freezes.
- **max-gap**: the longest freeze.
- **own-lat / remote-lat**: time from an order being issued to it taking effect,
  for the player's own orders and for other players' orders.
- **scale**: range of TickScale values the server sent.
- **queue**: average buffered frames reported in ping replies.

## Running

Needs the .NET 8 SDK (to build the harness) and an extracted release AppImage.
The paths at the top of `build.sh` and the `tools/*.sh` scripts point at this
machine's layout; adjust them for yours.

```sh
./build.sh
tools/run-scenario.sh <server-variant> <scenario> <seconds> <seed> <port>
python3 tools/compare.py stock,fork 1,2,3
```

`tools/run-server.sh` starts a dedicated server from `servers/<variant>`, a copy of
the release's `usr/lib/openra` directory with the `OpenRA.Game.dll` under test.
`tools/testhost/` builds a copy of `OpenRA.Server.dll` that listens on IPv4 only,
because the test container has no IPv6. It isn't needed on a normal machine.

`--crashtest 1` makes the lobby admin start the game before anyone has reported
ready. That crashes the stock release dedicated server.

`--defeatbit N --defeatframe F` makes every client report world player N as defeated
from net frame F on (scenario `defeated`), to test that a defeated player stops
slowing the game.

`--votekick 1` with scenario `votekick` (and the server started with
`Server.VoteKickSlowest=True`) scripts the chat: once the server has announced a
slowdown, p1 sends `!speed`, then p1, p2 and p3 send `!kickslow`. The run passes only if
the slow player receives the kick message and is disconnected while the others keep
playing in lockstep; the chat every client saw is printed in the checks.

## Against a real server

`--host NAME-OR-IP` points the clients at a server across the network instead of one on
this machine; `--port` is its port, `--password` its password if it has one. With the
`crew` scenario nothing is simulated in the clients' paths (the real network supplies the
delay) and the PCs are fast, so what the metrics show is the server and the path to it,
as its players would experience them:

```sh
dotnet out/NetHarness.dll --host example.org --port 1234 --scenario crew --players 8 \
  --speed default --duration 300 --warmup 2 --label theirs --out theirs-1.json
```

The clients join an empty lobby (the first becomes admin and starts the game, so the
server must have no one in it and a map with enough slots), play `--duration` seconds at
`--apm` orders a minute, and report per client: speed%, freezes/min, frozen-ms/min, the
longest gap, the TickScale range the server sent, and the buffered frames it saw. A server
that stutters for its players shows it as freezes and a wide scale range at full speed.
Run the same command against a server you know to be good for the control, and with
`Server.Netcode=classic` on the suspect server if its owner will set it. Other scenarios
work too, and add their simulated faults on top of the real path.

Alongside real players (you in the lobby as admin, starting the game yourself) add
`--nosync 1`: the fake clients do not simulate the game, so their sync reports can never
match a real client's; with it they send none and ignore the ones they receive. On a public
server a stranger may take a slot while the clients are joining; with `--host` a client that
ends up in another role than intended carries on in that role and says so in the checks
(`--anyrole 0` to fail the run instead, as the fault scenarios do). `crewspec` adds
`--spectators N` spectators, which cost the server what players cost; a map allows at most
61 playable players (63 player references), spectators are not limited, so 60 players plus
140 spectators is a 200-connection game a real client can still join. `--speedat 25,55`
with `--messages 1` has p1 and p2 ask `!speed` at those seconds and prints the replies;
`--speedevery 30` asks every 30 s. `--messages 1` prints what the server said to p1 and p2
(the two that talk to it), with repeated notices collapsed (`60x [p1 p3 ...] has stopped
responding...`); `--messages 2` prints every client's.

A load test from one machine has a failure mode of its own: a hundred clients in one
process stall as one when the process does (a full garbage collection, the OS paging, the
CPU taken by something else), and from the clients' side that is indistinguishable from the
server stalling: every client sees the same gap at the same moment. So the harness watches
its own machine with a thread that only sleeps, and the checks say which it was:

    check: longest gap: 18384 ms on p1, 612.0 s into the measured window; 100 of 100 clients had their longest gap at that moment
    check: harness host: STALLED 1 time(s) for over 100 ms in the measured window, longest 18380 ms at 612.0 s (...). A gap of that length on every client at that moment is this machine, not the server.

whereas `harness host: no stalls over 100 ms in the measured window` with a gap on every
client means the server (or the path to it): a ZeroLag v1.6 server's log then has a
`Server not keeping up` line for the same moment if it was the server itself. Memory is
the usual reason for a stall: every client keeps every packet it receives for the replay
check at the end, which at a hundred clients and sixty players is close to a million small
objects a second, so above 16 clients only p1 keeps its packets (`--record all` to keep
every client's for the replay check, `--record none` for none; `--replay` needs p1's).

`--replay NAME` writes p1's view of the game as `NAME.orarep`, the same bytes the release
client's own recorder would have written minus the sync reports, so the real game can play
it: the fake clients' orders have no subject actor and are ignored, so the map sits idle
while the chat shows what the server said, the `!speed` replies and the server's own line
included. Copy it to the game's `Replays/ra/release-20250330/` folder; the map must be
installed on that machine. So the whole thing can run unattended:

```sh
dotnet out/NetHarness.dll --host example.org --port 1234 --scenario crewspec --players 60 --spectators 140 \
  --speed fastest --duration 1200 --warmup 2 --speedevery 30 --messages 1 --replay stress200
```

## Also in this directory

- `src/SchedulerTests.cs` + `tools/run-tests.sh` — the FrameScheduler / announcer unit
  tests as a standalone program, for machines without NUnit. The same assertions live in
  `OpenRA.Test/FrameSchedulerTest.cs` and run under `make tests`.
- `http-probe/HttpProbe.cs` + `tools/run-http-probe.sh` — does the server's HTTP code (the
  master-server ping, the player database, the map repository) recover after the far end went
  quiet? The probe stands in for the far end, accepts connections and says nothing, then
  behaves again, and counts the answers. It runs on the release's own .NET runtime, where the
  stock `OpenRA.Game.dll` never recovers (`WEDGED`, exit code 1) and v1.6 does within 15
  seconds: `tools/run-http-probe.sh <release usr/lib/openra> <OpenRA.Game.dll>`.
- `tools/build-game.sh` — compiles `OpenRA.Game.dll` with `csc` directly against the
  release's dependency DLLs and the .NET 6 reference assemblies, for a machine without
  NuGet access. Prefer `make` when you can.
- `tools/replaychat.py` — searches `.orarep` replays for chat about lag, slowness, the
  server, and the ZeroLag chat messages, so complaints can be matched against the log.
