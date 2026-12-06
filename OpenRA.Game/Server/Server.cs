#region Copyright & License Information
/*
 * Copyright (c) The OpenRA Developers and Contributors
 * This file is part of OpenRA, which is free software. It is made
 * available to you under the terms of the GNU General Public License
 * as published by the Free Software Foundation, either version 3 of
 * the License, or (at your option) any later version. For more
 * information, see COPYING.
 */
#endregion

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using OpenRA;
using OpenRA.FileFormats;
using OpenRA.Network;
using OpenRA.Primitives;
using OpenRA.Support;
using OpenRA.Traits;

namespace OpenRA.Server
{
	public enum ServerState
	{
		WaitingPlayers = 1,
		GameStarted = 2,
		ShuttingDown = 3
	}

	public enum ServerType
	{
		Local = 0,
		Skirmish = 1,
		Multiplayer = 2,
		Dedicated = 3
	}

	public sealed class Server
	{
		[FluentReference]
		const string CustomRules = "notification-custom-rules";

		[FluentReference]
		const string BotsDisabled = "notification-map-bots-disabled";

		[FluentReference]
		const string TwoHumansRequired = "notification-two-humans-required";

		[FluentReference]
		const string ErrorGameStarted = "notification-error-game-started";

		[FluentReference]
		const string RequiresPassword = "notification-requires-password";

		[FluentReference]
		const string IncorrectPassword = "notification-incorrect-password";

		[FluentReference]
		const string IncompatibleMod = "notification-incompatible-mod";

		[FluentReference]
		const string IncompatibleVersion = "notification-incompatible-version";

		[FluentReference]
		const string IncompatibleProtocol = "notification-incompatible-protocol";

		[FluentReference]
		const string Banned = "notification-you-were-banned";

		[FluentReference]
		const string TempBanned = "notification-you-were-temp-banned";

		[FluentReference]
		const string Full = "notification-game-full";

		[FluentReference("player")]
		const string Joined = "notification-joined";

		[FluentReference]
		const string RequiresAuthentication = "notification-requires-authentication";

		[FluentReference]
		const string NoPermission = "notification-no-permission-to-join";

		[FluentReference("command")]
		const string UnknownServerCommand = "notification-unknown-server-command";

		[FluentReference("player")]
		const string LobbyDisconnected = "notification-lobby-disconnected";

		[FluentReference("player")]
		const string PlayerDisconnected = "notification-player-disconnected";

		[FluentReference("player", "team")]
		const string PlayerTeamDisconnected = "notification-team-player-disconnected";

		[FluentReference("player")]
		const string ObserverDisconnected = "notification-observer-disconnected";

		[FluentReference("player")]
		const string NewAdmin = "notification-new-admin";

		[FluentReference]
		const string YouWereKicked = "notification-you-were-kicked";

		[FluentReference]
		const string GameStarted = "notification-game-started";

		public readonly MersenneTwister Random = new();
		public readonly ServerType Type;
		public bool IsMultiplayer => Type == ServerType.Dedicated || Type == ServerType.Multiplayer;

		public readonly List<Connection> Conns = new();

		public Session LobbyInfo;
		public ServerSettings Settings;
		public ModData ModData;
		public List<string> TempBans = new();

		// Managed by LobbyCommands
		public MapPreview Map;
		public readonly MapStatusCache MapStatusCache;
		public GameSave GameSave;
		public HashSet<string> MapPool;

		// Default to the next frame for ServerType.Local - MP servers take the value from the selected GameSpeed.
		public int OrderLatency = 1;

		readonly int randomSeed;
		readonly List<TcpListener> listeners = new();
		readonly TypeDictionary serverTraits = new();
		readonly PlayerDatabase playerDatabase;

		OrderBuffer orderBuffer;

		// Multiplayer games: the server decides which frame each client's orders are applied on (see FrameScheduler)
		FrameScheduler frameScheduler;

		GameSpeedAnnouncer speedAnnouncer;
		readonly HashSet<int> quietPlayers = new();

		// Players who asked to be told of every speed change (!speed on) or not to be (!speed off), overriding
		// Server.AnnounceSpeedChanges for themselves
		readonly HashSet<int> speedChangesOn = new();
		readonly HashSet<int> speedChangesOff = new();

		// The speed floor by number of players (Server.MinGameSpeedByPlayers), and the lobby admin's override for the
		// next game (!minspeed), if any
		readonly (int Players, int Percent)[] floorTable;
		int? lobbyMinSpeed;
		SlowestPlayerVote slowestPlayerVote;

		// The clock on a game that is down to one human player (Server.LastPlayerTimeLimit); null when there is no limit
		LastPlayerLimit lastPlayerLimit;

		volatile ServerState internalState = ServerState.WaitingPlayers;

		// Each event carries the time it was queued, so the loop can tell how long it waited (ServerLoad)
		readonly BlockingCollection<(long Queued, IServerEvent Event)> events = new();

		ReplayRecorder recorder;
		GameInformation gameInfo;
		readonly List<GameInformation.Player> worldPlayers = new();
		readonly Stopwatch pingUpdated = Stopwatch.StartNew();

		public readonly VoteKickTracker VoteKickTracker;
		readonly PlayerMessageTracker playerMessageTracker;

		public ServerState State
		{
			get => internalState;
			set => internalState = value;
		}

		public static void SyncClientToPlayerReference(Session.Client c, PlayerReference pr)
		{
			if (pr == null)
				return;

			if (pr.LockFaction)
				c.Faction = pr.Faction;
			if (pr.LockSpawn)
				c.SpawnPoint = pr.Spawn;
			if (pr.LockTeam)
				c.Team = pr.Team;
			if (pr.LockHandicap)
				c.Handicap = pr.Handicap;

			c.Color = pr.LockColor ? pr.Color : c.PreferredColor;
		}

		public void Shutdown()
		{
			State = ServerState.ShuttingDown;
		}

		public void EndGame()
		{
			foreach (var t in serverTraits.WithInterface<IEndGame>())
				t.GameEnded(this);

			recorder?.Dispose();
			recorder = null;
		}

		// Craft a fake handshake request/response because that's the
		// only way to expose the Version and OrdersProtocol.
		public void RecordFakeHandshake()
		{
			var request = new HandshakeRequest
			{
				Mod = ModData.Manifest.Id,
				Version = ModData.Manifest.Metadata.Version,
			};

			recorder.ReceiveFrame(0, 0, new Order("HandshakeRequest", null, false)
			{
				Type = OrderType.Handshake,
				IsImmediate = true,
				TargetString = request.Serialize(),
			}.Serialize());

			var response = new HandshakeResponse()
			{
				Mod = ModData.Manifest.Id,
				Version = ModData.Manifest.Metadata.Version,
				OrdersProtocol = ProtocolVersion.Orders,
				Client = new Session.Client(),
			};

			recorder.ReceiveFrame(0, 0, new Order("HandshakeResponse", null, false)
			{
				Type = OrderType.Handshake,
				IsImmediate = true,
				TargetString = response.Serialize(),
			}.Serialize());
		}

		void MapStatusChanged(string uid, Session.MapStatus status)
		{
			lock (LobbyInfo)
			{
				if (LobbyInfo.GlobalSettings.Map == uid)
					LobbyInfo.GlobalSettings.MapStatus = status;

				SyncLobbyInfo();
			}
		}

		public Server(List<IPEndPoint> endpoints, ServerSettings settings, ModData modData, ServerType type)
		{
			Log.AddChannel("server", "server.log", true);

			SocketException lastException = null;
			foreach (var endpoint in endpoints)
			{
				var listener = new TcpListener(endpoint);
				try
				{
					try
					{
						listener.Server.SetSocketOption(SocketOptionLevel.IPv6, SocketOptionName.IPv6Only, 1);
					}
					catch (Exception ex) when (ex is SocketException || ex is ArgumentException)
					{
						Log.Write("server", $"Failed to set socket option on {endpoint}: {ex.Message}");
					}

					listener.Start();
					listeners.Add(listener);

					new Thread(() =>
					{
						while (true)
						{
							if (State != ServerState.WaitingPlayers)
							{
								listener.Stop();
								return;
							}

							// Use a 1s timeout so we can stop listening once the game starts
							if (listener.Server.Poll(1000000, SelectMode.SelectRead))
							{
								try
								{
									events.Add((Game.RunTime, new ConnectionConnectEvent(listener.AcceptSocket())));
								}
								catch (Exception)
								{
									// Ignore the exception that may be generated if the connection
									// drops while we are trying to connect
								}
							}
						}
					})
					{ Name = $"Connection listener ({listener.LocalEndpoint})", IsBackground = true }.Start();
				}
				catch (SocketException ex)
				{
					lastException = ex;
					Log.Write("server", $"Failed to listen on {endpoint}: {ex.Message}");
				}
			}

			if (listeners.Count == 0)
				throw lastException;

			Type = type;
			Settings = settings;

			Settings.Name = Game.Settings.SanitizedServerName(Settings.Name);

			ModData = modData;

			playerDatabase = modData.Manifest.Get<PlayerDatabase>();

			randomSeed = (int)DateTime.Now.ToBinary();

			if (IsMultiplayer && settings.EnableGeoIP)
				GeoIP.Initialize();

			if (IsMultiplayer)
				Nat.TryForwardPort(Settings.ListenPort, Settings.ListenPort);

			foreach (var trait in modData.Manifest.ServerTraits)
				serverTraits.Add(modData.ObjectCreator.CreateObject<ServerTrait>(trait));

			serverTraits.TrimExcess();

			MapStatusCache = new MapStatusCache(modData, MapStatusChanged, type == ServerType.Dedicated && settings.EnableLintChecks);

			playerMessageTracker = new PlayerMessageTracker(this, DispatchOrdersToClient, SendFluentMessageTo);
			VoteKickTracker = new VoteKickTracker(this);

			LobbyInfo = new Session
			{
				GlobalSettings =
				{
					RandomSeed = randomSeed,
					ServerName = settings.Name,
					EnableSingleplayer = settings.EnableSingleplayer || Type != ServerType.Dedicated,
					EnableSyncReports = settings.EnableSyncReports,
					GameUid = Guid.NewGuid().ToString(),
					Dedicated = Type == ServerType.Dedicated
				}
			};

			floorTable = ZeroLag.ParseFloorTable(Settings.MinGameSpeedByPlayers);
			ResetLobbyOptions();

			if (Settings.RecordReplays && Type == ServerType.Dedicated)
			{
				recorder = new ReplayRecorder(() => Game.TimestampedFilename(extra: "-Server"));

				// We only need one handshake to initialize the replay.
				// Add it now, then ignore the redundant handshakes from each client
				RecordFakeHandshake();
			}

			new Thread(_ =>
			{
				// Note: at least one of these is required to set the initial LobbyInfo.Map and MapStatus
				foreach (var t in serverTraits.WithInterface<INotifyServerStart>())
					t.ServerStarted(this);

				Log.Write("server", $"Initial mod: {ModData.Manifest.Id}");
				Log.Write("server", $"Initial map: {LobbyInfo.GlobalSettings.Map}");
				Log.Write("server", $"ZeroLag {ZeroLag.Version} on {ModData.Manifest.Metadata.Version}: {ZeroLag.DescribeSettings(Settings)}");
				LogLobbyOptions();

				while (true)
				{
					if (State != ServerState.ShuttingDown)
					{
						var timeout = frameScheduler != null && State == ServerState.GameStarted
							? frameScheduler.MillisecondsUntilNextAction(Game.RunTime).Clamp(0, 1000) : 1000;

						if (events.TryTake(out var e, timeout))
						{
							if (frameScheduler != null && State == ServerState.GameStarted)
								frameScheduler.Load.NoteEventWait(Game.RunTime - e.Queued);

							e.Event.Invoke(this);
						}

						CloseDueFrames();

						if (frameScheduler != null && State == ServerState.GameStarted)
						{
							var notKeepingUp = frameScheduler.Load.Update(Game.RunTime);
							if (notKeepingUp != null)
								Log.Write("server", notKeepingUp);
						}

						// PERF: Dedicated servers need to drain the action queue to remove references blocking the GC from cleaning up disposed objects.
						if (Type == ServerType.Dedicated)
							Game.PerformDelayedActions();

						foreach (var t in serverTraits.WithInterface<ITick>())
							t.Tick(this);

						if (State == ServerState.GameStarted)
						{
							var tickScales = frameScheduler != null ? frameScheduler.GetTickScales(Game.RunTime) : orderBuffer.GetTickScales();
							var updated = false;
							foreach (var (playerIndex, scale) in tickScales)
							{
								updated = true;
								var frame = CreateTickScaleFrame(scale);
								var con = Conns.SingleOrDefault(c => c.PlayerIndex == playerIndex);

								if (con != null && con.Validated)
									DispatchFrameToClient(con, playerIndex, frame);
							}

							var continuedWithout = frameScheduler?.TakeContinuedWithout();
							if (continuedWithout != null && speedAnnouncer != null)
								foreach (var client in continuedWithout)
									speedAnnouncer.ContinuedWithout(client);

							// The scheduler only recalculates once per interval; announcements follow the same rhythm
							if (updated || continuedWithout != null)
								AnnounceGameSpeed();

							var notices = frameScheduler?.TakeNotices();
							if (notices != null)
								foreach (var (client, message) in notices)
									SendPrivateMessage(client, message);

							slowestPlayerVote?.Tick(Game.RunTime, frameScheduler?.SlowestPlayer?.Client);
							TickLastPlayerLimit();
						}
					}

					if (State == ServerState.ShuttingDown)
					{
						EndGame();
						if (IsMultiplayer)
							Nat.TryRemovePortForward();
						break;
					}
				}

				foreach (var t in serverTraits.WithInterface<INotifyServerShutdown>())
					t.ServerShutdown(this);

				// Make sure to immediately close connections after the server is shutdown, we don't want to keep clients waiting
				foreach (var c in Conns)
					c.Dispose();

				Conns.Clear();
			})
			{ IsBackground = true }.Start();
		}

