using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;

namespace NetHarness
{
	sealed class PlayerSpec
	{
		public string Name;
		public LinkSpec Up = new();
		public LinkSpec Down = new();
		public CpuSpec Cpu = new();

		/// <summary>Seconds after measurement starts at which this player quits (closes its connection).</summary>
		public double LeaveAfterSec = double.NaN;

		/// <summary>Joins the lobby but never readies up, so the server kicks it at game start.</summary>
		public bool NeverReady;

		/// <summary>Sends one frame-stamped order packet from the lobby (a crafted client); must be dropped at once.</summary>
		public bool RogueInLobby;

		/// <summary>Joins as a spectator (no slot).</summary>
		public bool Spectator;

		/// <summary>From this net frame on, reports a wrong world hash (a diverged game).</summary>
		public int WrongHashFromFrame = int.MaxValue;

		/// <summary>Its sync packets reach the server this long after its orders.</summary>
		public double SyncDelayMs;

		/// <summary>Expected to be kicked during the game (by the vote script).</summary>
		public bool ExpectKick;
	}

	static class Scenarios
	{
		static PlayerSpec Good(string name) => new()
		{
			Name = name,
			Up = new LinkSpec { BaseMs = 15, JitterMs = 5 },
			Down = new LinkSpec { BaseMs = 15, JitterMs = 5 },
		};

		/// <summary>A client with nothing simulated in its path: for a server across a real network (--host), which supplies the delay itself.</summary>
		static PlayerSpec Direct(string name) => new()
		{
			Name = name,
			Up = new LinkSpec { BaseMs = 0, JitterMs = 0 },
			Down = new LinkSpec { BaseMs = 0, JitterMs = 0 },
		};

		/// <summary>Number of clients in the "crew" scenario (--players), and of spectators in "crewspec" (--spectators).</summary>
		public static int Players = 8;
		public static int Spectators = 4;

