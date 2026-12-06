# OpenRA server-side netcode improvements

This fork changes **only the dedicated server**, on top of OpenRA
**release-20250330**. Unmodified release clients connect and play as normal; the
network protocol is unchanged. The goal is that one player's slow or unreliable
connection no longer freezes everyone else.

All changes are in `OpenRA.Game/Server/` (plus one server setting and one test file).
They are a series of commits on top of the `release-20250330` tag, so they can be read
and reviewed one at a time.

## The problem

OpenRA is lockstep: every client simulates the whole game and may only advance a frame
once it has every player's orders for it. Orders are scheduled a fixed delay ahead
(~360ms at normal speed). If one player's orders arrive late, every other player waits,
so a single bad connection produces repeated game-wide freezes.

## What changed

**1. Relay orders immediately.** The stock per-connection thread only flushed its send
queue after a 100ms poll, so relayed orders (and recovery from every stall) could wait
up to 100ms. Sending now happens on its own thread as data is queued.

**2. Server-clock frame scheduling** (`FrameScheduler`). In multiplayer the server no
longer assigns each client's orders to `frame + OrderLatency`. It closes one frame per
net-frame period on its own clock, containing whatever each client has sent since the
last frame — nothing if a client's packet is late, or several merged if it is catching
up. Release clients accept this unchanged: frames still arrive in order with no gaps,
and the sender learns where its orders landed from the existing acknowledgement packet
(count 0 = empty frame, >1 = merged). Each client is kept a small, steady distance
behind using the existing per-client TickScale message; a client that falls behind runs
slightly faster to catch up.

**3. Slow computers.** If a player's *computer* can't keep up (long games with many
units), the server slows the whole game **smoothly** to their pace, instead of the stock
server's freeze-run-freeze stutter — but not below `Server.MinGameSpeed` (default 30):
a player who would need the game slower than that is left to fall behind on their own,
still relayed and never waited for, and is asked for turbo speed so that they catch back
up if their load drops. `0` removes the floor, which is what the stock server does: the
game follows the slowest computer however slow it is. `Server.MaxPlayerLag` (ms) lets a
slow player absorb that much lag alone before any shared slowdown starts; the default of
3 s covers temporary load such as big battles, at the cost of that player feeling their
own delay while they are behind. Only a computer's *smooth* shortfall can slow the game;
dropouts and freezes are handled per player (see v1.1 below). A player who is still
sending frames, however slowly, never pauses the game; a player who has stopped
responding does, for at most `Server.MaxWaitForStalledPlayer`.

**4. Spectators and defeated players never slow the game.** A spectator (no lobby slot),
or a player once they have been defeated, is kept in lockstep and relayed, but the game
never waits for them and is never slowed for them. If they can't keep up they fall behind
on their own (and are told to run flat out so they catch up if their machine recovers).

**5. Diagnostics in the server log.** When the game is slowed, the log names the player,
how fast their computer is managing and how far behind they are; lists players more than
0.5s behind every 10s; records waits; and writes a one-line per-player summary when each
player leaves, including what their computer was seen to manage (see *Measuring each
player's computer* below).

**6. Game chat.** Players are told when the game is slowed down and when it is back to
full speed — "Slowing the game to 78% so that the slowest computer can keep up." — at
most one message every 30 seconds, and only for changes of 10 points or more, so a long
game does not fill the chat. The player concerned is told privately, a couple of seconds
later so that the line stands on its own, flagged with their own name (">>> NAME, THIS IS
ABOUT YOU: the game is slowed to 78% because your computer is not keeping up (it is
managing about 80%). Settings > Display: untick "Enable VSync", tick "Limit framerate to
game tick rate"; close other programs."), and given the all-clear when the game is no
longer slowed for them; by default nobody else is told who it is. Anyone can type `!speed` to ask. Two options, both off by default:
`Server.NameSlowestPlayer` names the player in the public messages, and
`Server.VoteKickSlowest` lets players type `!kickslow` to vote to kick whoever the game
is currently slowed down for, without needing to know who it is (same majority, timeout
and cooldown rules as the normal vote kick). Commands start with `!` because the
client handles `/` commands itself and never sends them. (Sending chat and kicking are
things the stock server already does; no client change is needed for any of this.)

**7. `Server.Netcode` switch.** `dynamic` (default) uses the new scheduler; `classic`
falls back to the fixed-latency relay (still with the immediate-relay and pacing
improvements) for A/B testing or rollback without swapping binaries.

Singleplayer and saved games keep the original scheme.

## Trade-off

Each player's input delay now tracks **their own** connection, not the worst in the
game. Players on good connections get lower delay (~280ms vs ~400ms); a player on a bad
connection feels more of their own delay, and nobody else is affected. This is how most
modern lockstep relay servers behave, but it is a real behavioural change and should be
described to players.

## Measuring each player's computer

A lockstep client can never run ahead of the frames it has been sent, so while the game
is slowed to the slowest computer the others only show that they *can* keep up at that
speed — their headroom is invisible. What the server can and does measure:

- **The slowest player: an actual measurement.** They are running flat out and still
  falling behind, so their frame rate *is* their computer's capacity ("managing 56%").
- **Everyone else: a lower bound, from catch-ups.** Whenever a client works through a
  backlog — after a hitch, a network dropout, or a pause for someone else — it is told to
  run faster, and the rate it manages while it still has frames waiting is at least what
  its computer can do. Most players get a few of these per game for free. The client is
  only ever asked for up to ~143% of normal speed, so the bound is capped there.

Both appear in the per-player summary in the log: *"Their computer managed 52% while it
was slowing the game, and at least 60% at best."* A player whose line only says "at
least 143%" never limited anything. Measuring headroom actively would mean deliberately
holding frames back from a player to give them a backlog to burn through — a visible
hiccup — so it is not done; the passive bounds are enough to tell who is close to the
edge.

## Settings

| Setting | Default | Meaning |
|---|---|---|
| `Server.Netcode` | `dynamic` | `dynamic` = server-clock scheduler; `classic` = fixed-latency relay. |
| `Server.MaxPlayerLag` | `3000` | ms a slow-PC player may fall behind (lagging alone) before the whole game is slowed for them. |
| `Server.MinGameSpeed` | `30` | Never slow below this for a slow PC; a PC needing less lags alone and catches up at turbo speed if it recovers. `0` = no floor (follow the slowest PC, as stock does). `100` = never slow anyone. |
| `Server.MaxPlayerBuffer` | `1500` | Largest buffer (ms) built for a player whose connection drops out. `0` disables adaptive buffering. |
| `Server.MaxCatchUpSpeed` | `400` | Fastest speed (percent) a client far behind is asked to run at. |
| `Server.MaxWaitForStalledPlayer` | `3000` | Longest pause (ms) for a player who stops responding, then the game continues without them. `0` never pauses. |
| `Server.StartDelay` | `2000` | Wait (ms) after the last player has loaded before the first frame, so their graphics warm up like everyone else's did during the freeze (v1.3). `0` starts at once. |
| `Server.AnnounceGameSpeed` | `True` | Tell players in the chat when the game slows down and when it is back to full speed (rate-limited). The slow player is told privately. `!speed` always works; `!quiet` hides the messages for that player. |
| `Server.NameSlowestPlayer` | `False` | Name the player the game is slowed down for in the public chat messages and in `!speed` replies. |
| `Server.VoteKickSlowest` | `False` | Players can type `!kickslow` (or `kickslow`) to vote to kick whoever the game is currently slowed down for. Needs `EnableVoteKick` (stock, default on). |

## Compatibility

Works with unmodified release-20250330 clients. Invariants preserved: each sender's
frames arrive strictly consecutive (else the release client throws); acknowledgement
counts never exceed what the client has queued; disconnect markers land on the frame
after a client's last; recorded replays play back identically. Also fixes a latent
crash where starting a game with no valid clients terminated the server process.

## Limitations

- A player whose PC can't keep up still slows the game for everyone (smoothly, and the
  log says who), as in the stock game. `Server.MinGameSpeed` trades that for leaving the
  slow player behind, and `Server.VoteKickSlowest` lets the players decide.