		int nextPlayerIndex;
		public int ChooseFreePlayerIndex()
		{
			return nextPlayerIndex++;
		}

		internal void OnConnectionPacket(Connection conn, int frame, byte[] data)
		{
			events.Add((Game.RunTime, new ConnectionPacketEvent(conn, frame, data)));
		}

		internal void OnConnectionPing(Connection conn, int[] pingHistory, byte queueLength)
		{
			events.Add((Game.RunTime, new ConnectionPingEvent(conn, pingHistory, queueLength)));
		}

		internal void OnConnectionDisconnect(Connection conn)
		{
			events.Add((Game.RunTime, new ConnectionDisconnectEvent(conn)));
		}

		void AcceptConnection(Socket socket)
		{
			if (State != ServerState.WaitingPlayers)
				return;

			// An address on the temporary ban list is turned away here, before a single packet is read from it. The
			// handshake check below only sees clients that complete a handshake, and the client that crashes lobbies
			// (see ReceiveOrders) does not bother to: it reconnects every few seconds and fires its packet at once.
			if (socket.RemoteEndPoint is IPEndPoint remote && TempBans.Contains(remote.Address.ToString()))
			{
				Log.Write("server", $"Rejected connection from {remote}; temporarily banned.");
				try { socket.Close(); } catch { }
				return;
			}

			// Validate player identity by asking them to sign a random blob of data
			// which we can then verify against the player public key database
			var token = Convert.ToBase64String(OpenRA.Exts.MakeArray(256, _ => (byte)Random.Next()));

			var newConn = new Connection(this, socket, token);
			try
			{
				// Send handshake and client index.
				var ms = new MemoryStream(8);
				ms.Write(ProtocolVersion.Handshake);
				ms.Write(newConn.PlayerIndex);
				newConn.TrySendData(ms.ToArray());

				// Dispatch a handshake order
				var request = new HandshakeRequest
				{
					Mod = ModData.Manifest.Id,
					Version = ModData.Manifest.Metadata.Version,
					AuthToken = token
				};

				DispatchOrdersToClient(newConn, 0, 0, new Order("HandshakeRequest", null, false)
				{
					Type = OrderType.Handshake,
					IsImmediate = true,
					TargetString = request.Serialize()
				}.Serialize());
			}
			catch (Exception e)
			{
				Log.Write("server", $"Handshake for client {newConn.EndPoint} failed: {e}");
			}

			Conns.Add(newConn);
		}

		void ValidateClient(Connection newConn, string data, string name)
		{
			try
			{
				if (State == ServerState.GameStarted)
				{
					Log.Write("server", $"Rejected connection from {newConn.EndPoint}; game is already started.");

					SendOrderTo(newConn, "ServerError", ErrorGameStarted);
					DropClient(newConn);
					return;
				}

				var handshake = HandshakeResponse.Deserialize(data, name);

				if (!string.IsNullOrEmpty(Settings.Password) && handshake.Password != Settings.Password)
				{
					var message = string.IsNullOrEmpty(handshake.Password) ? RequiresPassword : IncorrectPassword;
					SendOrderTo(newConn, "AuthenticationError", message);
					DropClient(newConn);
					return;
				}

				var ipAddress = ((IPEndPoint)newConn.EndPoint).Address;
				var client = new Session.Client
				{
					Name = OpenRA.Settings.SanitizedPlayerName(handshake.Client.Name),
					IPAddress = ipAddress.ToString(),
					AnonymizedIPAddress = IsMultiplayer && Settings.ShareAnonymizedIPs ? Session.AnonymizeIP(ipAddress) : null,
					Location = GeoIP.LookupCountry(ipAddress),
					Index = newConn.PlayerIndex,
					PreferredColor = handshake.Client.PreferredColor,
					Color = handshake.Client.Color,
					Faction = "Random",
					SpawnPoint = 0,
					Team = 0,
					Handicap = 0,
					State = Session.ClientState.Invalid,
				};

				if (ModData.Manifest.Id != handshake.Mod)
				{
					Log.Write("server", $"Rejected connection from {newConn.EndPoint}; mods do not match.");

					SendOrderTo(newConn, "ServerError", IncompatibleMod);
					DropClient(newConn);
					return;
				}

				if (ModData.Manifest.Metadata.Version != handshake.Version)
				{
					Log.Write("server", $"Rejected connection from {newConn.EndPoint}; Not running the same version.");

					SendOrderTo(newConn, "ServerError", IncompatibleVersion);
					DropClient(newConn);
					return;
				}

				if (handshake.OrdersProtocol != ProtocolVersion.Orders)
				{
					Log.Write("server", $"Rejected connection from {newConn.EndPoint}; incompatible Orders protocol version {handshake.OrdersProtocol}.");

					SendOrderTo(newConn, "ServerError", IncompatibleProtocol);
					DropClient(newConn);
					return;
				}

				// Check if IP is banned
				var bans = Settings.Ban.Union(TempBans);
				if (bans.Contains(client.IPAddress))
				{
					Log.Write("server", $"Rejected connection from {newConn.EndPoint}; Banned.");
					var message = Settings.Ban.Contains(client.IPAddress) ? Banned : TempBanned;
					SendOrderTo(newConn, "ServerError", message);
					DropClient(newConn);
					return;
				}

				void CompleteConnection()
				{
					lock (LobbyInfo)
					{
						client.Slot = LobbyInfo.FirstEmptySlot();
						client.IsAdmin = !LobbyInfo.Clients.Any(c => c.IsAdmin);

						if (client.IsObserver && !LobbyInfo.GlobalSettings.AllowSpectators)
						{
							SendOrderTo(newConn, "ServerError", Full);
							DropClient(newConn);
							return;
						}

						if (client.Slot != null)
							SyncClientToPlayerReference(client, Map.Players.Players[client.Slot]);
						else
							client.Color = Color.White;

						// Promote connection to a valid client
						LobbyInfo.Clients.Add(client);
						newConn.Validated = true;

						// Disable chat UI to stop the client sending messages that we know we will reject
						if (!client.IsAdmin && Settings.FloodLimitJoinCooldown > 0)
							playerMessageTracker.DisableChatUI(newConn, Settings.FloodLimitJoinCooldown);

						Log.Write("server", $"Client {newConn.PlayerIndex}: Accepted connection from {newConn.EndPoint}.");

						if (client.Fingerprint != null)
							Log.Write("server", $"Client {newConn.PlayerIndex}: Player fingerprint is {client.Fingerprint}.");

						foreach (var t in serverTraits.WithInterface<IClientJoined>())
							t.ClientJoined(this, newConn);

						SyncLobbyInfo();

						Log.Write("server", $"{client.Name} ({newConn.EndPoint}) has joined the game.");

						SendFluentMessage(Joined, "player", client.Name);

						if (Type == ServerType.Dedicated)
						{
							var motdFile = Path.Combine(Platform.SupportDir, "motd.txt");
							if (!File.Exists(motdFile))
								File.WriteAllText(motdFile, "Welcome, have fun and good luck!");

							var motd = File.ReadAllText(motdFile);
							if (!string.IsNullOrEmpty(motd))
								SendOrderTo(newConn, "Message", motd);
						}

						// Players should know that the rules of lag have changed on this server: one line, !help has the rest
						if (Settings.ZeroLagNotice && !string.Equals(Settings.Netcode, "classic", StringComparison.OrdinalIgnoreCase))
						{
							SendOrderTo(newConn, "Message", "server: type !help for special server info and commands.");
						}

						// ...and what the speed floor is, before they play
						if (Settings.AnnounceGameSpeed && IsMultiplayer && UsesDynamicNetcode)
							SendOrderTo(newConn, "Message", MinSpeedNotice(MapPlayerSlots));

						if ((LobbyInfo.GlobalSettings.MapStatus & Session.MapStatus.UnsafeCustomRules) != 0)
							SendFluentMessageTo(newConn, CustomRules);

						if (!LobbyInfo.GlobalSettings.EnableSingleplayer)
							SendFluentMessageTo(newConn, TwoHumansRequired);
						else if (Map.Players.Players.Where(p => p.Value.Playable).All(p => !p.Value.AllowBots))
							SendFluentMessageTo(newConn, BotsDisabled);
					}
				}

				if (!IsMultiplayer)
				{
					// Local servers can only be joined by the local client, so we can trust their identity without validation
					client.Fingerprint = handshake.Fingerprint;
					CompleteConnection();
				}
				else if (!string.IsNullOrEmpty(handshake.Fingerprint) && !string.IsNullOrEmpty(handshake.AuthSignature))
				{
					Task.Run(async () =>
					{
						PlayerProfile profile = null;

						try
						{
							var httpClient = HttpClientFactory.Create();
							var url = playerDatabase.Profile + handshake.Fingerprint;
							var httpResponseMessage = await httpClient.GetAsync(url);
							var result = await httpResponseMessage.Content.ReadAsStreamAsync();

							var yaml = MiniYaml.FromStream(result, url).First();
							if (yaml.Key == "Player")
							{
								profile = FieldLoader.Load<PlayerProfile>(yaml.Value);

								var publicKey = Encoding.ASCII.GetString(Convert.FromBase64String(profile.PublicKey));
								var parameters = CryptoUtil.DecodePEMPublicKey(publicKey);
								if (!profile.KeyRevoked && CryptoUtil.VerifySignature(parameters, newConn.AuthToken, handshake.AuthSignature))
								{
									client.Fingerprint = handshake.Fingerprint;
									Log.Write("server", $"{newConn.EndPoint} authenticated as {profile.ProfileName} (UID {profile.ProfileID})");
								}
								else if (profile.KeyRevoked)
								{
									profile = null;
									Log.Write("server", $"{newConn.EndPoint} failed to authenticate as {handshake.Fingerprint} (key revoked)");
								}
								else
								{
									profile = null;
									Log.Write("server", $"{newConn.EndPoint} failed to authenticate as {handshake.Fingerprint} (signature verification failed)");
								}
							}
							else
								Log.Write("server", $"{newConn.EndPoint} failed to authenticate as {handshake.Fingerprint} (invalid server response: `{yaml.Key}` is not `Player`)");
						}
						catch (Exception ex)
						{
							Log.Write("server", $"{newConn.EndPoint} failed to authenticate as {handshake.Fingerprint} (exception occurred)");
							Log.Write("server", ex.ToString());
						}

						events.Add((Game.RunTime, new CallbackEvent(() =>
						{
							var notAuthenticated = Type == ServerType.Dedicated && profile == null && (Settings.RequireAuthentication || Settings.ProfileIDWhitelist.Length > 0);
							var blacklisted = Type == ServerType.Dedicated && profile != null && Settings.ProfileIDBlacklist.Contains(profile.ProfileID);
							var notWhitelisted = Type == ServerType.Dedicated && Settings.ProfileIDWhitelist.Length > 0 &&
								(profile == null || !Settings.ProfileIDWhitelist.Contains(profile.ProfileID));

							if (notAuthenticated)
							{
								Log.Write("server", $"Rejected connection from {newConn.EndPoint}; Not authenticated.");
								SendOrderTo(newConn, "ServerError", RequiresAuthentication);
								DropClient(newConn);
							}
							else if (blacklisted || notWhitelisted)
							{
								if (blacklisted)
									Log.Write("server", $"Rejected connection from {newConn.EndPoint}; In server blacklist.");
								else
									Log.Write("server", $"Rejected connection from {newConn.EndPoint}; Not in server whitelist.");

								SendOrderTo(newConn, "ServerError", NoPermission);
								DropClient(newConn);
							}
							else
								CompleteConnection();
						})));
					});
				}
				else
				{
					if (Type == ServerType.Dedicated && (Settings.RequireAuthentication || Settings.ProfileIDWhitelist.Length > 0))
					{
						Log.Write("server", $"Rejected connection from {newConn.EndPoint}; Not authenticated.");
						SendOrderTo(newConn, "ServerError", RequiresAuthentication);
						DropClient(newConn);
					}
					else
						CompleteConnection();
				}
			}
			catch (Exception ex)
			{
				Log.Write("server", $"Dropping connection {newConn.EndPoint} because an error occurred:");
				Log.Write("server", ex.ToString());
				DropClient(newConn);
			}
		}