		public static readonly Dictionary<string, (string Description, Func<List<PlayerSpec>> Build)> All = new()
		{
			["clean"] = ("4 players, all ~30ms round trip", () => new() { Good("p1"), Good("p2"), Good("p3"), Good("p4") }),

			["crew"] = ("--players N (default 8) clients with fast PCs and nothing simulated in their paths: a real server across a real network (--host), measured as its players would experience it", () =>
				Enumerable.Range(1, Players).Select(i => Direct($"p{i}")).ToList()),

			["crewspec"] = ("the crew scenario with --spectators N (default 4) spectators added, to measure what a spectator costs the server", () =>
				Enumerable.Range(1, Players).Select(i => Direct($"p{i}"))
					.Concat(Enumerable.Range(1, Spectators).Select(i => { var s = Direct($"s{i}"); s.Spectator = true; return s; })).ToList()),

			["slowlink"] = ("p4 has a long but steady path: ~300ms round trip, +/-30ms jitter", () =>
			{
				var p4 = Good("p4");
				p4.Up = new LinkSpec { BaseMs = 150, JitterMs = 30 };
				p4.Down = new LinkSpec { BaseMs = 150, JitterMs = 30 };
				return new() { Good("p1"), Good("p2"), Good("p3"), p4 };
			}),

			["spikes"] = ("p4 on a lossy link: ~80ms round trip plus 300ms freezes about every 3s each way (TCP retransmits / Wi-Fi)", () =>
			{
				var p4 = Good("p4");
				p4.Up = new LinkSpec { BaseMs = 40, JitterMs = 10, SpikeRatePerSec = 0.33, SpikeMs = 300 };
				p4.Down = new LinkSpec { BaseMs = 40, JitterMs = 10, SpikeRatePerSec = 0.33, SpikeMs = 300 };
				return new() { Good("p1"), Good("p2"), Good("p3"), p4 };
			}),

			["hitch"] = ("p4's PC stalls for 400ms about every 5s (good network)", () =>
			{
				var p4 = Good("p4");
				p4.Cpu = new CpuSpec { TickMs = 2, HitchRatePerSec = 0.2, HitchMs = 400 };
				return new() { Good("p1"), Good("p2"), Good("p3"), p4 };
			}),

			["leave"] = ("p4 quits 20s into the game; a 5th client never readies and is kicked at start", () =>
			{
				var p4 = Good("p4");
				p4.LeaveAfterSec = 20;
				var lurker = Good("lurker");
				lurker.NeverReady = true;
				return new() { Good("p1"), Good("p2"), Good("p3"), p4, lurker };
			}),

			["rogue"] = ("a 5th client sends a frame-stamped order packet from the lobby, which crashes every release client that receives one; the server must drop it before the game starts and relay nothing", () =>
			{
				var rogue = Good("rogue");
				rogue.RogueInLobby = true;
				rogue.NeverReady = true;
				return new() { Good("p1"), Good("p2"), Good("p3"), Good("p4"), rogue };
			}),

			["lastplayer"] = ("a 3-player game with a spectator; p2 quits 10 s in and p3 15 s in, p1 and the spectator stay. The server (Server.LastPlayerTimeLimit=N, and --lastplayerlimit N here; default 20) must say the limit and the time left on schedule and end the game N minutes after p3 left, telling both why (run N*60+40 s)", () =>
			{
				var p1 = Good("p1");
				p1.ExpectKick = true;
				var p2 = Good("p2");
				p2.LeaveAfterSec = 10;
				var p3 = Good("p3");
				p3.LeaveAfterSec = 15;
				var watcher = Good("watcher");
				watcher.Spectator = true;
				watcher.ExpectKick = true;
				return new() { p1, p2, p3, watcher };
			}),

			["lastplayer2"] = ("as lastplayer, but p1 quits too, 30 s after p3: only the spectator is left, and the clock that started when p3 left must keep running and end the game for the spectator at the same moment", () =>
			{
				var p1 = Good("p1");
				p1.LeaveAfterSec = 45;
				var p2 = Good("p2");
				p2.LeaveAfterSec = 10;
				var p3 = Good("p3");
				p3.LeaveAfterSec = 15;
				var watcher = Good("watcher");
				watcher.Spectator = true;
				watcher.ExpectKick = true;
				return new() { p1, p2, p3, watcher };
			}),

			["lastplayer0"] = ("a 3-player game with a spectator in which only the spectator quits: three human players remain, so with Server.LastPlayerTimeLimit=1 nothing may be said and nobody disconnected (run 100 s)", () =>
			{
				var watcher = Good("watcher");
				watcher.Spectator = true;
				watcher.LeaveAfterSec = 10;
				return new() { Good("p1"), Good("p2"), Good("p3"), watcher };
			}),

			["desync"] = ("p4's game diverges at net frame 200 (it reports a wrong hash from then on); the server must drop p4 with a message before its hash reaches anyone, tell the other three, who play on in sync, and keep recording the replay", () =>
			{
				var p4 = Good("p4");
				p4.WrongHashFromFrame = 200;
				p4.ExpectKick = true;
				return new() { Good("p1"), Good("p2"), Good("p3"), p4 };
			}),

			["desync2"] = ("a two-player game where p2 diverges at net frame 200: no majority, so both get every hash and end their game as on a stock server, and both are named", () =>
			{
				var p2 = Good("p2");
				p2.WrongHashFromFrame = 200;
				return new() { Good("p1"), p2 };
			}),

			["desynclate"] = ("p4's hashes reach the server 15 s after its orders, so every frame is resolved without them (stale, 3 of 4); p4's game diverges at net frame 200, and its wrong hash, arriving after the frame was resolved, must still get it dropped alone (run 60s)", () =>
			{
				var p4 = Good("p4");
				p4.WrongHashFromFrame = 200;
				p4.ExpectKick = true;
				p4.SyncDelayMs = 15000;
				return new() { Good("p1"), Good("p2"), Good("p3"), p4 };
			}),

			["desyncburst"] = ("as desync, but p4's hashes reach the server in bursts (600 ms late, several frames per write), so when frame 200 is resolved its reports for the frames after it are already held: those must go with it, not be compared against the survivors'", () =>
			{
				var p4 = Good("p4");
				p4.WrongHashFromFrame = 200;
				p4.ExpectKick = true;
				p4.SyncDelayMs = 600;
				return new() { Good("p1"), Good("p2"), Good("p3"), p4 };
			}),

			["synclate"] = ("p4's hashes reach the server 15 s after its orders but agree: the frames are resolved without them (stale, 3 of 4) and p4's late reports must be relayed, not punished (run 60s)", () =>
			{
				var p4 = Good("p4");
				p4.SyncDelayMs = 15000;
				return new() { Good("p1"), Good("p2"), Good("p3"), p4 };
			}),

			["chaos"] = ("every player has a different problem: slow link, lossy link, CPU hitches, 600 APM", () =>
			{
				var p1 = Good("p1");
				var p2 = Good("p2");
				p2.Up = new LinkSpec { BaseMs = 120, JitterMs = 40 };
				p2.Down = new LinkSpec { BaseMs = 90, JitterMs = 40 };
				var p3 = Good("p3");
				p3.Up = new LinkSpec { BaseMs = 30, JitterMs = 20, SpikeRatePerSec = 0.25, SpikeMs = 250 };
				p3.Down = new LinkSpec { BaseMs = 30, JitterMs = 20, SpikeRatePerSec = 0.25, SpikeMs = 250 };
				var p4 = Good("p4");
				p4.Cpu = new CpuSpec { TickMs = 8, HitchRatePerSec = 0.3, HitchMs = 300 };
				return new() { p1, p2, p3, p4 };
			}),

			["dropout"] = ("p4's connection drops out completely for 1.5s about every 20s (both directions)", () =>
			{
				var p4 = Good("p4");
				p4.Up = new LinkSpec { BaseMs = 20, JitterMs = 5, SpikeRatePerSec = 0.05, SpikeMs = 1500 };
				p4.Down = new LinkSpec { BaseMs = 20, JitterMs = 5, SpikeRatePerSec = 0.05, SpikeMs = 1500 };
				return new() { Good("p1"), Good("p2"), Good("p3"), p4 };
			}),

			["downjitter"] = ("p4's download path is jittery: 60ms +/-120ms, upload clean", () =>
			{
				var p4 = Good("p4");
				p4.Down = new LinkSpec { BaseMs = 60, JitterMs = 120 };
				return new() { Good("p1"), Good("p2"), Good("p3"), p4 };
			}),

			["battles"] = ("p4's PC slows to ~80% speed for 15s out of every 30s (big battles), otherwise fine", () =>
			{
				var p4 = Good("p4");
				p4.Cpu = new CpuSpec { TickMs = 2, HeavyEverySec = 30, HeavyForSec = 15, HeavyTickMs = 50 };
				return new() { Good("p1"), Good("p2"), Good("p3"), p4 };
			}),

			["slowspec"] = ("4 players on good connections, plus a spectator whose PC only manages ~70% speed", () =>
			{
				var spec = Good("spec");
				spec.Spectator = true;
				spec.Cpu = new CpuSpec { TickMs = 57 };
				return new() { Good("p1"), Good("p2"), Good("p3"), Good("p4"), spec };
			}),

			["defeated"] = ("p4's PC only manages ~90% speed, and p4 is defeated early (run with --defeatbit 5 --defeatframe 40 on Hypothermia)", () =>
			{
				var p4 = Good("p4");
				p4.Cpu = new CpuSpec { TickMs = 44 };
				return new() { Good("p1"), Good("p2"), Good("p3"), p4 };
			}),

			["potato"] = ("p4's PC only manages ~55% speed for the whole game (the 'Sir Spunk' case)", () =>
			{
				var p4 = Good("p4");
				p4.Cpu = new CpuSpec { TickMs = 73 };
				return new() { Good("p1"), Good("p2"), Good("p3"), p4 };
			}),

			["outage"] = ("p4's connection goes completely dead for 6s about every 40s", () =>
			{
				var p4 = Good("p4");
				p4.Up = new LinkSpec { BaseMs = 20, JitterMs = 5, SpikeRatePerSec = 0.025, SpikeMs = 6000 };
				p4.Down = new LinkSpec { BaseMs = 20, JitterMs = 5, SpikeRatePerSec = 0.025, SpikeMs = 6000 };
				return new() { Good("p1"), Good("p2"), Good("p3"), p4 };
			}),

			["votekick"] = ("p4's PC only manages ~55% speed; once the game has been slowed, p1 asks !speed and p1-p3 vote !kickslow (run with --votekick 1 and Server.VoteKickSlowest=True)", () =>
			{
				var p4 = Good("p4");
				p4.Cpu = new CpuSpec { TickMs = 73 };
				p4.ExpectKick = true;
				return new() { Good("p1"), Good("p2"), Good("p3"), p4 };
			}),

			["slowcpu"] = ("p4's PC needs 44ms per 40ms tick (can only manage ~90% speed)", () =>
			{
				var p4 = Good("p4");
				p4.Cpu = new CpuSpec { TickMs = 44 };
				return new() { Good("p1"), Good("p2"), Good("p3"), p4 };
			}),

			// Scenarios built from patterns measured in real games (see NETCODE.md, "v1.1")
			["holetrain"] = ("the 'Condemner Meryph' case: p4 far away (~180ms RTT) on a link that drops out in bursts: 400ms holes (some 2-8x longer) about 1.5 times a second for 10s out of every 50s, a few in between, download side; capable PC", () =>
			{
				var p4 = Good("p4");
				p4.Up = new LinkSpec { BaseMs = 90, JitterMs = 10, SpikeRatePerSec = 0.03, SpikeMs = 400, SpikeDoublePct = 25 };
				p4.Down = new LinkSpec { BaseMs = 90, JitterMs = 10, SpikeRatePerSec = 0.05, SpikeMs = 400, SpikeDoublePct = 30, BurstEverySec = 50, BurstForSec = 10, BurstSpikeRatePerSec = 1.5 };
				p4.Cpu = new CpuSpec { TickMs = 12 };
				return new() { Good("p1"), Good("p2"), Good("p3"), p4 };
			}),

			["decline"] = ("the 'Ragnarok' case: p4's PC slides from ~110% to ~50% capacity over two minutes as the map fills up, then stays there (run 180s)", () =>
			{
				var p4 = Good("p4");
				p4.Cpu = new CpuSpec { Schedule = "0:36,20:44,140:80" };
				return new() { Good("p1"), Good("p2"), Good("p3"), p4 };
			}),

			["lossload"] = ("the 'BIG LOBBY' case: p4 loses a packet every ~8s all game (400ms holes, download side) and its PC drifts from 75% load to ~105% after two minutes (run 180s)", () =>
			{
				var p4 = Good("p4");
				p4.Up = new LinkSpec { BaseMs = 40, JitterMs = 10, SpikeRatePerSec = 0.05, SpikeMs = 400 };
				p4.Down = new LinkSpec { BaseMs = 40, JitterMs = 10, SpikeRatePerSec = 0.12, SpikeMs = 400, SpikeDoublePct = 15 };
				p4.Cpu = new CpuSpec { Schedule = "0:30,60:30,120:42" };
				return new() { Good("p1"), Good("p2"), Good("p3"), p4 };
			}),

			["outage8"] = ("the 'Hako' case: p4's connection is completely dead for 8s, 20s into the game, then fine", () =>
			{
				var p4 = Good("p4");
				p4.Up = new LinkSpec { BaseMs = 40, JitterMs = 10, DeadAtSec = 20, DeadForSec = 8 };
				p4.Down = new LinkSpec { BaseMs = 40, JitterMs = 10, DeadAtSec = 20, DeadForSec = 8 };
				p4.Cpu = new CpuSpec { TickMs = 12 };
				return new() { Good("p1"), Good("p2"), Good("p3"), p4 };
			}),

			["deadlink"] = ("a dead connection: p4's link dies 20s into the game and never comes back (the server drops p4 after its 60s timeout); the others must not be frozen for long (run 90s)", () =>
			{
				var p4 = Good("p4");
				p4.Up = new LinkSpec { BaseMs = 20, JitterMs = 5, DeadAtSec = 20, DeadForSec = 600 };
				p4.Down = new LinkSpec { BaseMs = 20, JitterMs = 5, DeadAtSec = 20, DeadForSec = 600 };
				p4.ExpectKick = true;
				return new() { Good("p1"), Good("p2"), Good("p3"), p4 };
			}),

			["plateau"] = ("a steadily slow PC: p4 manages ~66% for the whole game (60ms per 40ms tick); the game should settle there, not saw-tooth (run 180s)", () =>
			{
				var p4 = Good("p4");
				p4.Cpu = new CpuSpec { TickMs = 60 };
				return new() { Good("p1"), Good("p2"), Good("p3"), p4 };
			}),

			["floorreturn"] = ("p4's PC manages only ~40% for the first minute (below the 50% floor: left behind), then recovers fully and should catch back up (run 120s)", () =>
			{
				var p4 = Good("p4");
				p4.Cpu = new CpuSpec { Schedule = "0:100,60:100,62:10" };
				return new() { Good("p1"), Good("p2"), Good("p3"), p4 };
			}),

			// Scenarios from the first day of v1.1 (see NETCODE.md, "v1.2")
			["melo"] = ("the 14-player 'Melo' case: p4's PC is fine for a minute, slides to ~60% over 30s as a battle builds, stays there two minutes, recovers to ~85% and later to ~105% (run 420s)", () =>
			{
				var p4 = Good("p4");
				p4.Cpu = new CpuSpec { Schedule = "0:39,60:39,90:67,210:67,240:47,360:47,390:38" };
				return new() { Good("p1"), Good("p2"), Good("p3"), p4 };
			}),

			["offsethold"] = ("the 'super maq' case (1 Oct 2026): p4's PC manages ~70% for the first 60s, then is fine, but its lateness reads 600ms high (a round trip its ping does not show); the game must not stay held at 70% (run 240s)", () =>
			{
				var p4 = Good("p4");
				p4.Cpu = new CpuSpec { Schedule = "0:57,55:57,65:30", ReceiveDelayMs = 600 };
				return new() { Good("p1"), Good("p2"), Good("p3"), p4 };
			}),

			["wander"] = ("the 'K$' case: p4's PC wanders between ~66% and ~92% on a minute-and-a-half timescale for eight minutes (run 480s)", () =>
			{
				var p4 = Good("p4");
				p4.Cpu = new CpuSpec { Schedule = "0:47,60:52,120:60,210:46,270:44,330:56,420:50,480:60" };
				return new() { Good("p1"), Good("p2"), Good("p3"), p4 };
			}),

			["nextslowest"] = ("p4's PC manages ~60% and p3's ~80%; p4 leaves after two minutes, and the game must find p3's ceiling without leaving p3 seconds behind (run 240s)", () =>
			{
				var p3 = Good("p3");
				p3.Cpu = new CpuSpec { TickMs = 50 };
				var p4 = Good("p4");
				p4.Cpu = new CpuSpec { TickMs = 67 };
				p4.LeaveAfterSec = 120;
				return new() { Good("p1"), Good("p2"), p3, p4 };
			}),
		};
	}