- When the player the game is slowed down for is kicked, leaves or is defeated, the game
  returns to full speed at once and says so, so the effect is plain to see. (A slow
  computer that merely *recovers* is ramped back up gradually, since it may dip again.)
- A connection dead for more than a few seconds makes everyone wait for up to
  `Server.MaxWaitForStalledPlayer` (3 s); the "connection problems" dialog and the 60 s
  drop still come from the stock code, while the game goes on.
- A player on a spiky connection feels their own delay grow, up to `Server.MaxPlayerBuffer`,
  in exchange for a game that does not stop; holes longer than that still stop their game,
  and they catch up at turbo speed afterwards.

## v1.1: bad connections, and the sawtooth

What the first day of public games (v1.0 on seven servers, 35 games) showed, and what
changes because of it. The numbers come from the server logs and from the server-side
replays: a client's sync report for frame N is written into the replay the moment it
arrives, and frame closings are written when they happen, so the file order gives every
client's arrival pattern to one frame period (`netcode-tests/tools/arrival.py`).

### Findings

- **Two kinds of "can't keep up", and the server only knew one.** A computer that is too
  slow shows a *smooth* shortfall: its frame reports arrive at a steady cadence a little
  slower than the game. A bad connection shows *holes*: nothing for 0.3–1.4 s (a TCP
  retransmission timeout, doubling on repeated loss), then normal cadence again, or a
  burst of everything that was queued. v1.0 averaged both into one rate and reported it as
  "their computer is managing X%". In the worst game a player whose computer had measured
  136% was reported at 17% during a burst of dropouts, the game was slowed to 17% for four
  minutes, the other players kicked a spectator by mistake, and everyone left.
- **A stall is not a rate.** Three seconds of nothing followed by 136% averages to
  "managing 20%", and slowing the game to 20% helps nobody: the stalled player wasn't
  running anyway, and everyone else is now crawling.
- **The client cannot ride out a hole.** It keeps every frame only ~150 ms before it
  needs it, so any dropout longer than that stops its simulation, and afterwards it
  can only recover the lost time at 143%: freeze, then a stretch at "faster" speed, then
  normal, over and over. That is what a player on a lossy link experienced.
- **Recovery is additive** (1–3 points per second), which is fine from 80% but takes
  eight minutes from 17%.
- **The sawtooth.** A computer that can sustain 60% gets the game slowed to 60%, catches
  up, the recovery ramps the game back towards 100%, it falls behind again, and around
  it goes: 26 slowdowns and a dozen chat messages in one 28-minute game.
- **Dead connections froze everyone for up to 60 s** (four games), because the
  last-resort wait for a stopped player had no limit.
- Connection dropouts alone almost never mattered: the worst rate seen was 2.5% of the
  game, and players with capable computers absorbed that without anyone noticing. They
  matter when a computer is near 100% capacity (the small extra shortfall tips it over)
  and, above all, when the dropouts are misread as a slow computer.

### Changes

**Connection side.** A client's shortfall is attributed before anything acts on it:
gaps in its packet arrivals of more than 2.5 frame periods (and three times its own
cadence) are *holes*, everything else is *smooth*. Holes are further classified by what
follows them: the queued packets arrive in a burst (the upload path stalled; the
simulation didn't), or the client simply resumes (the download path or the whole
connection stalled, or its game froze). Those last two look identical from the server —
the release client answers pings on its game thread, so even those stop — but the buffer
tells them apart after the fact: a download dropout shorter than a client's buffer is
played through and leaves no hole, so a hole that the buffer should have covered can only
be a freeze. A freeze that shows a buffer to be pointless takes it away again.