		static byte[] CreateFrame(int client, int frame, byte[] data)
		{
			var ms = new MemoryStream(data.Length + 12);
			ms.Write(data.Length + 4);
			ms.Write(client);
			ms.Write(frame);
			ms.Write(data);
			return ms.GetBuffer();
		}

		static byte[] CreateAckFrame(int frame, byte count)
		{
			var ms = new MemoryStream(14);
			ms.Write(6);
			ms.Write(0);
			ms.Write(frame);
			ms.WriteByte((byte)OrderType.Ack);
			ms.WriteByte(count);
			return ms.GetBuffer();
		}

		static byte[] CreateTickScaleFrame(float scale)
		{
			var ms = new MemoryStream(17);
			ms.Write(9);
			ms.Write(0);
			ms.Write(0);
			ms.WriteByte((byte)OrderType.TickScale);
			ms.Write(scale);
			return ms.GetBuffer();
		}

		void DispatchOrdersToClient(Connection c, int client, int frame, byte[] data)
		{
			DispatchFrameToClient(c, client, CreateFrame(client, frame, data));
		}

		void DispatchFrameToClient(Connection c, int client, byte[] frameData)
		{
			if (!c.TrySendData(frameData))
			{
				DropClient(c);
				Log.Write("server", $"Dropping client {client.ToString(CultureInfo.InvariantCulture)} because dispatching orders failed!");
			}
		}

		bool AnyUndefinedWinStates()
		{
			var lastTeam = -1;
			var remainingPlayers = gameInfo.Players.Where(p => p.Outcome == WinState.Undefined);
			foreach (var player in remainingPlayers)
			{
				if (lastTeam >= 0 && (player.Team != lastTeam || player.Team == 0))
					return true;

				lastTeam = player.Team;
			}

			return false;
		}

		void SetPlayerDefeat(int playerIndex)
		{
			var defeatedPlayer = worldPlayers[playerIndex];
			if (defeatedPlayer == null || defeatedPlayer.Outcome != WinState.Undefined)
				return;

			defeatedPlayer.Outcome = WinState.Lost;
			defeatedPlayer.OutcomeTimestampUtc = DateTime.UtcNow;

			// A defeated player is still in lockstep, but nobody should have to wait for them any more
			if (frameScheduler?.SlowestPlayer?.Client == defeatedPlayer.ClientIndex)
				speedAnnouncer?.SlowestPlayerGone();

			frameScheduler?.SetDefeated(defeatedPlayer.ClientIndex);

			// Set remaining players as winners if only one side remains
			if (!AnyUndefinedWinStates())
			{
				var now = DateTime.UtcNow;
				var remainingPlayers = gameInfo.Players.Where(p => p.Outcome == WinState.Undefined);
				foreach (var winner in remainingPlayers)
				{
					winner.Outcome = WinState.Won;
					winner.OutcomeTimestampUtc = now;
				}
			}
		}

		// Every client sends a hash of its world every net frame. The stock server compares them as they arrive, and on
		// the first disagreement logs a line (and one for every frame after it), destroys the replay, and leaves every
		// client to end its own game when the odd hash reaches it. The replay is the one record of what diverged, and
		// one client's modified game need not end everyone else's.
		//
		// With the dynamic netcode the hashes are not needed for the game to advance (only orders are), so they are held
		// per frame until every connected client has reported the frame, or the frame is stale. Then: all agree, relay
		// and record them; a strict majority agrees, drop the others before the majority's hashes go out (their game has
		// diverged; the rest play on); no majority (two clients, or a tie), relay everything, which ends the game for
		// everyone as before, with the replay kept. One log line per event, and the players are told.
		sealed class SyncFrame
		{
			public readonly List<(int Client, byte[] Packet)> Reports = new();

			/// <summary>The packet the frame was resolved to, for reports that arrive after that; null until then.</summary>
			public byte[] Agreed;
			public bool Resolved;
		}

		readonly Dictionary<int, SyncFrame> syncFrames = new();
		int newestSyncFrame = -1;

		/// <summary>
		/// A frame nobody has completed in this many frames (12 s) is resolved with the reports it has: a strict majority of
		/// the connected clients decides it, otherwise it is relayed to nobody, and the next complete frame will tell.
		/// </summary>
		const int StaleSyncFrames = 100;

		/// <summary>Set once a desync could not be resolved (no majority): the game has ended for everyone, nothing further is compared.</summary>
		bool syncGivenUp;

		void HoldSyncReport(int client, int frame, byte[] packet)
		{
			if (frame > newestSyncFrame)
				newestSyncFrame = frame;

			if (syncGivenUp)
				return;

			if (!syncFrames.TryGetValue(frame, out var sf))
				syncFrames.Add(frame, sf = new SyncFrame());

			if (sf.Resolved)
			{
				// A late report, after the frame was resolved and its hashes relayed: agree and it goes out too,
				// disagree and this client is on its own against a frame everyone else has already compared
				if (sf.Agreed == null)
					return;

				if (sf.Agreed.AsSpan().SequenceEqual(packet))
				{
					RelaySyncReport(client, frame, packet);
					recorder?.ReceiveFrame(client, frame, packet);
				}
				else
					Quarantine(frame, new List<int> { client }, packet, sf.Agreed, Conns.Count(c => c.Validated) - 1);

				return;
			}

			sf.Reports.Add((client, packet));
			if (sf.Reports.Select(r => r.Client).Distinct().Count() >= Conns.Count(c => c.Validated))
				ResolveSyncFrame(frame, sf, "complete");
		}

		/// <summary>Called at every frame close: resolves the held frames that are complete (a client left) or stale.</summary>
		void ResolveSyncFrames()
		{
			if (syncFrames.Count == 0 || syncGivenUp)
				return;

			var connected = Conns.Count(c => c.Validated);
			foreach (var (frame, sf) in syncFrames.ToList())
			{
				if (sf.Resolved || syncGivenUp)
					continue;

				if (sf.Reports.Select(r => r.Client).Distinct().Count() >= connected)
					ResolveSyncFrame(frame, sf, "complete");
				else if (newestSyncFrame - frame >= StaleSyncFrames)
					ResolveSyncFrame(frame, sf, "stale");
			}
		}

		void ResolveSyncFrame(int frame, SyncFrame sf, string why)
		{
			// A frame's reports go to every connection at once: one write each
			var held = Conns.ToList();
			foreach (var c in held)
				c.HoldSends();

			try
			{
				ResolveSyncFrameInner(frame, sf, why);
			}
			finally
			{
				foreach (var c in held)
					c.ReleaseSends();
			}
		}

		void ResolveSyncFrameInner(int frame, SyncFrame sf, string why)
		{
			sf.Resolved = true;

			// Only the clients still in the game have a say: one that left, or was dropped for an earlier frame, may
			// have reported this one before it went
			var connectedClients = Conns.Where(c => c.Validated).Select(c => c.PlayerIndex).ToHashSet();
			var connected = connectedClients.Count;
			sf.Reports.RemoveAll(r => !connectedClients.Contains(r.Client));
			if (sf.Reports.Count == 0)
				return;

			var groups = sf.Reports
				.GroupBy(r => SyncHashText(r.Packet))
				.Select(g => (Packet: g.First().Packet, Clients: g.Select(r => r.Client).Distinct().OrderBy(c => c).ToList()))
				.OrderByDescending(g => g.Clients.Count)
				.ThenBy(g => g.Clients[0])
				.ToList();

			if (groups.Count == 1)
			{
				// The normal case: everyone agrees (or, stale, everyone who reported does and they are a majority)
				if (why == "stale" && groups[0].Clients.Count * 2 <= connected)
					return;

				sf.Agreed = groups[0].Packet;
				ApplyDefeatState(frame, sf.Agreed);
				foreach (var (client, packet) in sf.Reports)
				{
					RelaySyncReport(client, frame, packet);
					recorder?.ReceiveFrame(client, frame, packet);
				}

				return;
			}

			var described = groups.Select(g => $"hash {SyncHashText(g.Packet)} from {g.Clients.Select(ClientName).JoinWith(", ")}").JoinWith("; ");
			if (groups[0].Clients.Count * 2 > connected)
			{
				// A strict majority of the connected clients: the rest have diverged from the game and leave it
				var odd = groups.Skip(1).SelectMany(g => g.Clients).ToList();
				Log.Write("server", $"Out of sync at frame {frame} ({GameTime(frame)}, {why}): {described}. " +
					$"Dropped {odd.Select(ClientName).JoinWith(", ")}; the game continues for the other {groups[0].Clients.Count}.");
				Quarantine(frame, odd, null, groups[0].Packet, groups[0].Clients.Count);

				sf.Agreed = groups[0].Packet;
				ApplyDefeatState(frame, sf.Agreed);
				foreach (var (client, packet) in sf.Reports)
				{
					if (!odd.Contains(client))
					{
						RelaySyncReport(client, frame, packet);
						recorder?.ReceiveFrame(client, frame, packet);
					}
				}

				return;
			}

			if (why == "stale")
			{
				// Disagreement, and not enough reports to say who is right: relay nothing for this frame; the next
				// complete one decides, or the game ends when the silent clients are gone and the rest disagree
				Log.Write("server", $"Out of sync at frame {frame} ({GameTime(frame)}, {why}): {described}. " +
					$"Only {sf.Reports.Count} of {connected} clients reported it; waiting for a frame that decides.");
				return;
			}

			// Two clients, or a tie: nobody can say whose game is right. As the stock server: everyone gets every hash and
			// ends their game, but the replay is kept (it plays to this frame and pauses), and the players are told who.
			syncGivenUp = true;
			Log.Write("server", $"Out of sync at frame {frame} ({GameTime(frame)}): {described}. " +
				"No majority, so nobody can say whose game is right: everyone has been told and the game ends. The replay is kept.");
			ApplyDefeatState(frame, groups[0].Packet);
			foreach (var (client, packet) in sf.Reports)
			{
				RelaySyncReport(client, frame, packet);
				recorder?.ReceiveFrame(client, frame, packet);
			}

			var sides = groups.Select(g => g.Clients.Select(ClientName).ToList()).ToList();
			SendMessage(sides.All(side => side.Count == 1)
				? $"Out of sync at {GameTime(frame)}: {sides.Select(side => side[0] + "'s").JoinWith(" and ")} games disagree."
				: $"Out of sync at {GameTime(frame)}: the games of {sides.Select(side => side.JoinWith(" and ")).JoinWith(" disagree with those of ")}.");
		}