	static class Program
	{
		static int Main(string[] args)
		{
			try
			{
				return Run(args);
			}
			catch (Exception e)
			{
				Console.Error.WriteLine($"harness error: {e.GetType().Name}: {e.Message}");
				Console.Error.WriteLine(e.StackTrace);
				return 3;
			}
		}

		static int Run(string[] args)
		{
			var opts = ParseArgs(args);
			var port = int.Parse(opts.GetValueOrDefault("port", "21234"));
			var scenarioName = opts.GetValueOrDefault("scenario", "clean");
			var duration = double.Parse(opts.GetValueOrDefault("duration", "60"), CultureInfo.InvariantCulture);
			var warmup = double.Parse(opts.GetValueOrDefault("warmup", "5"), CultureInfo.InvariantCulture);
			var seed = int.Parse(opts.GetValueOrDefault("seed", "1"));
			var label = opts.GetValueOrDefault("label", "server");
			var outPath = opts.GetValueOrDefault("out", null);
			var ordersPerSecond = double.Parse(opts.GetValueOrDefault("apm", "180"), CultureInfo.InvariantCulture) / 60.0;

			FakeClient.SkipReady = opts.GetValueOrDefault("crashtest", "0") == "1";
			FakeClient.GameSpeed = opts.GetValueOrDefault("speed", null);
			FakeClient.MapRaceUid = opts.GetValueOrDefault("maprace", null);
			FakeClient.LobbyHoldMs = long.Parse(opts.GetValueOrDefault("lobbyhold", "0"), CultureInfo.InvariantCulture);
			FakeClient.NoSync = opts.GetValueOrDefault("nosync", "0") == "1";
			FakeClient.AnyRole = opts.GetValueOrDefault("anyrole", opts.ContainsKey("host") ? "1" : "0") == "1";
			FakeClient.LobbyOnly = opts.GetValueOrDefault("lobbyonly", "0") == "1";
			FakeClient.DefeatBit = int.Parse(opts.GetValueOrDefault("defeatbit", "-1"));
			FakeClient.DefeatAtFrame = int.Parse(opts.GetValueOrDefault("defeatframe", int.MaxValue.ToString()));
			FakeClient.Password = opts.GetValueOrDefault("password", "");
			Scenarios.Players = int.Parse(opts.GetValueOrDefault("players", "8"));
			Scenarios.Spectators = int.Parse(opts.GetValueOrDefault("spectators", "4"));
			var (description, build) = Scenarios.All[scenarioName];
			var specs = build();
			FakeClient.ExpectDesync = specs.Any(s => s.WrongHashFromFrame != int.MaxValue);

			// --record all|first|none: which clients keep every packet they receive, for the replay check at the end
			// and for --replay. Every client records up to RecordAllUpTo clients; above that only p1 does, because a
			// hundred clients recording sixty players' orders and sync reports every frame is a million small
			// objects a second in one process, and the full garbage collections over that stall every client at once.
			var record = opts.GetValueOrDefault("record", specs.Count <= RecordAllUpTo ? "all" : "first");
			if (record != "all" && record != "first" && record != "none")
			{
				Console.Error.WriteLine($"--record {record}: expected all, first or none");
				return 2;
			}

			// The machine running the harness is watched for stalls of its own, so that a gap every client sees at
			// the same moment can be laid at the right door (see HostWatch)
			using var hostWatch = new HostWatch();

			// --host NAME-OR-IP: a server across a real network instead of one on this machine. The clients still go
			// through the local proxies, so a scenario's simulated path is added on top of the real one; the "crew"
			// scenario adds nothing.
			var host = opts.GetValueOrDefault("host", null);
			IPEndPoint server;
			try
			{
				server = new IPEndPoint(host == null ? IPAddress.Loopback : ResolveHost(host), port);
			}
			catch (Exception e) when (e is System.Net.Sockets.SocketException || e is ArgumentException)
			{
				Console.Error.WriteLine($"--host {host}: {e.Message}");
				return 2;
			}

			if (host != null)
				Console.WriteLine($"server: {host} -> {server}");

			var proxies = new List<DelayProxy>();
			var clients = new List<FakeClient>();
			for (var i = 0; i < specs.Count; i++)
			{
				var s = specs[i];
				var proxy = new DelayProxy(server, s.Up, s.Down, seed * 100 + i);
				proxies.Add(proxy);
				var c = new FakeClient(s.Name, s.Cpu, seed * 1000 + i, specs.Count(x => !x.NeverReady), ordersPerSecond) { NeverReady = s.NeverReady, RogueLobbyPacket = s.RogueInLobby, ExpectedTotalClients = specs.Count, Spectator = s.Spectator, ExpectKick = s.ExpectKick, WrongHashFromFrame = s.WrongHashFromFrame, SyncDelayMs = s.SyncDelayMs };
				c.Recording = record == "all" || (record == "first" && i == 0);
				c.Metrics.Link = $"up {s.Up} / down {s.Down}";
				clients.Add(c);
				c.Connect(new IPEndPoint(IPAddress.Loopback, proxy.Port));

				// Join in order so the first client becomes the lobby admin
				Thread.Sleep(400);
			}

			// --command TEXT: the first client (the admin) sends this lobby command ("option bounty False") once everyone
			// is in; --chat TEXT: it then says this in the lobby, before the game starts (with --messages 1 the server's
			// answer, if any, is listed under what that client saw)
			var lobbyCommand = opts.GetValueOrDefault("command", null);
			var lobbyChat = opts.GetValueOrDefault("chat", null);
			if (lobbyCommand != null || lobbyChat != null)
			{
				var joined = Clock.Now + 15000;
				while (Clock.Now < joined && !clients.All(c => c.LobbyInfo != null && c.LobbyInfo.Clients.Count(k => !k.IsBot) >= clients.Count))
					Thread.Sleep(50);
				Thread.Sleep(500);
				if (lobbyCommand != null)
				{
					clients[0].CommandsToSend.Enqueue(lobbyCommand);
					Thread.Sleep(1500);
				}

				if (lobbyChat != null)
				{
					clients[0].ChatToSend.Enqueue(lobbyChat);
					Thread.Sleep(1500);
				}
			}

			// --lobbyonly 1: that was the whole run; report what the lobby looked like and leave
			if (FakeClient.LobbyOnly)
			{
				Thread.Sleep(1000);
				var lobbyChecks = new List<string>();
				foreach (var c in clients)
					lobbyChecks.Add($"{c.Metrics.Name} saw: " + DescribeMessages(c.ServerMessages.Select(m => m.Text)));
				var lobbyOptions = clients[0].LobbyInfo?.GlobalSettings?.LobbyOptions;
				if (lobbyOptions != null)
					lobbyChecks.Add("lobby options: " + string.Join(", ", lobbyOptions.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}={kv.Value.Value}")));
				foreach (var c in clients)
					c.Stop();
				foreach (var line in lobbyChecks)
					Console.WriteLine(line);
				var lobbyOut = opts.GetValueOrDefault("out", null);
				if (lobbyOut != null)
					File.WriteAllText(lobbyOut, JsonSerializer.Serialize(new { Label = label, Scenario = scenarioName, LobbyOnly = true, ExtraChecks = lobbyChecks }));
				return 0;
			}

			// Wait for the game to start
			var lurkers = clients.Where(c => c.NeverReady).ToList();
			var all = clients;
			clients = clients.Where(c => !c.NeverReady).ToList();
			var deadline = Clock.Now + 30000;
			while (!clients.All(c => c.GameStarted) && Clock.Now < deadline && !clients.Any(c => c.Failed))
				Thread.Sleep(50);

			if (!clients.All(c => c.GameStarted))
			{
				Console.Error.WriteLine("Game failed to start: " + string.Join("; ", clients.Select(c => c.Metrics.Fatal ?? $"{c.Metrics.Name} started={c.GameStarted}")));
				return 2;
			}

			var start = clients.Max(c => c.GameStartTime);
			Clock.GameStart = start;
			var windowStart = start + warmup * 1000;
			var windowEnd = start + (warmup + duration) * 1000;
			var leavers = clients.Select((c, i) => (c, specs.Where(x => !x.NeverReady).ElementAt(i).LeaveAfterSec)).Where(x => !double.IsNaN(x.LeaveAfterSec)).ToList();
			var leftAt = new Dictionary<string, double>();
			// Scripted chat: once the server has announced a slowdown, p1 asks !speed, then p1, p2, p3 vote !kickslow
			var voteScript = opts.GetValueOrDefault("votekick", "0") == "1";
			var voteStage = 0;
			double nextVoteAction = 0;

			// --speedat 20,40: p1 (the admin) and p2 each ask !speed this many seconds into the measured window; the
			// replies show with --messages 1. For checking what the server says about itself (Server.ReportServerSpeed).
			var speedAt = new Queue<double>(opts.GetValueOrDefault("speedat", "").Split(',', StringSplitOptions.RemoveEmptyEntries)
				.Select(x => double.Parse(x, CultureInfo.InvariantCulture)).OrderBy(x => x));

			// --speedevery 30: the same, every 30 s of the measured window
			var speedEvery = double.Parse(opts.GetValueOrDefault("speedevery", "0"), CultureInfo.InvariantCulture);
			var nextSpeedEvery = speedEvery > 0 ? windowStart + speedEvery * 1000 : double.MaxValue;
			while (Clock.Now < windowEnd && !clients.Any(c => c.Failed))
			{
				foreach (var (c, leaveAfter) in leavers)
					if (!c.Closed && Clock.Now >= windowStart + leaveAfter * 1000)
					{
						leftAt[c.Metrics.Name] = Clock.Now;
						c.Stop();
					}

				while (speedAt.Count > 0 && Clock.Now >= windowStart + speedAt.Peek() * 1000)
				{
					speedAt.Dequeue();
					foreach (var c in clients.Take(2))
						c.ChatToSend.Enqueue("!speed");
				}

				if (Clock.Now >= nextSpeedEvery)
				{
					nextSpeedEvery += speedEvery * 1000;
					foreach (var c in clients.Take(2))
						c.ChatToSend.Enqueue("!speed");
				}

				if (voteScript && voteStage < 5)
				{
					if (voteStage == 0)
					{
						if (clients[0].ServerMessages.Any(m => m.Text.StartsWith("Slowing the game", StringComparison.Ordinal)))
						{
							voteStage = 1;
							nextVoteAction = Clock.Now + 2000;
						}
					}
					else if (Clock.Now >= nextVoteAction)
					{
						if (voteStage == 1)
					{
						clients[0].ChatToSend.Enqueue("is it just me or is this LAGGING?");
						clients[1].ChatToSend.Enqueue("yeah slow here too");
					}

					clients[voteStage == 1 ? 0 : voteStage - 2].ChatToSend.Enqueue(voteStage == 1 ? "!speed" : "!kickslow");
						voteStage++;
						nextVoteAction = Clock.Now + 2000;
					}
				}

				Thread.Sleep(100);
			}

			foreach (var c in all)
				c.Stop();

			var extraChecks = new List<string>();

			// --replay NAME: p1's view of the game as an OpenRA replay the real game can play, chat included
			if (opts.TryGetValue("replay", out var replayPath))
			{
				if (!clients[0].Recording)
					extraChecks.Add("replay not written: p1 kept no packets (--record none)");
				else try
				{
					var written = clients[0].WriteReplay(replayPath);
					extraChecks.Add(written != null ? $"replay written: {written} (p1's view; needs the map installed to play)" : "replay not written: p1 never saw the lobby");
				}
				catch (Exception e)
				{
					extraChecks.Add($"replay not written: {e.GetType().Name}: {e.Message}");
				}
			}
			foreach (var c in all)
				if (c.RoleNote != null)
					extraChecks.Add($"{c.Metrics.Name}: {c.RoleNote}");

			foreach (var l in lurkers)
				extraChecks.Add($"{l.Metrics.Name}: kicked={(l.Closed ? "yes" : "NO")}, got kick message before disconnect={(l.GotServerError ? "yes" : "NO")}");

			if (voteScript)
			{
				var kicked = clients.Where(c => c.ExpectKick).ToList();
				var voters = clients.Where(c => !c.ExpectKick).ToList();
				foreach (var k in kicked)
				{
					var minAfter = voters.Min(x => x.Metrics.FramesProcessed) - k.Metrics.FramesProcessed;
					extraChecks.Add($"{k.Metrics.Name}: kicked by vote={(k.Closed && k.GotServerError ? "yes" : "NO")} at frame {k.Metrics.FramesProcessed}; the others kept going for {minAfter} more frames");
					extraChecks.Add($"{k.Metrics.Name} saw: " + DescribeMessages(k.ServerMessages.Select(m => m.Text)));
				}

				foreach (var v in voters)
					extraChecks.Add($"{v.Metrics.Name} saw: " + DescribeMessages(v.ServerMessages.Select(m => m.Text)));

				if (voteStage < 5 || kicked.Any(k => !k.Closed || !k.GotServerError))
					extraChecks.Add("VOTE KICK FAIL: " + (voteStage < 5 ? $"script only reached stage {voteStage}" : "slowest player not kicked"));
			}

			foreach (var (c, _) in leavers)
			{
				var remaining = clients.Where(x => !leavers.Any(l => l.c == x)).ToList();
				var minAfter = remaining.Min(x => x.Metrics.FramesProcessed) - c.Metrics.FramesProcessed;
				extraChecks.Add($"after {c.Metrics.Name} left at frame {c.Metrics.FramesProcessed}, the others kept going for {minAfter} more frames");
			}

			for (var i = 0; i < all.Count; i++)
				all[i].Metrics.Link += " | injected: " + proxies[i].Injected;

			foreach (var p in proxies)
				p.Dispose();

			// Client-side replays must still play back correctly
			var replayFailures = 0;
			var recorded = clients.Where(c => c.Recording).ToList();
			foreach (var c in recorded)
			{
				var latency = c.WorldTimestep switch { 80 => 2, 50 => 3, 40 => 3, 35 => 4, 30 => 4, 20 => 6, _ => 3 };
				var (replayOk, replayDetail) = ReplayCheck.Check(c.Metrics, latency);
				if (!replayOk)
				{
					replayFailures++;
					extraChecks.Add($"{c.Metrics.Name}: REPLAY FAIL: {replayDetail}");
				}
				else if (c == clients[0])
					extraChecks.Add($"{c.Metrics.Name}: {replayDetail}" + (recorded.Count == clients.Count
						? " (all other clients' replays checked too)"
						: $" (p1's only: with {all.Count} clients the others did not keep their packets; --record all makes them)"));
			}

			if (recorded.Count == 0)
				extraChecks.Add("replays not checked (--record none)");

			var measuredEnd = Math.Min(windowEnd, Clock.Now);
			var result = Summarize(label, scenarioName, description, clients, windowStart, measuredEnd);
			if (replayFailures > 0)
				result.LockstepOk = false;

			// The longest gap any client saw, and when, next to what this machine was doing at the time
			var worstGap = result.Clients.Where(c => !double.IsNaN(c.MaxGapMs)).OrderByDescending(c => c.MaxGapMs).FirstOrDefault();
			if (worstGap != null && worstGap.MaxGapMs >= HostWatch.StallThresholdMs)
			{
				var sameMoment = result.Clients.Count(c => Math.Abs(c.MaxGapAtSec - worstGap.MaxGapAtSec) < 1 && c.MaxGapMs > worstGap.MaxGapMs * 0.8);
				extraChecks.Add(string.Format(CultureInfo.InvariantCulture, "longest gap: {0:F0} ms on {1}, {2:F1} s into the measured window; {3} of {4} clients had their longest gap at that moment",
					worstGap.MaxGapMs, worstGap.Name, worstGap.MaxGapAtSec, sameMoment, result.Clients.Count));
			}

			extraChecks.Add(hostWatch.Describe(windowStart, measuredEnd));

			// --messages 1: the system lines the first two clients received from the server (lobby and game; they are
			// the ones that talk to it: --chat, --command, --speedat, --speedevery), for checking what the server says
			// and does not say; --messages 2: every client's
			var messages = opts.GetValueOrDefault("messages", "0");
			if (messages == "1" || messages == "2")
			{
				foreach (var c in messages == "2" ? all : all.Take(2))
					extraChecks.Add($"{c.Metrics.Name} saw: " + DescribeMessages(c.ServerMessages.Select(m => m.Text)));

				// ...and the lobby options as the first client last saw them (what Server.LobbyOptions set)
				var options = all[0].LobbyInfo?.GlobalSettings?.LobbyOptions;
				if (options != null)
					extraChecks.Add("lobby options: " + string.Join(", ", options.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}={kv.Value.Value}")));
			}

			// A desync scenario. With a majority (3+ clients): the diverged client is dropped with a message and never sees
			// anyone disagree, the others never see a disagreeing hash, keep going, and get one line naming it. Without one
			// (2 clients): both see the disagreement and one line naming both, as on a stock server.
			if (FakeClient.ExpectDesync)
			{
				var diverged = specs.Where(x => x.WrongHashFromFrame != int.MaxValue).Select(x => x.Name).ToList();
				var bad = all.Where(c => diverged.Contains(c.Metrics.Name)).ToList();
				var good = all.Where(c => !diverged.Contains(c.Metrics.Name)).ToList();
				var lines = good.Select(c => c.ServerMessages.Select(m => m.Text).Where(t => t.Contains("out of sync", StringComparison.OrdinalIgnoreCase) && !t.StartsWith("error:", StringComparison.Ordinal)).ToList()).ToList();
				var first = lines.FirstOrDefault(l => l.Count > 0)?.FirstOrDefault() ?? "the server never said who";
				bool ok;
				string detail;
				if (all.Count >= 3)
				{
					var minAfter = good.Min(x => x.Metrics.FramesProcessed) - bad.Max(x => x.Metrics.FramesProcessed);
					var errors = bad.Select(b => b.ServerMessages.Select(m => m.Text).FirstOrDefault(t => t.StartsWith("error:", StringComparison.Ordinal)) ?? "no message").ToList();
					ok = bad.All(b => b.Closed && b.GotServerError)
						&& good.All(c => c.Metrics.Desyncs == 0)
						&& minAfter > 50
						&& lines.All(l => l.Count == 1 && diverged.All(d => l[0].Contains(d, StringComparison.Ordinal)) && l[0].Contains("continues", StringComparison.Ordinal));
					detail = $"{string.Join(", ", diverged)} dropped={(bad.All(b => b.Closed && b.GotServerError) ? "yes" : "NO")} told \"{string.Join("|", errors)}\"; "
						+ $"the others kept going for {minAfter} more frames and saw {string.Join("/", good.Select(c => c.Metrics.Desyncs))} disagreeing frames; "
						+ $"server lines per survivor: {string.Join("/", lines.Select(l => l.Count))}: \"{first}\"";
				}
				else
				{
					ok = all.All(c => c.Metrics.Desyncs > 0) && lines.All(l => l.Count == 1 && all.All(c => l[0].Contains(c.Metrics.Name, StringComparison.Ordinal)));
					detail = $"disagreeing frames seen: {string.Join("/", all.Select(c => c.Metrics.Desyncs))}; server lines per client: {string.Join("/", lines.Select(l => l.Count))}: \"{first}\"";
				}

				if (!ok)
					result.LockstepOk = false;
				extraChecks.Add((ok ? "DESYNC HANDLED: " : "DESYNC FAIL: ") + detail);
			}

			// The last-player limit (Server.LastPlayerTimeLimit=N on the server, --lastplayerlimit N here). The clock starts
			// when the second-to-last human player leaves (p3). Those who stay must get the scheduled lines at the right
			// moments and no others, keep receiving the game until the limit, and then be disconnected with the reason.
			if (scenarioName.StartsWith("lastplayer", StringComparison.Ordinal))
			{
				var limit = int.Parse(opts.GetValueOrDefault("lastplayerlimit", "20"), CultureInfo.InvariantCulture);
				bool IsLimitLine(string t) => t.Contains("left in this game.", StringComparison.Ordinal) || t.StartsWith("error:The server ended this game", StringComparison.Ordinal);
				var stayers = all.Where(c => c.ExpectKick).ToList();
				if (scenarioName == "lastplayer0")
				{
					var said = all.SelectMany(c => c.ServerMessages.Select(m => m.Text)).Where(IsLimitLine).ToList();
					var still = clients.Where(c => !c.Spectator).ToList();
					var ok = said.Count == 0 && still.All(c => !c.Closed || c.Metrics.Fatal == null) && still.All(c => !c.GotServerError);
					if (!ok)
						result.LockstepOk = false;
					extraChecks.Add((ok ? "LAST PLAYER LIMIT NOT APPLIED, as it should not be: " : "LAST PLAYER LIMIT FAIL: ")
						+ $"{still.Count} human players stayed after the spectator left; lines about the limit: {said.Count}; disconnected by the server: {still.Count(c => c.GotServerError)}");
				}
				else
				{
					var t0 = leftAt.GetValueOrDefault("p3", double.NaN);
					var players = scenarioName == "lastplayer2" ? "No players are" : "Only one player is";
					var plural = limit == 1 ? "1 minute" : limit + " minutes";

					// The schedule of LastPlayerLimit, restated: (seconds after the clock started, minutes said to remain)
					var lead = limit > 5 ? 5 : limit > 1 ? 1 : 0;
					var expected = new List<(int At, int Remaining)>();
					if (limit > 10)
						expected.Add((300, limit - 5));
					if (lead > 0)
						expected.Add(((limit - lead) * 60, lead));

					var ok = !double.IsNaN(t0);
					var details = new List<string>();
					foreach (var c in stayers)
					{
						var lines = c.ServerMessages.Where(m => IsLimitLine(m.Text)).Select(m => (At: (m.T - t0) / 1000, m.Text)).ToList();
						var notices = lines.Where(l => !l.Text.StartsWith("error:", StringComparison.Ordinal)).ToList();
						var end = lines.Where(l => l.Text.StartsWith("error:", StringComparison.Ordinal)).ToList();
						var noticesOk = notices.Count == expected.Count;
						for (var i = 0; noticesOk && i < expected.Count; i++)
						{
							var who = scenarioName == "lastplayer2" && expected[i].At < 30 ? "Only one player is" : players;
							var text = $"{who} left in this game. The server ends such a game after {plural}: " +
								(expected[i].Remaining == 1 ? "1 minute remains." : $"{expected[i].Remaining} minutes remain.");
							noticesOk = notices[i].Text == text && Math.Abs(notices[i].At - expected[i].At) < 3;
						}

						var reason = $"error:The server ended this game: it had {(scenarioName == "lastplayer2" ? "no players" : "one player")} left for {plural}, the limit on this server.";
						var endOk = end.Count == 1 && end[0].Text == reason && Math.Abs(end[0].At - limit * 60) < 3 && c.Closed && c.GotServerError;
						if (!noticesOk || !endOk)
							ok = false;
						details.Add($"{c.Metrics.Name}: " + string.Join("; ", lines.Select(l => string.Format(CultureInfo.InvariantCulture, "[{0}:{1:00}] {2}", (int)l.At / 60, (int)l.At % 60, l.Text)))
							+ (lines.Count == 0 ? "nothing said" : "") + $" (disconnected={(c.Closed && c.GotServerError ? "yes" : "NO")})");
					}

					// p1 must have gone on receiving the game for the whole of the limit (lastplayer), not been frozen out
					var p1 = all.First(c => c.Metrics.Name == "p1");
					if (scenarioName == "lastplayer" && p1.Metrics.FramesProcessed < (limit * 60 - 10) * 1000 / 120)
						ok = false;

					if (!ok)
						result.LockstepOk = false;
					extraChecks.Add((ok ? "LAST PLAYER LIMIT HELD" : "LAST PLAYER LIMIT FAIL") + $" (limit {plural}; times are from the moment p3 left; p1 processed {p1.Metrics.FramesProcessed} frames): " + string.Join(" | ", details));
				}
			}

			result.ExtraChecks = extraChecks;
			if (lurkers.Any(l => !l.Closed || !l.GotServerError))
				result.LockstepOk = false;
			if (extraChecks.Any(x => x.StartsWith("VOTE KICK FAIL", StringComparison.Ordinal)))
				result.LockstepOk = false;
			// A client that never ticked has NaN gaps; the JSON must still be written (and the table printed) so the failure is reported
			var json = JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true, NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals });
			if (outPath != null)
				File.WriteAllText(outPath, json);

			var dumpPath = opts.GetValueOrDefault("dump", null);
			if (dumpPath != null)
				File.WriteAllText(dumpPath, JsonSerializer.Serialize(clients.Select(c => new
				{
					c.Metrics.Name,
					Ticks = c.Metrics.TickWallTimes,
					Scales = c.Metrics.TickScales.Select(x => new[] { x.T, x.Scale }),
					Queue = c.Metrics.QueueSamples.Select(x => new[] { x.T, x.Queue }),
					Start = windowStart,
					End = windowEnd
				})));

			PrintSummary(result);
			return result.LockstepOk ? 0 : 1;
		}