1. *Adaptive per-player buffer.* Each client has its own target buffer instead of the
   fixed 150 ms. When download-side holes stop a client twice within two minutes (one
   hiccup costs nobody anything; in the first day's replays 37% of players had one hole,
   16% had two within two minutes), the time it lost is converted into buffer rather
   than caught up: its delay grows by the length of the hole, up to
   `Server.MaxPlayerBuffer` (default 1500 ms), and the next hole of that length no longer
   stops it at all, because it keeps playing from the buffer while the link is dead and
   the frames arrive in a burst afterwards. The buffer shrinks back gently (half-life two
   minutes) by running the client a few percent fast. Nobody else's delay changes; the
   server still forwards that player's orders the moment they arrive. Growing costs the
   player nothing extra (the stall had already happened); shrinking is imperceptible.
   The player is told once, privately, and can opt out or set it by hand: `!buffer off`,
   `!buffer auto`, `!buffer 1.5`.
2. *Stalls don't set the pace.* Only a client's *smooth* shortfall (its rate with the
   holes taken out) can slow the whole game, and that is the rate reported. A player who
   is fine between dropouts never slows the game; a hole longer than the buffer is theirs
   to absorb (the lag budget) and to catch up.
3. *Graduated catch-up.* How much faster a client is asked to run grows with how far
   behind it is: about 1 + 0.6 × (seconds behind), so 0.5 s behind is 1.3×, 1 s is 1.6×,
   and 5 s or more is the cap, `Server.MaxCatchUpSpeed` (default 400%). Small hitches stay
   gentle; a player far behind fast-forwards, which is right, because their orders are
   based on a world several seconds old whatever the speed. The formula also means a
   client closes at most its whole deficit per control interval, so it cannot overshoot
   into running dry. The real ceiling is the client's own cost per tick (it renders every
   tick), so asking for more than it can do is safe: it runs flat out.
4. *Bounded wait for a stopped player.* The last-resort wait now applies only to a
   player who was keeping up and then went silent, and lasts at most
   `Server.MaxWaitForStalledPlayer` (default 3000 ms); then the game continues without
   them, and if they return they catch up at turbo speed. The stock "connection problems"
   dialog and the 60 s drop are unchanged. (The pause only begins once the player has been
   silent for a few seconds and is beyond their lag budget, so an 8 s outage costs the
   others about three seconds, a 60 s one the same three seconds instead of sixty.)

**Compute side.**

5. *Probe and hold* (replaced by the creeping hold in v1.2, below). Speeding back up is a probe: once everyone is keeping up the speed
   is raised by half a point per second, doubling every ten seconds while it succeeds (up
   to four points per second). As soon as a player starts falling behind while the probe
   runs, it has failed: the speed goes straight back to where the probe started, without
   waiting for that player to use up their lag budget, and the next probe waits 30 s,
   doubling per failure up to two minutes. The first slowdown for a player is never held,
   since it may be a passing load. A computer at a hard ceiling is therefore found out
   within a few points of it and then tested once in a while, instead of being pushed ten
   points past it every twenty seconds.
6. *Fast recovery when the load passes.* The same accelerating probe gets a game that was
   slowed for a battle back to full speed in about half a minute once the battle is over
   (45% → 100% in ~35 s), where v1.0 crept up a point at a time and took eight minutes
   from 17%.
7. *A floor by default.* `Server.MinGameSpeed` defaults to 30. A player whose computer
   needs the game slower than that is left behind (like a spectator: relayed, never waited
   for) instead of dragging everyone to a crawl; they are asked for turbo speed the whole
   time, so if their load drops they can rejoin the present. The floor is deliberately
   low: on maps played with very large armies the slowest computer routinely sets a pace
   of 50–70% during the big battles and the players accept that as part of the map (a
   two-player game on "Grand massacre" ran at 48–82% for six minutes and finished happily;
   the only game seen below 30% was the 17% dropout case that attribution now prevents).
   Above the floor the decision belongs to the players: `!speed` says what is happening,
   and `!kickslow` (if the host enables it) lets them act on it. With fewer than three
   players the floor does not apply at all — there is no majority to protect, and leaving
   one of two players behind ends the game for both.

**Messages and log.**

8. Chat says which it is: "…so that X's connection can keep up" is never said, because a
   connection never slows the game; "Slowing the game to 60% so that the slowest computer
   can keep up" is only said for a smooth shortfall. The private hint tells the truth:
   "Your connection dropped out for 1.4 s; the server now buffers 1.5 s for you…" versus
   "…because your computer can't keep up…". Recoveries are announced only when the game is
   back to full speed; a player left behind by the floor, and a stopped player the game
   has continued without, are announced.
9. `!quiet` silences the speed messages for the player who types it; `-speed` is accepted
   as well as `!speed` (players guessed it).
10. The per-player summary line gains the connection verdict — "dropped out 30 times,
    12.4 s in total, longest 1.4 s; buffer reached 1.5 s" — and a recent capacity estimate
    ("at least 125% in the last five minutes") alongside the all-time best.

### New settings

| Setting | Default | Meaning |
|---|---|---|
| `Server.MaxPlayerBuffer` | `1500` | Largest buffer (ms) the server will build for a player whose connection drops out, at the cost of that player's own input delay. `0` disables adaptive buffering (fixed 150 ms for everyone, as in v1.0). |
| `Server.MaxCatchUpSpeed` | `400` | Fastest speed (percent of normal) a client far behind is asked to run at while catching up. |
| `Server.MaxWaitForStalledPlayer` | `3000` | Longest the game pauses (ms) for a player who was keeping up and has stopped responding, before continuing without them. `0` never pauses. |
| `Server.MinGameSpeed` | `30` (was `0`) | Floor for slowing the game for a slow computer; a player needing less is left behind. |