		/// <summary>
		/// Drops the clients whose game has diverged from the majority's, telling them and the rest. Their hashes for this
		/// frame are relayed to nobody and not recorded, so the others' games, and the replay, go on.
		/// </summary>
		void Quarantine(int frame, List<int> odd, byte[] oddPacket, byte[] agreedPacket, int others)
		{
			if (oddPacket != null)
				Log.Write("server", $"Out of sync at frame {frame} ({GameTime(frame)}, late): {ClientName(odd[0])} reported hash {SyncHashText(oddPacket)} " +
					$"against {SyncHashText(agreedPacket)} from the other {others}. Dropped {ClientName(odd[0])}.");

			var names = odd.Select(ClientName).ToList();
			foreach (var client in odd)
			{
				var conn = Conns.FirstOrDefault(c => c.PlayerIndex == client);
				if (conn == null)
					continue;

				SendOrderTo(conn, "ServerError", $"Your game went out of sync with the other {others} at {GameTime(frame)} and was disconnected; they play on.");
				DropClient(conn);

				// Its reports for later frames, already held, would otherwise be compared against the others'
				foreach (var held in syncFrames.Values)
					if (!held.Resolved)
						held.Reports.RemoveAll(r => r.Client == client);
			}

			SendMessage(names.Count == 1
				? $"{names[0]}'s game went out of sync with everyone else's at {GameTime(frame)}; {names[0]} has been disconnected and the game continues."
				: $"The games of {names.JoinWith(", ")} went out of sync with everyone else's at {GameTime(frame)}; they have been disconnected and the game continues.");
		}

		void RelaySyncReport(int from, int frame, byte[] packet)
		{
			var frameData = CreateFrame(from, frame, packet);
			foreach (var c in Conns)
				if (c.PlayerIndex != from && c.Validated)
					DispatchFrameToClient(c, from, frameData);
		}

		string GameTime(int frame)
		{
			var ms = (long)frame * (frameScheduler?.FrameMs ?? 120);
			return $"{ms / 60000}:{ms / 1000 % 60:D2}";
		}

		/// <summary>Names outlive the lobby entry, which goes when a client is dropped and is still wanted in the lines about it.</summary>
		readonly Dictionary<int, string> clientNames = new();

		string ClientName(int client)
		{
			var name = LobbyInfo.ClientWithIndex(client)?.Name;
			if (name != null)
				clientNames[client] = name;
			else if (!clientNames.TryGetValue(client, out name))
				name = $"client {client}";

			return name;
		}

		static string SyncHashText(byte[] packet)
		{
			// [0] order type, [1..4] world hash, [5..12] defeat state (see OrderIO.SerializeSync)
			var text = BitConverter.ToInt32(packet, 1).ToString("X8", NumberFormatInfo.InvariantInfo);
			var defeat = BitConverter.ToUInt64(packet, 1 + 4);
			return defeat == 0 ? text : $"{text} (defeat state {defeat:X})";
		}

		// The stock path (Server.Netcode=classic), where hashes are relayed as they arrive: the first disagreement is
		// logged once, naming the clients, and the replay is kept; nothing can be dropped in time.
		readonly Dictionary<int, (byte[] Packet, List<int> Clients)> syncForFrame = new();
		int lastDefeatStateFrame;
		ulong lastDefeatState;
		bool classicOutOfSync;

		void HandleSyncOrder(int frame, byte[] packet, int from)
		{
			if (classicOutOfSync)
				return;

			if (syncForFrame.TryGetValue(frame, out var existingSync))
			{
				if (existingSync.Packet.AsSpan().SequenceEqual(packet))
					existingSync.Clients.Add(from);
				else
				{
					classicOutOfSync = true;
					Log.Write("server", $"Out of sync at frame {frame} ({GameTime(frame)}): hash {SyncHashText(existingSync.Packet)} from " +
						$"{existingSync.Clients.Select(ClientName).JoinWith(", ")}; hash {SyncHashText(packet)} from {ClientName(from)}. The replay is kept.");
					SendMessage(existingSync.Clients.Count > 1
						? $"Out of sync at {GameTime(frame)}: {ClientName(from)}'s game differs from the other {existingSync.Clients.Count}."
						: $"Out of sync at {GameTime(frame)}: {ClientName(existingSync.Clients[0])}'s and {ClientName(from)}'s games disagree.");
				}
			}
			else
			{
				ApplyDefeatState(frame, packet);
				syncForFrame.Add(frame, (packet, new List<int> { from }));
			}
		}

		/// <summary>Update player losses from a frame's agreed defeat state (once per frame, from the first or majority report).</summary>
		void ApplyDefeatState(int frame, byte[] packet)
		{
			var playerDefeatState = BitConverter.ToUInt64(packet, 1 + 4);
			if (frame > lastDefeatStateFrame && lastDefeatState != playerDefeatState)
			{
				var newDefeats = playerDefeatState & ~lastDefeatState;
				for (var i = 0; i < worldPlayers.Count; i++)
					if ((newDefeats & (1UL << i)) != 0)
						SetPlayerDefeat(i);

				lastDefeatState = playerDefeatState;
				lastDefeatStateFrame = frame;
			}
		}

		public void DispatchOrdersToClients(Connection conn, int frame, byte[] data)
		{
			var from = conn.PlayerIndex;
			var frameData = CreateFrame(from, frame, data);
			foreach (var c in Conns.ToList())
				if (c != conn && c.Validated)
					DispatchFrameToClient(c, from, frameData);

			RecordOrder(frame, data, from);
		}

		void RecordOrder(int frame, byte[] data, int from)
		{
			recorder?.ReceiveFrame(from, frame, data);

			if (data.Length > 0 && data[0] == (byte)OrderType.SyncHash)
			{
				if (data.Length == Order.SyncHashOrderLength)
					HandleSyncOrder(frame, data, from);
				else
					Log.Write("server", $"Dropped sync order with length {data.Length} from client {from}. Expected length {Order.SyncHashOrderLength}.");
			}
		}

		public void DispatchServerOrdersToClients(Order order)
		{
			DispatchServerOrdersToClients(order.Serialize());
		}

		public void DispatchServerOrdersToClients(byte[] data, int frame = 0)
		{
			const int From = 0;
			var frameData = CreateFrame(From, frame, data);
			foreach (var c in Conns.ToList())
				if (c.Validated)
					DispatchFrameToClient(c, From, frameData);

			RecordOrder(frame, data, From);
		}

		public void ReceiveOrders(Connection conn, int frame, byte[] data)
		{
			// Make sure we don't accidentally forward on orders from clients who we have just dropped
			if (!Conns.Contains(conn))
				return;

			if (frame == 0)
				InterpretServerOrders(conn, data);
			else if (State != ServerState.GameStarted)
			{
				// Clients send frame-stamped orders only once the game has started: before that, every client that
				// receives one has no queue for its sender, and the release client treats that as fatal
				// ("Received packet from disconnected client"). The release server relays such a packet to the whole
				// lobby regardless, so one crafted packet on join crashes everyone in it. Nothing legitimate sends
				// one here, so the sender is dropped and kept out for a while, and the packet goes no further.
				var client = GetClient(conn);
				Log.Write("server", $"Dropping {client?.Name ?? "client " + conn.PlayerIndex} ({conn.EndPoint}): " +
					$"sent {data.Length} bytes of orders stamped for frame {frame} before the game started, which would crash every other client.");
				SendOrderTo(conn, "ServerError", YouWereKicked);

				// Ban the address, whether or not the connection ever completed a handshake
				var address = client?.IPAddress ?? (conn.EndPoint as IPEndPoint)?.Address.ToString();
				if (address != null && !TempBans.Contains(address))
					TempBans.Add(address);

				DropClient(conn);
			}
			else
			{
				// Non-immediate orders must be projected into the future so that all players can
				// apply them on the same world tick. We can do this directly when forwarding the
				// packet on to other clients, but sending the same data back to the client that
				// sent it just to update the frame number would be wasteful. We instead send them
				// a separate Ack packet that tells them to apply the order from a locally stored queue.
				// TODO: Replace static latency with a dynamic order buffering system
				if (frameScheduler != null)
				{
					if (data.Length == 0 || data[0] != (byte)OrderType.SyncHash)
					{
						// The orders are forwarded when the frame they are assigned to is closed
						frameScheduler.ReceivePacket(conn.PlayerIndex, frame, data, Game.RunTime);
						return;
					}

					// Every client sends a sync report every net frame. The game does not need them to advance, so they
					// are held until everyone has reported the frame and compared then (see HoldSyncReport): one
					// client's diverged game is dropped before its hash can end anyone else's, and relaying all of a
					// frame's reports at once costs one write per connection instead of N*N.
					if (data.Length == Order.SyncHashOrderLength)
						HoldSyncReport(conn.PlayerIndex, frame, data);
					else
						Log.Write("server", $"Dropped sync order with length {data.Length} from client {conn.PlayerIndex}. Expected length {Order.SyncHashOrderLength}.");

					GameSave?.DispatchOrders(conn, frame, data);
					return;
				}

				if (data.Length == 0 || data[0] != (byte)OrderType.SyncHash)
				{
					frame += OrderLatency;
					DispatchFrameToClient(conn, conn.PlayerIndex, CreateAckFrame(frame, 1));

					orderBuffer?.AddOrderTimestamp(conn.PlayerIndex, frame);

					// Track the last frame for each client so the disconnect handling can write
					// an EndOfOrders marker with the correct frame number.
					// TODO: This should be handled by the order buffering system too
					conn.LastOrdersFrame = frame;
				}

				DispatchOrdersToClients(conn, frame, data);
			}

			GameSave?.DispatchOrders(conn, frame, data);
		}

		void CloseDueFrames()
		{
			if (frameScheduler == null || State != ServerState.GameStarted)
				return;

			while (frameScheduler.TryCloseFrame(Game.RunTime, out var frame, out var contents))
			{
				// Every client gets one packet per other client plus an ack: hold the sends so that each
				// connection writes them all at once instead of waking its send thread for each one
				var held = Conns.ToList();
				foreach (var c in held)
					c.HoldSends();

				try
				{
					ResolveSyncFrames();
					foreach (var (client, data, packetCount) in contents)
					{
						// The client may have been dropped while this frame was being sent
						var conn = Conns.FirstOrDefault(c => c.PlayerIndex == client);
						if (conn == null || !conn.Validated)
							continue;

						// The disconnect marker for this client must follow its last frame. Update this first, in case
						// the client gets dropped while the frame is being sent.
						conn.LastOrdersFrame = frame;

						// Forward to everyone else, and tell the sender which frame its packets were applied on
						DispatchOrdersToClients(conn, frame, data);
						DispatchFrameToClient(conn, client, CreateAckFrame(frame, (byte)packetCount));
					}
				}
				finally
				{
					foreach (var c in held)
						c.ReleaseSends();
				}
			}

		}

		void InterpretServerOrders(Connection conn, byte[] data)
		{
			var ms = new MemoryStream(data);
			var br = new BinaryReader(ms);

			try
			{
				while (ms.Position < ms.Length)
				{
					var o = Order.Deserialize(null, br);
					if (o != null)
						InterpretServerOrder(conn, o);
				}
			}
			catch (EndOfStreamException) { }
			catch (NotImplementedException) { }
		}

		public void SendOrderTo(Connection conn, string order, string data)
		{
			if (order == "Message" && IsHiddenMapBriefing(data))
				data = MapCommandHint;

			DispatchOrdersToClient(conn, 0, 0, Order.FromTargetString(order, data, true).Serialize());
		}

		public void SendMessage(string text)
		{
			if (IsHiddenMapBriefing(text))
				text = MapCommandHint;

			DispatchServerOrdersToClients(Order.FromTargetString("Message", text, true));

			if (Type == ServerType.Dedicated)
				WriteLineWithTimeStamp(text);
		}

		public void SendFluentMessage(string key, params object[] args)
		{
			var text = FluentMessage.Serialize(key, args);
			DispatchServerOrdersToClients(Order.FromTargetString("FluentMessage", text, true));

			if (Type == ServerType.Dedicated)
				WriteLineWithTimeStamp(FluentProvider.GetMessage(key, args));

			// A new map in the lobby: say what the speed floor will be for a game that fills it
			if (key == "notification-changed-map" && State == ServerState.WaitingPlayers)
			{
				LogLobbyOptions();
				if (IsMultiplayer && UsesDynamicNetcode && Settings.AnnounceGameSpeed)
					SendMessage(MinSpeedNotice(MapPlayerSlots));
			}
		}