		public sealed class ClientSummary
		{
			public string Name { get; set; }
			public string Link { get; set; }
			public string Cpu { get; set; }
			public double SpeedPct { get; set; }
			public int Freezes { get; set; }
			public double FreezesPerMin { get; set; }
			public double FrozenMsPerMin { get; set; }
			public double MaxGapMs { get; set; }
			/// <summary>When the longest gap began, in seconds into the measured window.</summary>
			public double MaxGapAtSec { get; set; }
			public double GapP99Ms { get; set; }
			public double OwnLatencyP50 { get; set; }
			public double OwnLatencyP95 { get; set; }
			public double RemoteLatencyP50 { get; set; }
			public double RemoteLatencyP95 { get; set; }
			public double MinTickScale { get; set; }
			public double MaxTickScale { get; set; }
			public double PctTimeScaled { get; set; }
			public double AvgQueue { get; set; }
			public int FramesProcessed { get; set; }
			public string Fatal { get; set; }
		}

		public sealed class RunSummary
		{
			public string Label { get; set; }
			public string Scenario { get; set; }
			public string Description { get; set; }
			public double WindowSeconds { get; set; }
			public bool LockstepOk { get; set; }
			public int ComparedFrames { get; set; }
			public string LockstepDetail { get; set; }
			public List<ClientSummary> Clients { get; set; }
			public List<string> ExtraChecks { get; set; } = new();
		}