Everything else that changed is an internal constant derived from things the server
already measures: the hole threshold (2.5 frame periods and 3× the client's own cadence),
the burst window (20 ms), the buffer half-life (120 s), the catch-up formula
(1 + 0.6 × seconds behind), the probe rate (0.5 points/s, doubling every 10 s to 4) and
the hold (30 s, doubling to 120 s). They are listed at the top of `FrameScheduler.cs`
with their reasons.

### How the defaults were chosen, and how to tune

Each pattern seen in the real games is a harness scenario built from the measured
numbers — the hole train (bursts of 0.3–1.4 s download-side holes every minute, capable
computer), the smooth decline (88% to 32% over seven minutes), loss plus load (a 400 ms
hole three to eight times a minute all game, computer at ~100% late on), the 8 s outage,
the dead connection — each with a score: for the player with the bad connection, the
fraction of time their game is stalled, their input delay, and the slowdowns they caused;
for the slow computer, speed changes per minute and time under 50%; for everyone else,
nothing at all. A default is good when the table is green; the log after real games is
the check on the harness.

## v1.2: the creeping hold

### Findings

The first day of v1.1 on the two servers (58 games, 21.6 game-hours, 285 player-sessions,
with every server replay) confirmed the connection side and found the compute side paying
for its calm with speed:

- Bounded waits, buffers and attribution behaved as designed: ten waits, six of them the
  full 3 s and then on without the player (five of those players were gone for good; one
  came back 5 s later 8.5 s behind and caught up at turbo), 51 buffers built and 20 later
  undone by the freeze rule, no slowdown blamed on a connection. v1.0's day had a 56 s
  pause and several of 8–11 s. The floor never triggered (lowest speed 34%).
- 60% of the "dropouts" in the summaries were bursts: the packets were delayed and arrived
  together, the game never stopped. One player with a 0.4 s delay every four seconds was
  reported as "dropped out 208 times".
- The slowdown *rate* was the same as v1.0's (2.0 episodes per game-hour, 16 of 58 games),
  but an episode lasted 3.1 minutes instead of 1.8, and 58% of all game time lost was spent
  in the hold after a failed probe. The probe climbs at up to four points a second, so by
  the time a player "fails" they have kept up with every speed for 20–30 s; reverting to
  where the probe *started* threw that away, for up to two minutes. In a 14-player game the
  game sat at 54% for 14 minutes while the slowest player could manage 80%; the replay
  shows his PC at 92% in minute six, 60% by minute eight (a battle), and back near 80%
  whenever a probe got high enough to see it. Nine kick votes were started against him
  before one passed.
- The hold logic only applied to failures *during* a probe. Once a probe reached 100% a
  player whose ceiling was just below it caused a fresh slowdown every minute: 22 of the
  28 first slowdowns after "back to full speed" came within 60 s.
- When the slowest player was kicked the game jumped to 100% and six of the remaining
  thirteen fell behind at once; nobody had been tested above 54% for fifteen minutes.
- Kick votes lapsed 30 s after the last vote (the stock timer, meant for a dialog everyone
  answers at once), so in a big game they kept resetting: failures at 5, 6, 6 and 7 of the
  8 needed. Players also typed `!kicklag`, `!kicksllow` and `!kickslow name`, none of which
  counted.

### The control problem

A player's computer sustains some fraction of normal speed, c(t), which moves with the game
(one player went 92% → 60% → 80% within five minutes). The server picks one pace for
everyone. The catch is that c is *censored*: it can only be measured while the pace is
above it, when the player is behind and running flat out, because in lockstep a client can
never run ahead of the frames it has been sent. To find the ceiling you have to hit it,
and hitting it costs that player lag and, past their budget, everyone a speed change.
Probing too gently leaves the game slow after the load has passed; probing too fast
overshoots, because the loop needs a second to deliver the pace and about three to confirm
a trend, so at four points a second a failure lands 12–15 points above the ceiling. This
is TCP congestion control almost literally, and the two ideas that fixed TCP apply:
operate at the measured bottleneck rate (BBR), and grow slowly near the last known
ceiling, fast away from it (CUBIC).

`netcode-tests/tools/policysim.py` is a one-second model of the loop (capacity traces
shaped like the real players, holes, measurement jitter, the client's one-interval delay,
a replica of the v1.1 controller) with the alternatives as switches. Averaged over the
slow-player scenarios (a two-minute dip, a wandering ceiling, spikes, a steady ceiling,
two slow players), 30 seeds each:

| policy | game time lost | speed changes/h | slow player's mean lag | time > 1 s behind | worst lag |
|---|---|---|---|---|---|
| v1.0 | 21.5% | 99 | 1.6 s | 60% | 5.5 s |
| v1.1 | 27.2% | 63 | 0.64 s | 20% | 5.2 s |
| v1.1 with a measured revert | 24.2% | 65 | 0.80 s | 27% | 5.2 s |
| dithered hold (±5% modulation) | 23.1% | 61 | 0.42 s | 14% | 2.9 s |
| **creeping hold (v1.2)** | **23.5%** | **39** | **0.39 s** | **13%** | **3.0 s** |

v1.0 was the fastest for the majority because it never waited, and paid with a speed change
every 36 s and a slow player 1.6 s behind on average; its one real defect was blindness to
holes (on a good PC with a bad line it lost 11% of the game; every later policy loses 0%).
v1.1 bought calm at five points of speed and got a third of the calm it should have. The
creeping hold sits two points from v1.0's speed with 60% fewer changes than v1.0 (40% fewer
than v1.1) and a slow player behind a quarter as often. (The lost-time figures are for
scenarios where a slow player is present throughout; the floor is about 21%.)

### Changes

**Compute side.**

1. *Measured revert.* A failed probe goes back to the speed the failing player was measured
   managing while they fell behind (never below where the probe started), instead of to
   the probe's start.
2. *The creeping hold* replaces the timed holds (MinHold, MaxHold and hold doubling are
   gone). After any slowdown or revert the speed creeps up by 0.3 points a second while
   the player it was slowed for keeps up, and is pulled back by 5 points a second for every
   second they are behind beyond 100 ms, moving at most a point a second and never more
   than 6% below the measured ceiling. The creep is a continuous, imperceptible probe and
   the pull-back is its answer: a computer at a steady ceiling settles a point or two under
   it and nothing else happens (in the model, 5 speed changes an hour instead of 37).
   Once that player has shown no resistance for 15 s with the speed 3% above the measured
   ceiling (a measurement is a few percent off either way, and the creep settles that on
   its own), the ceiling has moved: the doubling probe from v1.1 starts. Being more than
   200 ms behind resets the count; between 100 and 200 ms, and around a connection hole,
   nothing counts either way, so the ordinary jitter of a client's lateness does not keep a
   hold going forever.