		bool UsesDynamicNetcode => !string.Equals(Settings.Netcode, "classic", StringComparison.OrdinalIgnoreCase);

		/// <summary>The playable slots on the current map: the players a full game of it has.</summary>
		int MapPlayerSlots => Map?.Players?.Players.Values.Count(p => p.Playable) ?? 0;

		/// <summary>The speed floor (percent; 0 = none) for a game of the given number of players: the admin's choice for the next game, or the table's.</summary>
		int FloorFor(int players) => lobbyMinSpeed ?? ZeroLag.FloorFor(players, Settings.MinGameSpeed, floorTable);

		static string PercentOrNone(int p) => p > 0 ? $"{p}%" : "none";

		/// <summary>The floor as a phrase: the admin's override if there is one, otherwise the server's table.</summary>
		string FloorDescription() =>
			lobbyMinSpeed.HasValue ? $"{PercentOrNone(lobbyMinSpeed.Value)} (set by the admin for the next game)" : FloorTableDescription();

		/// <summary>The server's floor table as a phrase: "85% up to 9 players, 80% from 10, 75% from 12, 72% from 14".</summary>
		string FloorTableDescription()
		{
			if (floorTable.Length == 0)
				return PercentOrNone(Settings.MinGameSpeed);

			var parts = new List<string> { $"{PercentOrNone(Settings.MinGameSpeed)} up to {floorTable[0].Players - 1} players" };
			foreach (var (players, percent) in floorTable)
				parts.Add($"{PercentOrNone(percent)} from {players}");

			return string.Join(", ", parts) + $" (none with fewer than {FrameScheduler.MinPlayersForFloor})";
		}

		/// <summary>
		/// The line that tells the lobby what the speed floor is and what it means for a slow computer: the admin's
		/// setting for the next game if there is one, otherwise the server's for a game of the given number of players
		/// (the map's slots; the game itself is held to the floor for the number who actually play).
		/// </summary>
		string MinSpeedNotice(int players)
		{
			var floor = FloorFor(players);
			var scope = lobbyMinSpeed.HasValue ? "for the next game" : $"on this server for {players} players";
			if (players < FrameScheduler.MinPlayersForFloor)
				return $"Notice: there is no minimum game speed with fewer than {FrameScheduler.MinPlayersForFloor} players: the game follows the slowest computer.";

			if (floor <= 0)
				return $"Notice: there is no minimum game speed {scope}: the game follows the slowest computer.";

			var by = lobbyMinSpeed.HasValue ? ", set by the admin" : "";
			return $"Notice: the minimum game speed {scope} is {floor}%{by}: lag can slow the game down by at most {100 - floor}%. " +
				"Players will be left behind if their computer runs slower than that!";
		}

		public void SendFluentMessageTo(Connection conn, string key, object[] args = null)
		{
			var text = FluentMessage.Serialize(key, args);
			DispatchOrdersToClient(conn, 0, 0, Order.FromTargetString("FluentMessage", text, true).Serialize());
		}

		// The current map's briefing as the lobby sends it, looked up once per map, while ShowMapBriefing is off
		string hiddenBriefing, hiddenBriefingMap;
		const string MapCommandHint = "This map has a description; type !map to read it.";

		/// <summary>
		/// Whether <paramref name="text"/> is the map briefing the lobby prints when the map is chosen and to each joining
		/// player, and the server is set not to show it. The briefing itself is sent by the mod's lobby code; it is
		/// recognised here by its text, so that this stays a change to this assembly alone.
		/// </summary>
		bool IsHiddenMapBriefing(string text)
		{
			if (Settings.ShowMapBriefing || string.IsNullOrEmpty(text) || Map == null)
				return false;

			if (hiddenBriefingMap != Map.Uid)
			{
				hiddenBriefingMap = Map.Uid;
				hiddenBriefing = MapBriefing(Map);
			}

			return hiddenBriefing != null && text == hiddenBriefing;
		}

		/// <summary>
		/// Chat commands that only ask the server something, answered in the lobby as well as in game (the commands about
		/// the running game are <see cref="InterpretChatCommand"/>). True if <paramref name="text"/> was one.
		/// </summary>
		bool InterpretInfoCommand(Connection conn, string text)
		{
			var command = text?.Trim().ToLowerInvariant();
			if (command == "!help")
			{
				DispatchOrdersToClient(conn, 0, 0, Order.FromTargetString("Message", HelpText(), true).Serialize());
				return true;
			}

			// A player's preferences for this server's messages, kept for as long as they stay connected
			if (command == "!speed on" || command == "!speed off")
			{
				var on = command == "!speed on";
				(on ? speedChangesOff : speedChangesOn).Remove(conn.PlayerIndex);
				(on ? speedChangesOn : speedChangesOff).Add(conn.PlayerIndex);
				SendOrderTo(conn, "Message", on
					? "You will be told each time the game is slowed down and when it is back to full speed. Type !speed off to stop."
					: "You will no longer be told of speed changes. !speed still answers.");
				return true;
			}

			if (command == "!minspeed" || command.StartsWith("!minspeed ", StringComparison.Ordinal))
			{
				SendMinSpeedReply(conn, command.Length > 9 ? command[9..].Trim() : "");
				return true;
			}

			if (command == "!quiet")
			{
				if (quietPlayers.Add(conn.PlayerIndex))
					SendOrderTo(conn, "Message",
						"This server's messages about game speed and lag are now hidden for you. Type !quiet again to show them; !speed always answers.");
				else
				{
					quietPlayers.Remove(conn.PlayerIndex);
					SendOrderTo(conn, "Message", "This server's messages are shown again.");
				}

				return true;
			}

			if (command != "!map")
				return false;

			var map = Map;
			if (map == null)
				return false;

			var briefing = MapBriefing(map);
			var reply = briefing == null
				? $"{map.Title}: this map has no description."
				: $"{map.Title}:{(briefing.StartsWith("\n", StringComparison.Ordinal) ? "" : " ")}{briefing}";
			DispatchOrdersToClient(conn, 0, 0, Order.FromTargetString("Message", reply, true).Serialize());
			return true;
		}

		/// <summary>What this server does about lag, and what can be typed: one chat entry, a bullet per point.</summary>
		string HelpText()
		{
			var s = Settings;
			var dynamic = !string.Equals(s.Netcode, "classic", StringComparison.OrdinalIgnoreCase);
			var version = ZeroLag.Version == "unknown" ? "" : $" {ZeroLag.Version}";
			var voteKick = s.VoteKickSlowest && s.EnableVoteKick;
			var lines = new List<string>();
			var lastPlayerLine = Type == ServerType.Dedicated && s.LastPlayerTimeLimit > 0
				? $"- When a game is down to one human player, the server ends it after {s.LastPlayerTimeLimit} minute{(s.LastPlayerTimeLimit == 1 ? "" : "s")}"
				: null;

			if (!dynamic)
			{
				lines.Add($"ZeroLag server{version}, running the original (classic) netcode for this game: every player waits for the slowest connection.");
				if (lastPlayerLine != null)
					lines.Add(lastPlayerLine);

				lines.Add("Commands:");
				lines.Add("- !help: this text");
				lines.Add("- !map: the map's description");
				return string.Join("\n", lines);
			}

			lines.Add($"ZeroLag server{version}");
			lines.Add("");
			lines.Add("- A player with a laggy internet connection will not lag the game but may experience their own lag");
			lines.Add("- Spectators and defeated players never lag the game");
			lines.Add("- A player with a slow PC can slow the game, but only by a limited percentage; beyond that, they will fall increasingly behind " +
				"and become mostly unable to interact with the game");
			lines.Add("- OpenRA is a heavier game than you might think: it is quite demanding for the CPU when many units are in the game." +
				(s.AnnounceGameSpeed ? " The server will tell you if your PC slows the game down. In that case, consider options to make the game run faster." : ""));

			// The table always, and next to it what applies right now when that differs: the game's own floor, or the admin's choice
			var current = State == ServerState.GameStarted && frameScheduler != null ? $" (this game: {PercentOrNone(frameScheduler.MinSpeedPercent)})"
				: lobbyMinSpeed.HasValue ? $" (next game: {PercentOrNone(lobbyMinSpeed.Value)}, set by the admin)" : "";
			lines.Add($"- Default minimum game speed limits for PC lag are: {FloorTableDescription()}{current}");
			lines.Add("- The admin can set a custom minimum speed limit with '!minspeed x', where x is the minimum percentage");
			if (lastPlayerLine != null)
				lines.Add(lastPlayerLine);

			lines.Add("- See https://github.com/enfilade6500/openra-zerolag for more details");
			lines.Add("");

			lines.Add("Commands:");
			lines.Add("- !help: this text");
			lines.Add("- !map: the map's description");
			lines.Add("- !minspeed: the minimum game speed for this map (the admin: '!minspeed x' to set it)");
			lines.Add("- !speed: in game, the game speed and who it is slowed for ('!speed on': be told of every change)");
			lines.Add("- !quiet: hide or show this server's messages");
			lines.Add($"- !buffer [off|auto|seconds]: your connection's buffer{(s.MaxPlayerBuffer > 0 ? "" : " (buffer is currently disabled)")}");
			if (voteKick)
				lines.Add("- !kickslow: vote to kick the player the game is being slowed down for");

			return string.Join("\n", lines);
		}

		/// <summary>The map's MissionData briefing, formatted as the lobby prints it, or null. MissionData is defined in
		/// the mod assembly, which this one cannot reference, so the trait is found by name.</summary>
		static string MapBriefing(MapPreview map)
		{
			try
			{
				var missionData = map.WorldActorInfo?.TraitInfos<TraitInfo>().FirstOrDefault(t => t.GetType().Name == "MissionDataInfo");
				var briefing = missionData?.GetType().GetField("Briefing")?.GetValue(missionData) as string;
				return string.IsNullOrEmpty(briefing) ? null : briefing.Replace("\\n", "\n");
			}
			catch (Exception e)
			{
				Log.Write("server", $"Could not read the map briefing: {e.Message}");
				return null;
			}
		}

		/// <summary>The pace log (Logs/zerolag-pace.log) as a line sink, or null if it cannot be opened.</summary>
		static Action<string> OpenPaceLog()
		{
			try
			{
				Log.AddChannel("pace", "zerolag-pace.log");
				return line => Log.Write("pace", line);
			}
			catch (Exception e)
			{
				Log.Write("server", $"Could not open the pace log: {e.Message}");
				return null;
			}
		}

		void WriteLineWithTimeStamp(string line)
		{
			Console.WriteLine($"[{DateTime.Now.ToString(Settings.TimestampFormat, CultureInfo.CurrentCulture)}] {line}");
		}

		/// <summary>Tells the players about game speed changes, when there is something worth saying.</summary>
		void AnnounceGameSpeed()
		{
			if (speedAnnouncer == null || frameScheduler == null)
				return;

			var slowest = frameScheduler.SlowestPlayer;
			var announcement = speedAnnouncer.Tick(Game.RunTime, frameScheduler.SpeedPercent, slowest?.Client,
				frameScheduler.TooSlowPlayers.Count(), frameScheduler.LastTooSlowPlayer, frameScheduler.MinSpeedPercent,
				slowest.HasValue ? (int)Math.Round(slowest.Value.Speed * 100) : 0);
			if (announcement == null)
				return;

			if (announcement.Value.Message != null)
			{
				// Players who asked for quiet (!quiet) are skipped. A speed change goes to everyone else only if the
				// server announces them (Server.AnnounceSpeedChanges); otherwise to the players who asked (!speed on).
				var speedChange = announcement.Value.SpeedChange;
				if (quietPlayers.Count == 0 && (!speedChange || (Settings.AnnounceSpeedChanges && speedChangesOff.Count == 0)))
					SendMessage(announcement.Value.Message);
				else
					foreach (var c in Conns.ToList())
						if (c.Validated && !quietPlayers.Contains(c.PlayerIndex) && (!speedChange || WantsSpeedChanges(c.PlayerIndex)))
							SendOrderTo(c, "Message", announcement.Value.Message);
			}

			if (announcement.Value.PrivateMessage != null && !quietPlayers.Contains(announcement.Value.PrivateClient))
				SendPrivateMessage(announcement.Value.PrivateClient, announcement.Value.PrivateMessage);
		}