		static double Pct(List<double> xs, double p)
		{
			if (xs.Count == 0)
				return double.NaN;

			var s = xs.OrderBy(x => x).ToList();
			var idx = Math.Clamp((int)Math.Ceiling(p / 100.0 * s.Count) - 1, 0, s.Count - 1);
			return s[idx];
		}

		static RunSummary Summarize(string label, string scenario, string description, List<FakeClient> clients, double t0, double t1)
		{
			const double FreezeThresholdMs = 100;
			var windowMs = t1 - t0;
			var summaries = new List<ClientSummary>();
			foreach (var c in clients)
			{
				var m = c.Metrics;
				var ticks = m.TickWallTimes.Where(t => t >= t0 && t <= t1).ToList();
				var gaps = ticks.Zip(ticks.Skip(1), (a, b) => b - a).ToList();
				var freezes = gaps.Where(g => g >= FreezeThresholdMs).ToList();
				var maxGapAt = gaps.Count > 0 ? (ticks[gaps.IndexOf(gaps.Max())] - t0) / 1000 : double.NaN;

				// Time-weighted share of the window where a non-1 tick scale was in force
				double scaled = 0, current = 1, last = t0;
				double minScale = 1, maxScale = 1;
				foreach (var (t, s) in m.TickScales)
				{
					if (t < t0)
					{
						current = s;
						continue;
					}

					if (t > t1)
						break;

					if (current != 1)
						scaled += t - last;

					last = t;
					current = s;
					minScale = Math.Min(minScale, s);
					maxScale = Math.Max(maxScale, s);
				}

				if (current != 1)
					scaled += t1 - last;

				summaries.Add(new ClientSummary
				{
					Name = m.Name,
					Link = m.Link,
					Cpu = m.Cpu,
					SpeedPct = ticks.Count * c.WorldTimestep / windowMs * 100,
					Freezes = freezes.Count,
					FreezesPerMin = freezes.Count / (windowMs / 60000),
					FrozenMsPerMin = freezes.Sum(g => g - c.WorldTimestep) / (windowMs / 60000),
					MaxGapMs = gaps.Count > 0 ? gaps.Max() : double.NaN,
					MaxGapAtSec = maxGapAt,
					GapP99Ms = Pct(gaps, 99),
					OwnLatencyP50 = Pct(m.OwnOrderLatency, 50),
					OwnLatencyP95 = Pct(m.OwnOrderLatency, 95),
					RemoteLatencyP50 = Pct(m.RemoteOrderLatency, 50),
					RemoteLatencyP95 = Pct(m.RemoteOrderLatency, 95),
					MinTickScale = minScale,
					MaxTickScale = maxScale,
					PctTimeScaled = scaled / windowMs * 100,
					AvgQueue = m.QueueSamples.Where(q => q.T >= t0 && q.T <= t1).Select(q => (double)q.Queue).DefaultIfEmpty(double.NaN).Average(),
					FramesProcessed = m.FramesProcessed,
					Fatal = m.Fatal
				});
			}

			// Lockstep check: every client must have produced the same order-stream hash for every frame they all processed
			var common = clients.Select(c => c.Metrics.SyncHashes.Keys.ToHashSet()).Aggregate((a, b) => { a.IntersectWith(b); return a; });
			var mismatches = common.Where(f => clients.Where(c => c.Metrics.SyncHashes.ContainsKey(f)).Select(c => c.Metrics.SyncHashes[f]).Distinct().Count() > 1).OrderBy(f => f).ToList();
			var fatals = clients.Where(c => c.Metrics.Fatal != null).Select(c => c.Metrics.Fatal).ToList();
			var ok = mismatches.Count == 0 && fatals.Count == 0 && common.Count > 0;
			var detail = ok ? $"all {clients.Count} clients agree on {common.Count} frames"
				: (fatals.Count > 0 ? string.Join("; ", fatals) + ". " : "") + (mismatches.Count > 0 ? $"{mismatches.Count} mismatched frames, first {mismatches[0]}" : "");

			return new RunSummary
			{
				Label = label,
				Scenario = scenario,
				Description = description,
				WindowSeconds = windowMs / 1000,
				LockstepOk = ok,
				ComparedFrames = common.Count,
				LockstepDetail = detail,
				Clients = summaries
			};
		}