3. *Early slowdown.* A player is slowed down for when their projected lag over the next ten
   seconds exceeds the budget (and they are at least half a second behind and falling),
   not only once the whole 3 s is used up. In the model this is what brings the slow
   player's worst lag from 5 s to 3 s, for about one extra change an hour.
4. *Probe up when the slowest player leaves.* Nobody else has been tested above the current
   speed, so the game speeds back up from where it is, starting at two points a second and
   doubling, and whoever cannot keep up is found on the way. The chat says "Speeding the
   game back up." at once and "back to full speed" when it gets there.

**Votes, messages and log.**

5. A `!kickslow` vote stands for as long as the same player keeps the game slow (a brief
   return to full speed does not clear it; two minutes at full speed, or a slowdown for
   someone else, does). `!kicklag`, `!kickslowest` and `!ks` count, words after the command
   are ignored, and any other `!kick…` gets a one-line hint. Naming the slowest player
   (`Server.NameSlowestPlayer`) remains the host's choice; the players in that game asked
   for it.
6. Summaries tell packet delays from dropouts ("their packets were delayed 175 times…
   their game kept running" versus "dropped out 21 times"), only quote the best rate seen
   when it says something, stop counting lag once a player is defeated, and a freeze only
   reclassifies earlier dropouts of about the buffer's length (a 6.7 s dead connection is
   not a freeze).
7. "Everyone is waiting for X" is logged once a wait has lasted half a second, not for
   waits of 0.0 s.

No settings were added or changed. The constants (creep rate, gain, deadband, floor, free
time, probe rates, trigger horizon) are at the top of `FrameScheduler.cs` with their
reasons; the model in `policysim.py` is how to check a change to them (`--sweep` runs the
variants), and the harness scenarios `melo`, `wander` and `nextslowest` are the same
situations against the real client timing.

## v1.3: the hold reads frames, and a breath before the start

### Findings

v1.2's first two days (71 games across both servers, with every replay) did what the model
said: episodes of about a minute instead of three, probes within a minute of a slowdown,
reverts landing on the measured speed, the slow player held about a second behind instead
of three (median 1.1 s against 2.2 s; 9% of their lag reports over 2 s against 54%), and a
quarter as many other players reported behind during slowdowns. Two games showed the
hold's one blind spot:

- **A constant offset in the lateness measure held a game at 67% for 17 minutes.** EU 1235,
  1 Oct, five players: the slowest loader was slowed to 67% seven seconds into the game,
  while his first frames were still loading, and the game never came back up until he left.
  The replay shows him running a steady 3–5 net frames behind the frontier for all of those
  minutes — healthy players sit at 2 — a fixed 0.3–0.9 s that never grew. He was keeping up
  at 67%, and would have at 100%. The creeping hold read lateness *level*: anything over
  100 ms pulled the speed back, anything over 200 ms reset the probe timer, so a client
  with a constant offset (a round trip its ping understates, or a client that hands frames
  to its game a little late) was held at the measured speed indefinitely. v1.1 would have
  probed; its gate was "within 1.5 s". The model had no such offsets; with a 600 ms offset
  added (`offset*` scenarios in `policysim.py`) it reproduces the stuck hold exactly.
- **A volatile PC produced a probe every 85 s for half an hour.** EU 1234, 1 Oct, seven
  players: a PC that kept up with probes to 85–90% and fell behind at 60–70% a minute later
  was followed up and down 22 times. That is the design working on an input it cannot
  predict; a back-off after repeated failures would trade speed for consistency, and the
  decision was to live with it. Two players typed `kickslow` without the `!`.