		bool WantsSpeedChanges(int client) =>
			Settings.AnnounceSpeedChanges ? !speedChangesOff.Contains(client) : speedChangesOn.Contains(client);

		/// <summary>
		/// Puts the lobby options back to the host's preferences (Server.LobbyOptions), with every other option at the
		/// map's default. At startup the map is not loaded yet: the preferences are seeded as the lobby's remembered
		/// choices, which the map loader (LobbyCommands.LoadMapSettings) carries to every map that offers the option and
		/// does not lock it, exactly as it carries an admin's choice from one map to the next; a preference for an option
		/// the map does not have waits for a map that does. Called again whenever the lobby has emptied, so that the next
		/// group does not inherit the last admin's settings; a game's end starts a new server instance, which seeds afresh.
		/// </summary>
		/// <summary>
		/// One log line per map saying what became of each Server.LobbyOptions entry on it: applied, already the map's
		/// default, locked by the map, not offered by the map, or not one of the option's values. A preference that
		/// does nothing is otherwise silent, which is hard to tell from a setting that never reached the server.
		/// </summary>
		void LogLobbyOptions()
		{
			if (Settings.LobbyOptions.Length == 0 || Map?.PlayerActorInfo == null || Map.WorldActorInfo == null)
				return;

			var options = Map.PlayerActorInfo.TraitInfos<ILobbyOptions>()
				.Concat(Map.WorldActorInfo.TraitInfos<ILobbyOptions>())
				.SelectMany(t => t.LobbyOptions(Map))
				.ToDictionary(o => o.Id, o => o);
			var report = new List<string>();
			foreach (var (id, value) in ZeroLag.ParseLobbyOptions(Settings.LobbyOptions))
			{
				if (!options.TryGetValue(id, out var o))
					report.Add($"{id}: this map has no such option");
				else if (!o.Values.ContainsKey(value))
					report.Add($"{id}={value}: not a value of this option ({string.Join(", ", o.Values.Keys)})");
				else if (o.IsLocked)
					report.Add($"{id}={value}: locked by the map at {o.DefaultValue}");
				else if (o.DefaultValue == value)
					report.Add($"{id}={value}: already the map's default");
				else
				{
					var now = LobbyInfo.GlobalSettings.LobbyOptions.TryGetValue(id, out var state) ? state.Value : "?";
					report.Add(now == value ? $"{id}={value}: applied (map default {o.DefaultValue})" : $"{id}={value}: NOT applied, lobby has {now}");
				}
			}

			if (report.Count > 0)
				Log.Write("server", $"Server.LobbyOptions on {Map.Title}: {string.Join("; ", report)}.");
		}

		void ResetLobbyOptions()
		{
			var preferred = new Dictionary<string, string>();
			foreach (var (id, value) in ZeroLag.ParseLobbyOptions(Settings.LobbyOptions))
				preferred[id] = value;

			var options = LobbyInfo.GlobalSettings.LobbyOptions;
			options.Clear();
			foreach (var (id, value) in preferred)
				options[id] = new Session.LobbyOptionState { Value = value, PreferredValue = value };

			if (Map?.PlayerActorInfo == null || Map.WorldActorInfo == null)
				return;

			var mapOptions = Map.PlayerActorInfo.TraitInfos<ILobbyOptions>()
				.Concat(Map.WorldActorInfo.TraitInfos<ILobbyOptions>())
				.SelectMany(t => t.LobbyOptions(Map));
			foreach (var o in mapOptions)
			{
				var wanted = preferred.TryGetValue(o.Id, out var p) ? p : o.DefaultValue;
				var value = !o.IsLocked && o.Values.ContainsKey(wanted) ? wanted : o.DefaultValue;
				options[o.Id] = new Session.LobbyOptionState { IsLocked = o.IsLocked, Value = value, PreferredValue = wanted };
			}
		}

		/// <summary>!minspeed: the speed floor; the lobby admin sets the next game's with !minspeed &lt;percent&gt; (0: none; auto: the server's table).</summary>
		bool MayReportServerSpeed(Connection conn)
		{
			switch (Settings.ReportServerSpeed?.ToLowerInvariant())
			{
				case "on":
					return true;
				case "admins":
				case "admin":
					return LobbyInfo.ClientWithIndex(conn.PlayerIndex)?.IsAdmin ?? false;
				default:
					return false;
			}
		}

		void SendMinSpeedReply(Connection conn, string argument)
		{
			if (State == ServerState.GameStarted)
			{
				var current = frameScheduler != null && frameScheduler.MinSpeedPercent < 100 ? $"{frameScheduler.MinSpeedPercent}%" : "none";
				SendOrderTo(conn, "Message", $"The minimum game speed for this game is {current}. The lobby admin can set the next game's with !minspeed <percent>.");
				return;
			}

			if (argument.Length == 0)
			{
				SendOrderTo(conn, "Message", $"Minimum game speed: {FloorDescription()}. This map has {MapPlayerSlots} player slots: {FloorFor(MapPlayerSlots)}%. " +
					"The lobby admin can set the next game's with !minspeed <percent> (10-100, or 0 for none); !minspeed auto goes back to the server's table.");
				return;
			}

			if (!(LobbyInfo.ClientWithIndex(conn.PlayerIndex)?.IsAdmin ?? false))
			{
				SendOrderTo(conn, "Message", "Only the lobby admin can set the minimum game speed.");
				return;
			}

			if (argument is "auto" or "default" or "reset")
			{
				lobbyMinSpeed = null;
				SendMessage($"The admin put the minimum game speed back to the server's table ({FloorDescription()}). " + MinSpeedNotice(MapPlayerSlots));
				return;
			}

			if (!int.TryParse(argument.TrimEnd('%'), NumberStyles.Integer, CultureInfo.InvariantCulture, out var percent)
				|| percent < 0 || percent > 100 || (percent > 0 && percent < 10))
			{
				SendOrderTo(conn, "Message", "Usage: !minspeed <percent> between 10 and 100, !minspeed 0 for no minimum, or !minspeed auto.");
				return;
			}

			lobbyMinSpeed = percent;
			SendMessage(percent == 0
				? "The admin removed the minimum game speed for the next game: it will follow the slowest computer."
				: $"The admin set the minimum game speed for the next game to {percent}%: lag can slow the game down by at most {100 - percent}%. " +
					"Players will be left behind if their computer runs slower than that!");
		}

		void SendPrivateMessage(int client, string message)
		{
			var conn = Conns.FirstOrDefault(c => c.Validated && c.PlayerIndex == client);
			if (conn != null)
				SendOrderTo(conn, "Message", message);
		}

		/// <summary>
		/// Chat lines starting with '!' are requests to this server ('-' is accepted too, because players guess it).
		/// Returns false for ordinary chat.
		/// </summary>
		bool InterpretChatCommand(Connection conn, string text)
		{
			if (string.IsNullOrEmpty(text))
				return false;

			// The vote command typed without its '!' counts too; it is then relayed as chat as well, as the sender meant it
			if (text[0] != '!' && text[0] != '-')
			{
				if (slowestPlayerVote == null || !SlowestPlayerVote.IsBareCommand(text))
					return false;

				slowestPlayerVote.Vote(conn, Game.RunTime, frameScheduler.SlowestPlayer?.Client);
				return false;
			}

			var command = "!" + text.Trim().ToLowerInvariant()[1..];
			if (command == "!speed")
			{
				var slowest = frameScheduler.SlowestPlayer;
				string reply;
				if (slowest == null)
					reply = frameScheduler.SpeedPercent >= 100 ? "The game is running at full speed." : $"The game is running at {frameScheduler.SpeedPercent}% speed.";
				else
				{
					var who = slowest.Value.Client == conn.PlayerIndex ? "your computer"
						: Settings.NameSlowestPlayer ? $"{LobbyInfo.ClientWithIndex(slowest.Value.Client)?.Name}'s computer"
						: "the slowest computer";
					reply = $"The game is running at {frameScheduler.SpeedPercent}% speed so that {who} (managing about {slowest.Value.Speed * 100:F0}%) can keep up.";
					if (slowestPlayerVote != null && slowest.Value.Client != conn.PlayerIndex)
						reply += $" Type {SlowestPlayerVote.Command} to vote to kick the slowest player.";
				}

				if (!WantsSpeedChanges(conn.PlayerIndex))
					reply += " (!speed on: be told of every change.)";

				// The server's own state, for those the host allows to see it (Server.ReportServerSpeed)
				if (!frameScheduler.Load.KeepingUp && MayReportServerSpeed(conn))
					reply += " " + frameScheduler.Load.DescribeForPlayers();

				SendOrderTo(conn, "Message", reply);
				return true;
			}

			if (SlowestPlayerVote.IsCommand(command))
			{
				if (slowestPlayerVote == null)
					SendOrderTo(conn, "Message", "Voting to kick the slowest player is not enabled on this server.");
				else
					slowestPlayerVote.Vote(conn, Game.RunTime, frameScheduler.SlowestPlayer?.Client);

				return true;
			}

			if (slowestPlayerVote != null && SlowestPlayerVote.LooksLikeKick(command))
			{
				// "!kick", "!kick name", "!kicksllow": point them at the one command that does something in a running game
				SendOrderTo(conn, "Message", $"To vote to kick the player the game is being slowed down for, type {SlowestPlayerVote.Command}.");
				return true;
			}

			if (command == "!buffer" || command.StartsWith("!buffer ", StringComparison.Ordinal))
			{
				SendOrderTo(conn, "Message", BufferCommand(conn.PlayerIndex, command.Length > 8 ? command[8..].Trim() : ""));
				return true;
			}

			// Not a command of ours: let it through as chat (players do write "!!!")
			return false;
		}