		/// <summary>Up to this many clients, every client keeps its packets for the replay check (see --record).</summary>
		const int RecordAllUpTo = 16;

		/// <summary>
		/// The server's lines to one client, in order, with runs of the same line collapsed ("71x ...") and runs of the
		/// same line about different clients ("p3 has stopped responding...", "p9 has stopped responding...")
		/// collapsed with the names listed, so that a hundred-player game's notices do not bury the replies.
		/// </summary>
		static string DescribeMessages(IEnumerable<string> messages)
		{
			var parts = new List<string>();
			string runText = null, runNames = null;
			var runCount = 0;
			var names = new List<string>();
			void Flush()
			{
				if (runCount == 0)
					return;

				var text = runText.Replace("\n", "\\n");
				if (runCount == 1)
					parts.Add(runNames != null ? $"{runNames} {text}" : text);
				else if (runNames != null)
					parts.Add($"{runCount}x [{string.Join(" ", names)}] {text}");
				else
					parts.Add($"{runCount}x {text}");

				runCount = 0;
				names.Clear();
			}

			foreach (var m in messages)
			{
				// "p12 has stopped responding; ..." -> name "p12", text "has stopped responding; ..."
				string name = null;
				var text = m;
				var space = m.IndexOf(' ');
				if (space > 1 && space < 6 && (m[0] == 'p' || m[0] == 's') && m.Skip(1).Take(space - 1).All(char.IsDigit))
				{
					name = m[..space];
					text = m[(space + 1)..];
				}

				if (runCount > 0 && text == runText && (name == null) == (runNames == null))
				{
					runCount++;
					if (name != null)
						names.Add(name);

					continue;
				}

				Flush();
				runText = text;
				runNames = name;
				runCount = 1;
				if (name != null)
					names.Add(name);
			}

			Flush();
			return string.Join(" | ", parts);
		}