- **The start.** The clock starts when the last client has loaded (as in stock); that client
  then pays its render warm-up (texture uploads, the map's vertex buffers) on live frames,
  while the players who waited did theirs during the freeze. Across 640 client-games 6% of
  clients fell 1.2 s or more behind in the first 30 s, almost always the slowest loader,
  and 8 of 129 logged games had a slowdown in the first 30 s.

### Changes

1. *The hold reads the backlog in frames.* Each control interval the scheduler notes how
   many frames it has closed beyond the last one each client reported; the fewest ever seen
   for a client is the frames in flight on its connection, and the backlog is what is above
   that. A constant in the lateness measure cannot reach it. The creep (0.3 points a second)
   runs while the backlog is at most 2 frames and not growing faster than 5% of the frames
   closed per second (or half a frame a second, since the lag is sampled to the frame);
   faster growth pulls the speed back by the deficit, and a backlog above 4 frames by 0.3
   points a second per frame, within the same ±1 point a second and 6% floor as before. The
   probe timer counts the same conditions and is reset by growth or a large backlog. A probe
   fails when the probed player's backlog reaches 3 frames having grown by 2 over the last
   three intervals (also offset-free). The lateness measure still decides *slowdowns* (the
   budget, the projected-lag trigger), where an offset only makes the server a little more
   cautious. In the model, with the offsets added, v1.2 was stuck for 263 s of a 20-minute
   `offsetdip` and 273 s of `offsethi` (speed lost 32% in both); v1.3 is stuck 25 s and loses
   12%, the same as the dip without an offset. On the scenarios without offsets the two are
   equal to the point on speed lost (dip 12%, wander 23%, spiky 24%, steady 25%, two slow
   31%) and on speed changes (36 against 38 an hour); v1.3 lets the slow player sit a little
   further behind (0.52 s against 0.39 s on average), because the lateness level was what the
   old rule drained and the backlog rule only drains above four frames. With four times the
   measurement noise the numbers do not move.
   The harness scenario `offsethold` (a client whose packets are handed to its game 600 ms
   late while its pings are answered at once) shows v1.2 holding 66% to the end and v1.3
   back at full speed 77 s after the slowdown.
2. *Start delay.* `Server.StartDelay` (default 2000 ms): the first frame closes that long
   after the last client's first packet, so the last loader renders the frozen map for a
   couple of seconds like everyone else did before the clock starts. It costs every start
   two seconds inside a freeze of usually five to ten; it removes the commonest start-of-game
   slowdown, which was the one at second seven.
3. *`kickslow` without the `!`* counts as the vote (as do `kick slow` and the aliases),
   and the line is still relayed as chat since that is how it was typed.
4. The private message to the player the game is slowed for now says what to try: turn off
   VSync and limit the frame rate in Settings > Display, and close other programs to free up
   the CPU. (On a 60 Hz screen, VSync alone costs a client that is over budget about 8 ms
   per tick, because the client renders a frame after every logic tick and the swap waits
   for the monitor.)

The lateness-level constants (CreepGain, CreepDeadband) are gone; the frame-backlog ones
(CreepBacklog, CreepPullBacklog, CreepDeficitDeadband, CreepGrowthFloor, CreepDeficitGain,
CreepLevelGain, ProbeFailureBacklog, ProbeFailureGrowth) are at the top of
`FrameScheduler.cs`. With a lag budget below the usual three seconds the backlog thresholds
shrink in proportion.

## v1.3.1: the private line

### Finding

On 1 Oct the author's own game (six players, game speed *faster*) was slowed to 67% for
him for five minutes on a PC with a GeForce 1080 Ti, and he did not notice the private
message: it arrived in the same instant as the public speed line, in the same "Battlefield
Control" colour, and he had learnt to ignore those. He noticed the input delay instead,
turned off VSync, ticked "Limit framerate to game tick rate", and the game came back.

The mechanism is the one the client benchmark predicted, sharpened by the game speed. At
*faster* a tick is 30 ms. With VSync on a 60 Hz monitor the frame hand-off after every tick
waits for the next refresh, so a tick that does not fit in one refresh period costs 33.3 ms
and one that spills past that costs 50: the ceiling is 90% and busy stretches read as
60–85%. The server measured 87, 84, 78 and 69% for him and the same ladder for the other
player it slowed for in that game. At normal speed 33.3 ms fits in the 40 ms budget and the
effect is invisible, which is why a strong PC only meets it at *faster* or *fastest*.

A server has no control over how a line looks: everything it sends is a system line in the
client's system colour, and the chat sound plays for every line already. It controls the
words and the timing.

### Changes

1. The private line opens with the player's own name in capitals, the one word that cuts
   through: `>>> ENFILADE, THIS IS ABOUT YOU: the game is slowed to 84% because your computer
   is not keeping up (it is managing about 87%).`
2. It is sent 2.5 s after the public line it belongs to, so it is a line of its own with its
   own sound instead of blending into the speed message everyone gets at the same moment.
3. When the game is no longer slowed for that player (back to full speed, or slowed for
   someone else) they get one private all-clear, `>>> ENFILADE: your computer is keeping up
   again.`, so a player who just changed a setting knows it worked.
4. The advice names the two checkboxes: `Settings > Display: untick "Enable VSync", tick
   "Limit framerate to game tick rate"; close other programs.` At game speeds *faster* and
   *fastest* (ticks under 34 ms, where two 60 Hz refresh periods no longer fit in one) it adds
   `At this game speed, VSync alone causes this on a 60 Hz monitor.`

There is deliberately no repetition while the slowdown lasts: one line when it starts, one
when it ends. (`GameSpeedAnnouncer.PrivateDelay`; the announcer's public rate limit does not
apply to the private lines, which are tied to a public line already sent.)

### Second finding: the floor flapped

Two of the author's servers ran `Server.MinGameSpeed=85` for six days (79 games, 31 h).
The floor did what it was for: time slowed fell from 13% to 5% and no game went below
80% with three or more players. But the log held 115 "too slow to keep up" lines in 14
games, and 90 of the 104 "has caught up" lines that followed came **one second** after
the "too slow" line, with the next "too slow" a median 7 s later; one player went round
that loop 22 times in a game. Two things were wrong:

- A player is slowed down for on a forecast (half a second behind and falling fast enough
  to pass the lag budget within ten seconds), and that same forecast marked them too slow
  — but the mark was cleared as soon as they were *inside* the budget, which they were
  from the start. So: marked, cleared a second later, counters reset, marked again three
  seconds after that. Every mark is a public line (rate-limited to one per 30 s) and a
  private one.
- The floor compared one interval's measurement of the computer with the floor, and one
  three-second reading wobbles by ten points around what the computer manages over a
  minute (73–91% for a computer at about 80%). Half the marks were for computers read at
  80–84%; two in three marked players were also slowed down *for* (to 86–88%) in the
  same game.

### Changes to the floor

5. A player left behind by the floor is paced again only after staying within half a
   second of their target for five intervals in a row — their computer is keeping up with
   the game again — not for merely being inside the lag budget.
6. A computer read a little under the floor (within ten points) gets the game at the floor
   first, and is left behind only once it is two lag budgets behind there; the game is
   never taken below the floor while it applies. A computer read well under the floor is
   left behind at once, as before. Once the player the game was held at the floor for is
   left behind, the game probes back up briskly, as after a kick.
7. "X's computer can't keep up even at 85%" is said once per player per game; the log
   still has every event.

In the simulated scenarios an 80% computer under an 85% floor is slowed to 85% for a
minute and a half, left behind once, and the game is back at 100% seven seconds later; a
computer wobbling between 76% and 100% (88% on average) is never left behind; a 60%
computer is left behind at once and the game never leaves 100%. Hosts running a floor
near what ordinary laptops manage (the 85 above sits in the thick of it: a laptop on
battery read 76% on the bench) should expect the players it leaves behind to really be
left behind now; the flapping had been nursing them along at 85–88% by accident.

## v1.5 (in progress): what the server costs

The first server outside the author's ran ZeroLag on a shared-core cloud VM, and its
12-player games ran at 61% speed in clumps while `!speed` reported full speed. The
harness, pointed at that server from a player's PC (`--host`, see `netcode-tests/README.md`),
found a hard ceiling: 5 and 8 clients clean, 10 at 81%, 12 at 61%, 30 at 27%, the shape of
a machine that can do about 8 clients' worth of ZeroLag server work per second.

Measured here with the same harness (server CPU, share of one core; the dedicated server
does not simulate anything, so this depends on the player count and almost nothing else):

| Clients | Stock | v1.4 | v1.5 |
| --- | --- | --- | --- |
| 8 | 7% | 13% | 7% |
| 12 | 10% | 23% | 11% |
| 30 | 26% | 63% | 26% |

v1.4 cost twice stock, and the excess was almost all in the per-connection send threads:
a frame close hands every client one packet per other client plus an ack, and every
client's sync report was relayed to every other client the moment it arrived, so the
server made N² socket writes per frame, each waking a thread. v1.5 holds each connection's
sends for the duration of a frame close and writes them as one buffer (`Connection.HoldSends`),
and relays sync reports with the next frame close instead of on arrival (they are only
compared once a client holds all of them; a report waits at most 100 ms if frames have
stopped closing). Nothing on the wire changes except the segmentation; the harness's
lockstep and replay checks, and the fault scenarios (leave, dead link, outage, dropout,
vote-kick, the 14-player melo case), behave as in v1.4.

Stock's own logging thread polls every millisecond and costs a dedicated server 2-3% of a
core doing nothing (`OpenRA.Game/Support/Log.cs`); making it block brings v1.5 under stock
(5% at 8 clients, 9% at 12). That change is outside `OpenRA.Game/Server/` and is kept as a
separate patch.

The quarter-core box above would go from about 8 ZeroLag players to about 20. It would
still be the wrong machine: ZeroLag keeps clients 150 ms behind the server, so a process
that is not scheduled on time stalls them where stock's 400 ms lead would hide it, and a
burstable VM that has spent its credit is exactly such a process.

## v1.6 (in progress): the server measures itself

Everything above measures the players. The shared-core server's games ran at 61% speed
with `!speed` saying full speed because nothing in the server looked at the server: when the
loop runs more than a period late, `TryCloseFrame` restarts the schedule from now and the
missed time is simply gone, so a starved host runs the game slower in real time without any
pacing having been decided, and nothing records it.

`ServerLoad` now watches three things per 10-second window: how late each frame closed
against the scheduler's own clock, how much scheduled time was lost to those restarts (the
server's own speed, the exact analogue of a client's), and how long incoming packets waited
in the event queue before the loop took them (the number that grows without bound when the
loop is saturated: 34 s in the 30-client run). A window below 95% speed, more than 50 ms
late on average or with packets waiting more than 100 ms is logged, at most once per 30 s,
and the end-of-game summary counts the bad windows. The pace log carries the three numbers
as columns. `Server.ReportServerSpeed` (`off` by default, `admins`, `on`) lets `!speed` add
"The server itself has been delivering frames at 87% of real time: its host is not keeping
up." for the lobby admin or for everyone; the verdict covers the last three windows, so a
brief good spell in a bad stretch does not hide it. Nobody is told unprompted: the log is
the owner's, and a server's players are not the ones who can act on it.