		/// <summary>!buffer [off|auto|seconds]: shows or sets how much of the game the server buffers for this player.</summary>
		string BufferCommand(int client, string argument)
		{
			var current = frameScheduler.GetBuffer(client);
			if (current == null)
				return "You are not in this game.";

			static string Describe((FrameScheduler.BufferMode Mode, int Ms) b) => b.Mode switch
			{
				FrameScheduler.BufferMode.Off => "off (150 ms, the minimum)",
				FrameScheduler.BufferMode.Auto => $"{b.Ms / 1000f:F1}s (automatic: grows when your connection drops out, shrinks when it is quiet)",
				_ => $"{b.Ms / 1000f:F1}s (set by you)",
			};

			if (argument.Length == 0)
				return $"Your buffer is {Describe(current.Value)}. Type !buffer off, !buffer auto or !buffer <seconds> (e.g. !buffer 1.5) to change it. " +
					"A bigger buffer keeps your game running through connection dropouts, at the cost of your own commands taking longer.";

			if (argument == "off")
				frameScheduler.SetBuffer(client, FrameScheduler.BufferMode.Off);
			else if (argument == "auto")
				frameScheduler.SetBuffer(client, FrameScheduler.BufferMode.Auto);
			else if (float.TryParse(argument.TrimEnd('s'), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds >= 0 && seconds <= 5)
				frameScheduler.SetBuffer(client, FrameScheduler.BufferMode.Fixed, (int)(seconds * 1000));
			else
				return "Usage: !buffer off, !buffer auto, or !buffer <seconds> between 0 and 5.";

			return $"Your buffer is now {Describe(frameScheduler.GetBuffer(client).Value)}.";
		}

		void InterpretServerOrder(Connection conn, Order o)
		{
			lock (LobbyInfo)
			{
				// Only accept handshake responses from unvalidated clients
				// Anything else may be an attempt to exploit the server
				if (!conn.Validated)
				{
					if (o.OrderString == "HandshakeResponse")
						ValidateClient(conn, o.TargetString, o.OrderString);
					else
					{
						Log.Write("server", $"Rejected connection from {conn.EndPoint}; Order `{o.OrderString}` is not a `HandshakeResponse`.");
						DropClient(conn);
					}

					return;
				}

				switch (o.OrderString)
				{
					case "Command":
					{
						if (!InterpretCommand(o.TargetString, conn))
						{
							Log.Write("server", $"Unknown server command: {o.TargetString}");
							SendFluentMessageTo(conn, UnknownServerCommand, new object[] { "command", o.TargetString });
						}

						break;
					}

					case "Chat":
					{
						if (IsMultiplayer && playerMessageTracker.IsPlayerAtFloodLimit(conn))
							break;

						// Commands for this server start with '!' ('/' commands never leave the client). They are
						// answered rather than relayed; the sender's own client has already shown them the line.
						if (InterpretInfoCommand(conn, o.TargetString))
							break;

						if (frameScheduler != null && State == ServerState.GameStarted && InterpretChatCommand(conn, o.TargetString))
							break;

						DispatchOrdersToClients(conn, 0, o.Serialize());
						break;
					}

					case "GameSaveTraitData":
					{
						if (GameSave != null)
						{
							var data = MiniYaml.FromString(o.TargetString, o.OrderString)[0];
							GameSave.AddTraitData(OpenRA.Exts.ParseInt32Invariant(data.Key), data.Value);
						}

						break;
					}

					case "CreateGameSave":
					{
						if (GameSave != null)
						{
							// Sanitize potentially malicious input
							var filename = o.TargetString;
							var invalidIndex = -1;
							var invalidChars = Path.GetInvalidFileNameChars();
							while ((invalidIndex = filename.IndexOfAny(invalidChars)) != -1)
								filename = filename.Remove(invalidIndex, 1);

							var baseSavePath = Path.Combine(
								Platform.SupportDir,
								"Saves",
								ModData.Manifest.Id,
								ModData.Manifest.Metadata.Version);

							if (!Directory.Exists(baseSavePath))
								Directory.CreateDirectory(baseSavePath);

							GameSave.Save(Path.Combine(baseSavePath, filename));
							DispatchServerOrdersToClients(Order.FromTargetString("GameSaved", filename, true));
						}

						break;
					}

					case "LoadGameSave":
					{
						if (Type == ServerType.Dedicated || State >= ServerState.GameStarted)
							break;

						// Sanitize potentially malicious input
						var filename = o.TargetString;
						var invalidIndex = -1;
						var invalidChars = Path.GetInvalidFileNameChars();
						while ((invalidIndex = filename.IndexOfAny(invalidChars)) != -1)
							filename = filename.Remove(invalidIndex, 1);

						var savePath = Path.Combine(
							Platform.SupportDir,
							"Saves",
							ModData.Manifest.Id,
							ModData.Manifest.Metadata.Version,
							filename);

						GameSave = new GameSave(savePath);
						LobbyInfo.GlobalSettings = GameSave.GlobalSettings;
						LobbyInfo.Slots = GameSave.Slots;

						// Reassign clients to slots
						//  - Bot ordering is preserved
						//  - Humans are assigned on a first-come-first-serve basis
						//  - Leftover humans become spectators

						// Start by removing all bots and assigning all players as spectators
						foreach (var c in LobbyInfo.Clients)
						{
							if (c.Bot != null)
								LobbyInfo.Clients.Remove(c);
							else
								c.Slot = null;
						}

						// Rebuild/remap the saved client state
						// TODO: Multiplayer saves should leave all humans as spectators so they can manually pick slots
						var adminClientIndex = LobbyInfo.Clients.First(c => c.IsAdmin).Index;
						foreach (var kv in GameSave.SlotClients)
						{
							if (kv.Value.Bot != null)
							{
								var bot = new Session.Client()
								{
									Index = ChooseFreePlayerIndex(),
									State = Session.ClientState.NotReady,
									BotControllerClientIndex = adminClientIndex
								};

								kv.Value.ApplyTo(bot);
								LobbyInfo.Clients.Add(bot);
							}
							else
							{
								// This will throw if the server doesn't have enough human clients to fill all player slots
								// See TODO above - this isn't a problem in practice because MP saves won't use this
								var client = LobbyInfo.Clients.First(c => c.Slot == null);
								kv.Value.ApplyTo(client);
							}
						}

						SyncLobbyInfo();
						SyncLobbyClients();

						break;
					}
				}
			}
		}

		public void ReceivePing(Connection conn, int[] pingHistory)
		{
			// Levels set relative to the default order lag of 3 net ticks (360ms)
			// TODO: Adjust this once dynamic lag is implemented
			var latency = pingHistory.Sum() / pingHistory.Length;

			var quality = latency < 240 ? Session.ConnectionQuality.Good :
				latency < 360 ? Session.ConnectionQuality.Moderate :
				Session.ConnectionQuality.Poor;

			lock (LobbyInfo)
			{
				foreach (var c in LobbyInfo.Clients)
					if (c.Index == conn.PlayerIndex || (c.Bot != null && c.BotControllerClientIndex == conn.PlayerIndex))
						c.ConnectionQuality = quality;

				// Update ping without forcing a full update
				// Note that syncing pings doesn't trigger INotifySyncLobbyInfo
				if (pingUpdated.ElapsedMilliseconds > 5000)
				{
					var nodes = new List<MiniYamlNode>();
					foreach (var c in LobbyInfo.Clients)
						nodes.Add(new MiniYamlNode($"ConnectionQuality@{c.Index}", FieldSaver.FormatValue(c.ConnectionQuality)));

					DispatchServerOrdersToClients(Order.FromTargetString("SyncConnectionQuality", nodes.WriteToString(), true));
					pingUpdated.Restart();
				}
			}
		}

		public Session.Client GetClient(Connection conn)
		{
			if (conn == null)
				return null;

			return LobbyInfo.ClientWithIndex(conn.PlayerIndex);
		}

		public bool HasClientWonOrLost(Session.Client client) =>
			worldPlayers.FirstOrDefault(p => p?.ClientIndex == client.Index)?.Outcome != WinState.Undefined;

		public void DropClient(Connection toDrop)
		{
			lock (LobbyInfo)
			{
				orderBuffer?.RemovePlayer(toDrop.PlayerIndex);
				if (frameScheduler?.SlowestPlayer?.Client == toDrop.PlayerIndex)
					speedAnnouncer?.SlowestPlayerGone();

				frameScheduler?.RemoveClient(toDrop.PlayerIndex);
				Conns.Remove(toDrop);

				var dropClient = LobbyInfo.Clients.FirstOrDefault(c => c.Index == toDrop.PlayerIndex);
				if (dropClient == null)
				{
					toDrop.Dispose();
					return;
				}

				if (State == ServerState.GameStarted)
				{
					if (dropClient.IsObserver)
						SendFluentMessage(ObserverDisconnected, "player", dropClient.Name);
					else if (dropClient.Team > 0)
						SendFluentMessage(PlayerTeamDisconnected, "player", dropClient.Name, "team", dropClient.Team);
					else
						SendFluentMessage(PlayerDisconnected, "player", dropClient.Name);
				}
				else
					SendFluentMessage(LobbyDisconnected, "player", dropClient.Name);

				LobbyInfo.Clients.RemoveAll(c => c.Index == toDrop.PlayerIndex);

				// A game that a player's leaving brings down to one human player is on the clock from here
				if (State == ServerState.GameStarted && !dropClient.IsObserver && lastPlayerLimit != null)
				{
					var players = HumanPlayersConnected();
					if (lastPlayerLimit.PlayerLeft(Game.RunTime, players.Count) && Conns.Any(c => c.Validated))
						Log.Write("server", $"The game is down to {(players.Count == 1 ? $"one human player ({players[0]})" : "no human players")}: " +
							$"the server will end it in {lastPlayerLimit.LimitText} (Server.LastPlayerTimeLimit).");
				}

				// Client was the server admin
				// TODO: Reassign admin for game in progress via an order
				if (Type == ServerType.Dedicated && dropClient.IsAdmin && State == ServerState.WaitingPlayers)
				{
					// Remove any bots controlled by the admin
					LobbyInfo.Clients.RemoveAll(c => c.Bot != null && c.BotControllerClientIndex == toDrop.PlayerIndex);

					var nextAdmin = LobbyInfo.Clients.Where(c1 => c1.Bot == null)
						.MinByOrDefault(c => c.Index);

					if (nextAdmin != null)
					{
						nextAdmin.IsAdmin = true;
						SendFluentMessage(NewAdmin, "player", nextAdmin.Name);
					}
				}

				var disconnectPacket = new MemoryStream(5);
				disconnectPacket.WriteByte((byte)OrderType.Disconnect);
				disconnectPacket.Write(toDrop.PlayerIndex);
				DispatchServerOrdersToClients(disconnectPacket.ToArray(), toDrop.LastOrdersFrame + 1);

				if (gameInfo != null)
					foreach (var player in gameInfo.Players.Where(p => p.ClientIndex == toDrop.PlayerIndex))
						player.DisconnectFrame = toDrop.LastOrdersFrame + 1;

				// All clients have left: clean up
				if (!Conns.Any(c => c.Validated))
				{
					foreach (var t in serverTraits.WithInterface<INotifyServerEmpty>())
						t.ServerEmpty(this);

					// The next group starts from the host's settings, not the last admin's
					if (State == ServerState.WaitingPlayers)
					{
						ResetLobbyOptions();
						lobbyMinSpeed = null;
					}
				}

				if (Conns.Any(c => c.Validated) || Type == ServerType.Dedicated)
					SyncLobbyClients();

				if (Type != ServerType.Dedicated && dropClient.IsAdmin)
					Shutdown();
			}

			toDrop.Dispose();
		}

		/// <summary>The names of the human players (not spectators, not bots) who are still connected to the game.</summary>
		List<string> HumanPlayersConnected()
		{
			return Conns.Where(c => c.Validated)
				.Select(c => LobbyInfo.ClientWithIndex(c.PlayerIndex))
				.Where(c => c != null && !c.IsObserver)
				.Select(c => c.Name)
				.ToList();
		}

		/// <summary>
		/// Server.LastPlayerTimeLimit: says what the clock on a game with one human player left has to say, and when the
		/// limit is reached disconnects everyone who is still connected, each with the reason. With no connections left the
		/// game ends the way it does when the last person leaves: the replay is closed and the next lobby opens.
		/// </summary>
		void TickLastPlayerLimit()
		{
			if (lastPlayerLimit == null || !lastPlayerLimit.Running)
				return;

			var players = HumanPlayersConnected();
			var (message, end) = lastPlayerLimit.Tick(Game.RunTime, players.Count);
			if (message != null)
				SendMessage(message);

			if (!end)
				return;

			var connected = Conns.Where(c => c.Validated).ToList();
			Log.Write("server", $"Ending the game: {(players.Count == 1 ? $"one human player ({players[0]})" : "no human players")} " +
				$"for {lastPlayerLimit.LimitText} (Server.LastPlayerTimeLimit). " +
				$"Disconnecting {connected.Select(c => ClientName(c.PlayerIndex)).JoinWith(", ")}.");

			var reason = lastPlayerLimit.EndMessage(players.Count);
			foreach (var c in connected)
			{
				SendOrderTo(c, "ServerError", reason);
				DropClient(c);
			}
		}

		public void SyncLobbyInfo()
		{
			lock (LobbyInfo)
			{
				if (State == ServerState.WaitingPlayers) // Don't do this while the game is running, it breaks things!
					DispatchServerOrdersToClients(Order.FromTargetString("SyncInfo", LobbyInfo.Serialize(), true));

				foreach (var t in serverTraits.WithInterface<INotifySyncLobbyInfo>())
					t.LobbyInfoSynced(this);
			}
		}

		public void SyncLobbyClients()
		{
			if (State != ServerState.WaitingPlayers)
				return;

			lock (LobbyInfo)
			{
				// TODO: Only need to sync the specific client that has changed to avoid conflicts!
				var clientData = LobbyInfo.Clients.ConvertAll(client => client.Serialize());

				DispatchServerOrdersToClients(Order.FromTargetString("SyncLobbyClients", clientData.WriteToString(), true));

				foreach (var t in serverTraits.WithInterface<INotifySyncLobbyInfo>())
					t.LobbyInfoSynced(this);

				// The full LobbyInfo includes ping info, so we can delay the next partial ping update
				// TODO: Replace the special-case ping updates with more general LobbyInfo delta updates
				pingUpdated.Restart();
			}
		}

		public void SyncLobbySlots()
		{
			if (State != ServerState.WaitingPlayers)
				return;

			lock (LobbyInfo)
			{
				// TODO: Don't sync all the slots if just one changed!
				var slotData = LobbyInfo.Slots.Select(slot => slot.Value.Serialize()).ToList();

				DispatchServerOrdersToClients(Order.FromTargetString("SyncLobbySlots", slotData.WriteToString(), true));

				foreach (var t in serverTraits.WithInterface<INotifySyncLobbyInfo>())
					t.LobbyInfoSynced(this);
			}
		}

		public void SyncLobbyGlobalSettings()
		{
			if (State != ServerState.WaitingPlayers)
				return;

			lock (LobbyInfo)
			{
				var sessionData = new List<MiniYamlNode> { LobbyInfo.GlobalSettings.Serialize() };

				DispatchServerOrdersToClients(Order.FromTargetString("SyncLobbyGlobalSettings", sessionData.WriteToString(), true));

				foreach (var t in serverTraits.WithInterface<INotifySyncLobbyInfo>())
					t.LobbyInfoSynced(this);
			}
		}

		public void StartGame()
		{
			lock (LobbyInfo)
			{
				WriteLineWithTimeStamp(FluentProvider.GetMessage(GameStarted));

				// Drop any players who are not ready
				foreach (var c in Conns.Where(c => !c.Validated || GetClient(c).IsInvalid).ToArray())
				{
					SendOrderTo(c, "ServerError", YouWereKicked);
					DropClient(c);
				}

				// Enable game saves for singleplayer missions only
				// TODO: Enable for multiplayer (non-dedicated servers only) once the lobby UI has been created
				LobbyInfo.GlobalSettings.GameSavesEnabled = Type != ServerType.Dedicated && LobbyInfo.NonBotClients.Count() == 1;

				// Player list for win/loss tracking
				// HACK: NonCombatant and non-Playable players are set to null to simplify replay tracking
				// The null padding is needed to keep the player indexes in sync with world.Players on the clients
				// This will need to change if future code wants to use worldPlayers for other purposes
				var playerRandom = new MersenneTwister(LobbyInfo.GlobalSettings.RandomSeed);
				foreach (var cmpi in Map.WorldActorInfo.TraitInfos<ICreatePlayersInfo>())
					cmpi.CreateServerPlayers(Map, LobbyInfo, worldPlayers, playerRandom);

				gameInfo = new GameInformation()
				{
					Mod = Game.ModData.Manifest.Id,
					Version = Game.ModData.Manifest.Metadata.Version,
					MapUid = Map.Uid,
					MapTitle = Map.Title,
					StartTimeUtc = DateTime.UtcNow,
				};

				// Replay metadata should only include the playable players
				foreach (var p in worldPlayers)
					if (p != null)
						gameInfo.Players.Add(p);

				if (recorder != null)
					recorder.Metadata = new ReplayMetadata(gameInfo);

				SyncLobbyInfo();

				var gameSpeeds = Game.ModData.Manifest.Get<GameSpeeds>();
				var gameSpeedName = LobbyInfo.GlobalSettings.OptionOrDefault("gamespeed", gameSpeeds.DefaultSpeed);

				var gameSpeed = gameSpeeds.Speeds[gameSpeedName];

				orderBuffer = new OrderBuffer();
				orderBuffer.Start(gameSpeed, Conns.Where(c => c.Validated).Select(c => c.PlayerIndex));

				State = ServerState.GameStarted;

				if (Type == ServerType.Dedicated && Settings.LastPlayerTimeLimit > 0)
					lastPlayerLimit = new LastPlayerLimit(Settings.LastPlayerTimeLimit);

				if (IsMultiplayer)
					OrderLatency = gameSpeed.OrderLatency;

				if (GameSave == null && LobbyInfo.GlobalSettings.GameSavesEnabled)
					GameSave = new GameSave();

				var startGameData = "";
				if (GameSave != null)
				{
					GameSave.StartGame(LobbyInfo, Map);
					if (GameSave.LastOrdersFrame >= 0)
					{
						startGameData = new List<MiniYamlNode>()
						{
							new("SaveLastOrdersFrame", GameSave.LastOrdersFrame.ToStringInvariant()),
							new("SaveSyncFrame", GameSave.LastSyncFrame.ToStringInvariant())
						}.WriteToString();
					}
				}

				DispatchServerOrdersToClients(Order.FromTargetString("StartGame", startGameData, true));

				foreach (var t in serverTraits.WithInterface<IStartGame>())
					t.GameStarted(this);

				var firstFrame = 1;
				if (GameSave != null && GameSave.LastOrdersFrame >= 0)
				{
					GameSave.ParseOrders(LobbyInfo, (frame, client, data) =>
					{
						foreach (var c in Conns)
							if (c.Validated)
								DispatchOrdersToClient(c, client, frame, data);
					});

					firstFrame += GameSave.LastOrdersFrame;
				}

				// ReceiveOrders projects player orders into the future so that all players can
				// apply them on the same world tick.
				// Clients require every frame to have an orders packet associated with it, so we must
				// inject an empty packet for each frame that we are skipping forwards.
				// TODO: Replace static latency with a dynamic order buffering system
				var conns = Conns.Where(c => c.Validated).ToList();
				foreach (var from in conns)
				{
					for (var i = 0; i < OrderLatency; i++)
					{
						from.LastOrdersFrame = firstFrame + i;
						var frameData = CreateFrame(from.PlayerIndex, from.LastOrdersFrame, Array.Empty<byte>());
						foreach (var to in conns)
							DispatchFrameToClient(to, from.PlayerIndex, frameData);

						RecordOrder(from.LastOrdersFrame, Array.Empty<byte>(), from.PlayerIndex);
						GameSave?.DispatchOrders(from, from.LastOrdersFrame, Array.Empty<byte>());
					}
				}

				// In multiplayer games the server assigns orders to frames on its own clock from here on,
				// so that one client's late orders don't hold up everyone else
				var useDynamicNetcode = string.Equals(Settings.Netcode, "dynamic", StringComparison.OrdinalIgnoreCase);
				if (!useDynamicNetcode && !string.Equals(Settings.Netcode, "classic", StringComparison.OrdinalIgnoreCase))
				{
					Log.Write("server", $"Unknown Server.Netcode value '{Settings.Netcode}'; using 'dynamic'.");
					useDynamicNetcode = true;
				}

				Log.Write("server", $"Netcode: {(useDynamicNetcode ? "dynamic" : "classic")}.");

				if (IsMultiplayer && GameSave == null && useDynamicNetcode)
				{
					var validConns = Conns.Where(c => c.Validated).ToList();
					var spectators = validConns.Select(c => c.PlayerIndex)
						.Where(i => LobbyInfo.ClientWithIndex(i)?.IsObserver ?? false);
					string DescribeClient(int index) => LobbyInfo.ClientWithIndex(index)?.Name ?? $"client {index}";

					// The floor depends on how many play (bots run on the players' computers and need none of their own)
					var players = validConns.Count(c => LobbyInfo.ClientWithIndex(c.PlayerIndex) is { IsObserver: false });
					var minGameSpeed = FloorFor(players);
					var floorNote = players < FrameScheduler.MinPlayersForFloor
						? $"none ({players} players: the floor needs {FrameScheduler.MinPlayersForFloor})"
						: $"{(minGameSpeed > 0 ? $"{minGameSpeed}%" : "none")} ({players} players{(lobbyMinSpeed.HasValue ? ", set by the admin" : "")})";
					Log.Write("server", $"Minimum game speed for this game: {floorNote}.");

					frameScheduler = new FrameScheduler(gameSpeed.Timestep, LobbyInfo.GlobalSettings.NetFrameInterval,
						firstFrame + OrderLatency, validConns.Select(c => c.PlayerIndex), Settings.MaxPlayerLag,
						DescribeClient, message => Log.Write("server", message), spectators, minGameSpeed,
						Settings.MaxPlayerBuffer, Settings.MaxCatchUpSpeed, Settings.MaxWaitForStalledPlayer, Settings.StartDelay);

					if (Settings.PaceLog && Type == ServerType.Dedicated)
						frameScheduler.Trace = OpenPaceLog();

					var voteKickSlowest = Settings.VoteKickSlowest && Settings.EnableVoteKick;
					if (voteKickSlowest)
						slowestPlayerVote = new SlowestPlayerVote(this);

					if (Settings.AnnounceGameSpeed)
						speedAnnouncer = new GameSpeedAnnouncer(Settings.NameSlowestPlayer,
							voteKickSlowest ? $"Type {SlowestPlayerVote.Command} to vote to kick the slowest player." : null, DescribeClient);
				}
			}
		}

		public bool InterpretCommand(string command, Connection conn)
		{
			foreach (var t in serverTraits.WithInterface<IInterpretCommand>())
				if (t.InterpretCommand(this, conn, GetClient(conn), command))
					return true;

			return false;
		}

		public ConnectionTarget GetEndpointForLocalConnection()
		{
			var endpoints = new List<DnsEndPoint>();
			foreach (var listener in listeners)
			{
				var endpoint = (IPEndPoint)listener.LocalEndpoint;
				if (IPAddress.IPv6Any.Equals(endpoint.Address))
					endpoints.Add(new DnsEndPoint(IPAddress.IPv6Loopback.ToString(), endpoint.Port));
				else if (IPAddress.Any.Equals(endpoint.Address))
					endpoints.Add(new DnsEndPoint(IPAddress.Loopback.ToString(), endpoint.Port));
				else
					endpoints.Add(new DnsEndPoint(endpoint.Address.ToString(), endpoint.Port));
			}

			return new ConnectionTarget(endpoints);
		}

		public bool MapIsUnknown(string uid)
		{
			if (string.IsNullOrEmpty(uid))
				return true;

			var status = ModData.MapCache[uid].Status;
			return status != MapStatus.Available && status != MapStatus.DownloadAvailable;
		}

		public bool MapIsKnown(string uid)
		{
			if (string.IsNullOrEmpty(uid))
				return false;

			if (MapPool != null && !MapPool.Contains(uid))
				return false;

			var status = ModData.MapCache[uid].Status;
			return status == MapStatus.Available || status == MapStatus.DownloadAvailable;
		}

		interface IServerEvent { void Invoke(Server server); }

		sealed class ConnectionConnectEvent : IServerEvent
		{
			readonly Socket socket;
			public ConnectionConnectEvent(Socket socket)
			{
				this.socket = socket;
			}

			void IServerEvent.Invoke(Server server)
			{
				server.AcceptConnection(socket);
			}
		}

		sealed class ConnectionDisconnectEvent : IServerEvent
		{
			readonly Connection connection;
			public ConnectionDisconnectEvent(Connection connection)
			{
				this.connection = connection;
			}

			void IServerEvent.Invoke(Server server)
			{
				server.DropClient(connection);
			}
		}

		sealed class ConnectionPacketEvent : IServerEvent
		{
			readonly Connection connection;
			readonly int frame;
			readonly byte[] data;

			public ConnectionPacketEvent(Connection connection, int frame, byte[] data)
			{
				this.connection = connection;
				this.frame = frame;
				this.data = data;
			}

			void IServerEvent.Invoke(Server server)
			{
				server.ReceiveOrders(connection, frame, data);
			}
		}

		sealed class ConnectionPingEvent : IServerEvent
		{
			readonly Connection connection;
			readonly int[] pingHistory;
			readonly byte queueLength;

			public ConnectionPingEvent(Connection connection, int[] pingHistory, byte queueLength)
			{
				this.connection = connection;
				this.pingHistory = pingHistory;
				this.queueLength = queueLength;
			}

			void IServerEvent.Invoke(Server server)
			{
				server.ReceivePing(connection, pingHistory);
				server.orderBuffer?.ReceiveQueueLength(connection.PlayerIndex, queueLength);
				server.frameScheduler?.ReceivePing(connection.PlayerIndex, pingHistory, Game.RunTime, queueLength);
			}
		}

		sealed class CallbackEvent : IServerEvent
		{
			readonly Action action;

			public CallbackEvent(Action action)
			{
				this.action = action;
			}

			void IServerEvent.Invoke(Server server)
			{
				action();
			}
		}
	}
}