		static void PrintSummary(RunSummary r)
		{
			Console.WriteLine($"== {r.Label} / {r.Scenario}: {r.Description} ({r.WindowSeconds:F0}s measured)");
			Console.WriteLine($"   lockstep: {(r.LockstepOk ? "OK" : "FAIL")} - {r.LockstepDetail}");
			foreach (var x in r.ExtraChecks)
				Console.WriteLine($"   check: {x}");
			Console.WriteLine("   client  speed%  freezes/min  frozen-ms/min  max-gap  own-lat p50/p95  remote-lat p50/p95  scale[min,max] %scaled  queue");
			foreach (var c in r.Clients)
				Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
					"   {0,-6} {1,6:F1} {2,11:F1} {3,14:F0} {4,8:F0} {5,8:F0}/{6,-6:F0} {7,10:F0}/{8,-6:F0} [{9:F2},{10:F2}] {11,6:F0} {12,6:F1}",
					c.Name, c.SpeedPct, c.FreezesPerMin, c.FrozenMsPerMin, c.MaxGapMs, c.OwnLatencyP50, c.OwnLatencyP95,
					c.RemoteLatencyP50, c.RemoteLatencyP95, c.MinTickScale, c.MaxTickScale, c.PctTimeScaled, c.AvgQueue));
		}

		/// <summary>An IP address as given, or the first IPv4 address of a host name (IPv6 if it has no other).</summary>
		static IPAddress ResolveHost(string host)
		{
			if (IPAddress.TryParse(host, out var literal))
				return literal;

			var addresses = Dns.GetHostAddresses(host);
			if (addresses.Length == 0)
				throw new ArgumentException($"{host} does not resolve to an address");

			return addresses.FirstOrDefault(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork) ?? addresses[0];
		}

		static Dictionary<string, string> ParseArgs(string[] args)
		{
			var d = new Dictionary<string, string>();
			for (var i = 0; i < args.Length; i++)
			{
				if (args[i].StartsWith("--", StringComparison.Ordinal) && i + 1 < args.Length)
					d[args[i][2..]] = args[++i];
			}

			return d;
		}
	}
}