Tested by running the server under `cpulimit -l 5` with 12 harness clients: the clients
measured 85% speed, the server reported 87% in its log and to the admin, and 83.7% over
the game in its summary; untouched, it reports 100% and logs nothing, and costs nothing
measurable.

The first build (test1) had one false alarm: the scheduler's deliberate pause for a player
who has stopped responding (up to `Server.MaxWaitForStalledPlayer`, 3 s) closes no frames,
and the first close after it measured as that many milliseconds late. Four hours of the
user's logs had seven "Server not keeping up" lines, every one right after "Game resumed
after waiting 1.5s for X" or "Everyone waited 3.0s for X", and no real one. The pause is
the player's, so the close after it is now measured against now rather than against the
schedule it suspended; `WaitForAStoppedPlayerIsNotTheHostsFault` fails on test1 (max 3000 ms,
"not keeping up in 1 of 6 windows") and passes on test2 ("kept up throughout").

The same logs settled what a 100-client harness run from one PC (60 players, 40 spectators,
fastest, 21 minutes) had shown: every client at 95.9% with the same 18.4 s gap. The server's
side of it is "Everyone is waiting for p1, p3, ... (26 players)", a 3 s wait, "continues
without them", twice more for the rest, then everyone 18.6 s behind catching up at turbo:
all 100 clients went silent at once while the server kept closing frames. The server's
summary for the game: 99.1% delivered, the three "bad" windows being the false alarm above.
The stall was the harness process (every client kept every packet it received for the
replay check, close to a million small objects a second at that size; the harness now
records p1's only above 16 clients and watches its own machine for stalls).

### The lobby crash

A release client keeps one order queue per client, created when the game starts. In the
lobby there are none, and `OrderManager.ReceiveOrders` throws `InvalidDataException`
("Received packet from disconnected client") when a frame-stamped order packet arrives from
a client it has no queue for. The release server relays frame-stamped packets to everyone
without looking at the game state, and so did this one before a game starts (the scheduler
exists only from the start of a game, and before that the stock path runs). One packet
stamped for any frame, sent from a lobby, therefore crashes every client in it, with the
sender's client index in their exception logs. Legitimate clients never send one before the
start; a crafted client did the rounds of public servers in late November 2026, and the
server logs of two days show the mark it leaves: joins at twice the normal rate and one join
in six a rejoin of the same name within two minutes (one in twenty on other days), in waves.

From test3 the server refuses frame-stamped packets while `State != GameStarted`: the sender
gets the kick message, its address goes on the temporary ban list, the connection is dropped,
and nothing is relayed. The harness scenario `rogue` sends such a packet from a fifth client
once it is in the lobby; against test2 the other four die within two seconds with the exact
exception above, against test3 the rogue is dropped and they play on in lockstep.

The first evening of test3 on two instances showed the client that does this in practice: it
never completes a handshake — it connects, fires its 111-byte packet at once, and reconnects
four seconds later, 1,166 times in three and a half hours. The ban list only applied to
clients with a handshake, so from test4 the address is banned whether or not one happened,
and a banned address is turned away in `AcceptConnection`, before any packet is read from it.

### Desyncs: keep the replay, name the client, drop only them

Every client sends the server a hash of its world every net frame, and the server compares
each frame's hashes as they arrive. When two disagree the release server logs "Out of sync
detected at frame N, cancel replay recording", destroys the replay (it nulls the metadata and
closes the file), and then logs the same line again for every frame after it, hundreds of
lines for one event. Its own comment calls a server-side replay of a desynced game "extremely
useful"; it is the only record of what diverged. A month of this server's logs (3,160 games,
34 out of sync, about one in a hundred) could say when a game went out of sync and nothing
else: not which client, and no replay to find out from. The digests in `openra-grab` showed
zero desyncs for the same month, because the replays they read had all been destroyed. And
every client ends its own game the moment the odd hash reaches it, so one player's modified
or broken game ends everyone's.

The game does not need the hashes to advance; only the orders gate a frame. So from test6 the
dynamic netcode holds each frame's hashes until every connected client has reported that frame
(a client that leaves completes the frames it never reported; a frame nobody completes within
100 frames, 12 s, is resolved with what it has), and only then relays them, all in one write per
connection. Three outcomes:

- All agree, the normal case: relayed and recorded as before.
- A strict majority of the connected clients agrees: the others have diverged. Before anything
  is relayed they are told ("Your game went out of sync with the other 3 at 6:42 and was
  disconnected; they play on." in the connection-lost dialog) and dropped, their hashes for
  this and any later frame are thrown away, the majority's go out, the rest get one line
  ("ENR's game went out of sync with everyone else's at 6:42; ENR has been disconnected and the
  game continues."), and the log has one line with every hash and who reported it. The survivors
  never see a disagreeing hash; their game, and the server's replay, go on. A hash that arrives
  after its frame was resolved is compared with what was relayed: agree and it goes out late,
  disagree and that client is dropped alone, with the same messages.
- No majority (two clients, or a tie): nobody can say whose game is right. Everyone gets every
  hash and ends their game, as on the release server, but the replay is kept (it plays to that
  frame and pauses, as a client's own replay of a desynced game does), the log names the sides,
  and the players are told ("Out of sync at 9:24: Edward's and ENR's games disagree."). A stale
  frame with a disagreement and no majority is relayed to nobody; the next complete frame
  decides.

`openra-replay-digest` reports a kept replay's desync either way: from the hashes when they
disagree, and from the server's message when the diverged client was dropped and the hashes
in the file all agree. With `Server.Netcode=classic` the hashes are relayed as they arrive and
nothing can be dropped in time; there the first disagreement is logged once, naming the
clients, and the replay is kept.

Checked by the harness (`desync`: p4 reports a wrong hash from frame 200 and is dropped with
the message, p1–p3 see no disagreement and play on; `desync2`: two players, both told, both
end; `desynclate` and `synclate`: p4's hashes 15 s late, dropped alone when wrong and relayed
when right; `desyncburst`: p4's hashes arrive several frames per write, so its reports for the
frames after the bad one are already held and must go with it — the bug the first cut had),
and by three release clients under Xvfb on a 3-player map with one client patched to report a
wrong hash from frame 300: the patched one got the dialog at 0:36, the other two played on to
the end with no sync report written, the server's replay plays through in a release client,
and its digest says "c3 diverged and was dropped; the game went on".

### A game with one player left

A dedicated server opens its next lobby only when a started game has no connections left
(the host's loop: "No one is playing, shutting down..."). One person who leaves a finished
game open, at the score screen or away from the keyboard, keeps the server out of the list
for as long as their window stays open. Two months of replays from two boxes (26 Sep to
28 Nov, 5,123 games with two or more human players, times on the game clock) say how often.
Half of all games are over 15 seconds after the second-to-last human player leaves, and nine
in ten within 7 minutes. But 249 (4.9%) went on for more than 20 minutes, 218 of them with no
bots in the game either, so with nothing left to play. The longest held its server for 20
hours, and past their 20th minute those games add up to 273 hours: a ninth of all the time
the seven instances spent in games.

`Server.LastPlayerTimeLimit` (minutes, default 20, `0` for none, dedicated servers only) puts
a clock on that state. It starts when a human player's leaving brings the game down to one
human player, or to none with spectators still watching. Spectators and bots do not count: a
spectator never keeps a game alive, and a player who fights on against bots after an ally
left has the same 20 minutes. A game that began with one human player (eight in those two
months) is not timed until that player leaves.

Nothing is said at first, because most people are gone within the minute. Five minutes in,
whoever is still connected is told "Only one player is left in this game. The server ends such
a game after 20 minutes: 15 minutes remain.", and again when 5 minutes remain. At the limit
each of them gets the reason in the connection dialog ("The server ended this game: it had one
player left for 20 minutes, the limit on this server.") and is disconnected, which ends the
game the ordinary way: the replay is closed with its metadata and the next lobby opens. A
limit of 10 minutes or less has the one line, 5 minutes before the end (5 or less: one minute
before; 1: none). The clock is wall time, so pausing the game does not stop it. The log has a
line when the clock starts and one when it ends a game, and `!help` states the limit.

`LastPlayerLimit` is the clock and the wording, tested on its own (the schedule for seven
limits, a server held up past one or both lines, the spectators-only wording). The harness
scenarios run it through a real server: `lastplayer` (two of three players quit, one stays
with a spectator: both get the lines on time and the reason at the limit, and the server
starts its next instance), `lastplayer2` (the last player quits too: the clock keeps running
for the spectator alone, with the wording for no players), `lastplayer0` (only a spectator
quits: nothing may happen).

## Testing

`netcode-tests/` contains a harness of headless clients over simulated bad connections,
plus `OpenRA.Test/FrameSchedulerTest.cs` (run by `make tests`). Every scenario checks
lockstep across all clients and replay playback. See `netcode-tests/README.md`.

**These tests model the client's networking and timing, not real rendering or
simulation load.** Validate with real games before relying on it.

## Status

Unofficial and experimental. Not affiliated with the OpenRA project. GPLv3, like OpenRA.
