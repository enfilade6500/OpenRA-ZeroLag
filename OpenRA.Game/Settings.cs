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
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OpenRA.Primitives;

namespace OpenRA
{
	public enum MouseScrollType { Disabled, Standard, Inverted, Joystick }
	public enum StatusBarsType { Standard, DamageShow, AlwaysShow }
	public enum TargetLinesType { Disabled, Manual, Automatic }

	[Flags]
	public enum MPGameFilters
	{
		None = 0,
		Waiting = 1,
		Empty = 2,
		Protected = 4,
		Started = 8,
		Incompatible = 16
	}

	[Flags]
	public enum TextNotificationPoolFilters
	{
		None = 0,
		Feedback = 1,
		Transients = 2
	}

	public enum WorldViewport { Native, Close, Medium, Far }

	public class ServerSettings
	{
		[Desc("Sets the server name.")]
		public string Name = "";

		[Desc("Sets the internal port.")]
		public int ListenPort = 1234;

		[Desc("Reports the game to the master server list.")]
		public bool AdvertiseOnline = true;

		[Desc("Locks the game with a password.")]
		public string Password = "";

		[Desc("Allow users to search UPnP/NAT-PMP enabled devices for automatic port forwarding.")]
		public bool DiscoverNatDevices = false;

		[Desc("Time in seconds for UPnP/NAT-PMP mappings to last.")]
		public int NatPortMappingLifetime = 36000;

		[Desc("Starts the game with a default map. Input as hash that can be obtained by the utility.")]
		public string Map = null;

		[Desc("Takes a comma separated list of IP addresses that are not allowed to join.")]
		public string[] Ban = Array.Empty<string>();

		[Desc("For dedicated servers only, allow anonymous clients to join.")]
		public bool RequireAuthentication = false;

		[Desc("For dedicated servers only, if non-empty, only allow authenticated players with these profile IDs to join.")]
		public int[] ProfileIDWhitelist = Array.Empty<int>();

		[Desc("For dedicated servers only, if non-empty, always reject players with these user IDs from joining.")]
		public int[] ProfileIDBlacklist = Array.Empty<int>();

		[Desc("For dedicated servers only, controls whether a game can be started with just one human player in the lobby.")]
		public bool EnableSingleplayer = false;

		[Desc("Query map information from the Resource Center if they are not available locally.")]
		public bool QueryMapRepository = true;

		[Desc("Enable client-side report generation to help debug desync errors.")]
		public bool EnableSyncReports = false;

		[Desc("Sets the timestamp format. Defaults to the ISO 8601 standard.")]
		public string TimestampFormat = "yyyy-MM-ddTHH:mm:ss";

		[Desc("Allow clients to see anonymised IPs for other clients.")]
		public bool ShareAnonymizedIPs = true;

		[Desc("Allow clients to see the country of other clients.")]
		public bool EnableGeoIP = true;

		[Desc("For dedicated servers only, save replays for all games played.")]
		public bool RecordReplays = false;

		[Desc("Multiplayer games: the order scheduling mode. \"dynamic\" (default) applies each client's orders on the " +
			"server's own clock, so one player's slow or unreliable connection only delays that player. \"classic\" uses " +
			"the original fixed-latency scheme, where every player waits for the slowest connection.")]
		public string Netcode = "dynamic";

		[Desc("Multiplayer games: the game is never slowed down below this percentage of normal speed to accommodate a " +
			"player whose computer can't keep up; a player who would need it slower is left to fall behind on their own " +
			"instead, and catches back up if their computer recovers. The floor for games with more players is set by " +
			"MinGameSpeedByPlayers; the lobby admin can set it for one game with !minspeed. With fewer than three players " +
			"there is no floor. 0 means no floor at all: as in the original game, the game follows the slowest player's " +
			"computer however slow it is, smoothly rather than stuttering. Players see the speed with !speed and, if the " +
			"host enables VoteKickSlowest, vote with !kickslow.")]
		public int MinGameSpeed = 85;

		[Desc("Multiplayer games: lower floors for games with more players, as players:percent pairs; the floor for a game " +
			"is the entry with the most players not above the number of players in the game, or MinGameSpeed below the " +
			"smallest entry. The default is 85% (MinGameSpeed) up to nine players, 80% from ten, 75% from twelve and 72% " +
			"from fourteen: bigger games mean bigger maps and more computers, and leaving players behind costs the game " +
			"more. Empty: MinGameSpeed for every game.")]
		public string[] MinGameSpeedByPlayers = { "10:80", "12:75", "14:72" };

		[Desc("Multiplayer games: how far behind (in milliseconds) a player whose computer can't keep up may fall " +
			"before the game is slowed down for everyone. While behind, only that player's orders take longer to take effect, " +
			"so temporary dips (big battles) usually never touch the other players. 0 slows the game down for everyone " +
			"as soon as a player can't keep up.")]
		public int MaxPlayerLag = 3000;

		[Desc("Multiplayer games: the largest buffer (in milliseconds) the server builds for a player whose connection drops " +
			"out, so that their game keeps running through dropouts of up to that length. The cost is that player's own " +
			"input delay, which grows by the same amount; nobody else is affected. The buffer shrinks again while the " +
			"connection is quiet, and the player can turn it off or set it by hand with !buffer. 0 (the default) builds " +
			"none: players who prefer a smooth game to a prompt one can ask for one with !buffer 1.5. Players who tried " +
			"the automatic buffer turned it off: a dropout that freezes their own game for a moment bothers them less " +
			"than every command taking a second longer.")]
		public int MaxPlayerBuffer = 0;

		[Desc("Multiplayer games: the fastest speed, as a percentage of normal, that a player who has fallen well behind " +
			"(after a dropout, or after being left behind by MinGameSpeed) is asked to run at to catch up. Players slightly " +
			"behind are always asked for less; the real limit is what their computer can do.")]
		public int MaxCatchUpSpeed = 400;

		[Desc("Multiplayer games: the longest the game pauses for everyone (in milliseconds) when a player who was keeping up " +
			"stops responding, before continuing without them; if they come back they catch up. The pause only starts once " +
			"the player has been silent for a few seconds. 0 never pauses the game for anyone.")]
		public int MaxWaitForStalledPlayer = 3000;

		[Desc("Multiplayer games: how long (in milliseconds) the game waits after the last player has finished loading before " +
			"it starts. The players who loaded first have been drawing the frozen map meanwhile, which gets their graphics " +
			"warmed up; this gives the last one the same chance, instead of their first seconds counting as a slow computer.")]
		public int StartDelay = 2000;

		[Desc("Multiplayer games: ZeroLag's lines in the game chat: the player whose computer slows the game down is " +
			"told so privately, once, with what to try; everyone is told when a player is left behind by the speed " +
			"floor and when the game stops waiting for a player who stopped responding. Players can hide them with " +
			"!quiet. False: none of these (the server log still has everything).")]
		public bool AnnounceGameSpeed = true;

		[Desc("Multiplayer games: also tell everyone each time the game is slowed down and when it is back to full " +
			"speed (at most one line every 30 seconds). False: only players who type !speed on are told; everyone can " +
			"ask with !speed.")]
		public bool AnnounceSpeedChanges = false;

		[Desc("Multiplayer games: name the player whose computer the game is being slowed down for in the game chat.")]
		public bool NameSlowestPlayer = false;

		[Desc("Multiplayer games: let players vote, by typing !kickslow in the chat, to kick whichever player the game is " +
			"currently being slowed down for, without needing to know who it is. Uses the same majority, timeout and " +
			"cooldown rules as the normal vote kick, and requires EnableVoteKick.")]
		public bool VoteKickSlowest = false;

		[Desc("Tell each player, when they join the lobby, in one line, that !help lists this server's special commands " +
			"and settings. Sent after the message of the day (motd.txt).")]
		public bool ZeroLagNotice = true;

		[Desc("Print the map's briefing text (its MissionData Briefing) in the lobby chat when the map is chosen and to " +
			"each player who joins, as the stock server does. Off by default: maps use it for change logs that push the " +
			"chat off the screen. The lobby says that the map has a description and that !map prints it.")]
		public bool ShowMapBriefing = false;

		[Desc("Lobby options this server prefers, as id=value pairs: by default explored=True, reusable-engineers=True, " +
			"bounty=True; others, e.g. startingcash=10000, gamespeed=faster. Each is applied to every map that offers the " +
			"option and does not lock it, in place of the map's own default, as if the lobby admin had set it; the admin " +
			"can still change it. 'none' leaves every map's own defaults alone. " +
			"The ids are the options' own: explored, fog, shortgame, crates, creeps, allybuild, buildradius, startingcash, " +
			"startingunits, techlevel, gamespeed, timelimit, and in Red Alert bounty, factundeploy, reusable-engineers.")]
		public string[] LobbyOptions = { "explored=True", "reusable-engineers=True", "bounty=True" };

		[Desc("Dedicated servers: minutes a game may go on once it is down to one human player, after which the server " +
			"ends it by disconnecting whoever is still connected, with the reason, and opens its next lobby. A server is " +
			"occupied for as long as one person leaves a finished game open. The clock starts when a human player's " +
			"leaving brings the game down to one human player, or to none with spectators still watching; spectators and " +
			"bots do not count, and a game that began with a single human player is not timed until that player leaves. " +
			"Those still connected are told the limit and the time left 5 minutes in and again 5 minutes before the end. " +
			"0: no limit.")]
		public int LastPlayerTimeLimit = 20;

		[Desc("Dedicated servers, multiplayer games: write Logs/zerolag-pace.log, one line per player per second with " +
			"what the server measures about the player's progress (frames behind, of which in flight and backlog, " +
			"milliseconds behind, the speed asked of them) next to what the player's own game reports in its ping " +
			"replies (frames received but not yet run). A few megabytes per hour of a full game; nothing is decided from it. " +
			"Off by default: it is for studying the netcode, and the server log already has every slowdown and its cause.")]
		public bool PaceLog = false;

		[Desc("Multiplayer games: whether !speed also tells players when the server itself is not keeping up (frames " +
			"closing late, scheduled time lost, packets waiting in its queue: what an overloaded host looks like). " +
			"\"off\" (default): never; the server log still records it. \"admins\": only the lobby admin is told. " +
			"\"on\": everyone who asks. Players are never told unprompted.")]
		public string ReportServerSpeed = "off";

		[Desc("For dedicated servers only, treat maps that fail the lint checks as invalid.")]
		public bool EnableLintChecks = true;

		[Desc("For dedicated servers only, a comma separated list of map uids that are allowed to be used.")]
		public string[] MapPool = Array.Empty<string>();

		[Desc("Delay in milliseconds before newly joined players can send chat messages.")]
		public int FloodLimitJoinCooldown = 5000;

		[Desc("Amount of milliseconds player chat messages are tracked for.")]
		public int FloodLimitInterval = 5000;

		[Desc("Amount of chat messages per FloodLimitInterval a players can send before flood is detected.")]
		public int FloodLimitMessageCount = 5;

		[Desc("Delay in milliseconds before players can send chat messages after flood was detected.")]
		public int FloodLimitCooldown = 15000;

		[Desc("Can players vote to kick other players?")]
		public bool EnableVoteKick = true;

		[Desc("After how much time in miliseconds should the vote kick fail after idling?")]
		public int VoteKickTimer = 30000;

		[Desc("If a vote kick was unsuccessful for how long should the player who started the vote not be able to start new votes?")]
		public int VoteKickerCooldown = 120000;

		public ServerSettings Clone()
		{
			return (ServerSettings)MemberwiseClone();
		}
	}

	public class DebugSettings
	{
		[Desc("Display average FPS and tick/render times")]
		public bool PerfText = false;

		[Desc("Display a graph with various profiling traces")]
		public bool PerfGraph = false;

		[Desc("Number of samples to average over when calculating tick and render times.")]
		public int Samples = 25;

		[Desc("Check whether a newer version is available online.")]
		public bool CheckVersion = true;

		[Desc("Allow the collection of anonymous data such as Operating System, .NET runtime, OpenGL version and language settings.")]
		public bool SendSystemInformation = true;

		[Desc("Version of sysinfo that the player last opted in or out of.")]
		public int SystemInformationVersionPrompt = 0;

		[Desc("Sysinfo anonymous user identifier.")]
		public string UUID = Guid.NewGuid().ToString();

		[Desc("Enable hidden developer settings in the Advanced settings tab.")]
		public bool DisplayDeveloperSettings = false;

		[Desc("Display bot debug messages in the game chat.")]
		public bool BotDebug = false;

		[Desc("Display Lua debug messages in the game chat.")]
		public bool LuaDebug = false;

		[Desc("Enable the chat field during replays to allow use of console commands.")]
		public bool EnableDebugCommandsInReplays = false;

		[Desc("Enable perf.log output for traits, activities and effects.")]
		public bool EnableSimulationPerfLogging = false;

		[Desc("Amount of time required for triggering perf.log output.")]
		public float LongTickThresholdMs = 1;

		[Desc("Throw an exception if the world sync hash changes while evaluating user input.")]
		public bool SyncCheckUnsyncedCode = false;

		[Desc("Throw an exception if the world sync hash changes while evaluating BotModules.")]
		public bool SyncCheckBotModuleCode = false;
	}

	public class GraphicSettings
	{
		[Desc("This can be set to Windowed, Fullscreen or PseudoFullscreen.")]
		public WindowMode Mode = WindowMode.PseudoFullscreen;

		[Desc("Enable VSync.")]
		public bool VSync = true;

		[Desc("Screen resolution in fullscreen mode.")]
		public int2 FullscreenSize = new(0, 0);

		[Desc("Screen resolution in windowed mode.")]
		public int2 WindowedSize = new(1024, 768);

		public bool CursorDouble = false;
		public WorldViewport ViewportDistance = WorldViewport.Medium;
		public float UIScale = 1;

		[Desc("Add a frame rate limiter.")]
		public bool CapFramerate = false;

		[Desc("At which frames per second to cap the framerate.")]
		public int MaxFramerate = 60;

		[Desc("Set a frame rate limit of 1 render frame per game simulation frame (overrides CapFramerate/MaxFramerate).")]
		public bool CapFramerateToGameFps = false;

		[Desc("Disable the OpenGL debug message callback feature.")]
		public bool DisableGLDebugMessageCallback = false;

		[Desc("Disable operating-system provided cursor rendering.")]
		public bool DisableHardwareCursors = false;

		[Desc("Display index to use in a multi-monitor fullscreen setup.")]
		public int VideoDisplay = 0;

		[Desc("Preferred OpenGL profile to use.",
			"Modern: OpenGL Core Profile 3.2 or greater.",
			"Embedded: OpenGL ES 3.0 or greater.",
			"Legacy: OpenGL 2.1 with framebuffer_object extension (requires DisableLegacyGL: False)",
			"Automatic: Use the first supported profile.")]
		public GLProfile GLProfile = GLProfile.Automatic;

		public int BatchSize = 8192;
		public int SheetSize = 2048;
	}

	public class SoundSettings
	{
		public float SoundVolume = 0.5f;
		public float MusicVolume = 0.5f;
		public float VideoVolume = 0.5f;

		public bool Shuffle = false;
		public bool Repeat = false;

		public string Device = null;

		public bool CashTicks = true;
		public bool Mute = false;
		public bool MuteBackgroundMusic = false;
	}

	public class PlayerSettings
	{
		[Desc("Sets the player nickname.")]
		public string Name = "Commander";
		public Color Color = Color.FromArgb(200, 32, 32);
		public string LastServer = "localhost:1234";
		public Color[] CustomColors = Array.Empty<Color>();
	}

	public class GameSettings
	{
		public string Platform = "Default";

		public bool ViewportEdgeScroll = true;
		public int ViewportEdgeScrollMargin = 5;

		public bool LockMouseWindow = false;
		public MouseScrollType MouseScroll = MouseScrollType.Joystick;
		public MouseButtonPreference MouseButtonPreference = new();
		public float ViewportEdgeScrollStep = 30f;
		public float UIScrollSpeed = 50f;
		public float ZoomSpeed = 0.04f;
		public int SelectionDeadzone = 24;
		public int MouseScrollDeadzone = 8;

		public bool UseClassicMouseStyle = false;
		public bool UseAlternateScrollButton = false;

		public bool HideReplayChat = false;

		public StatusBarsType StatusBars = StatusBarsType.Standard;
		public TargetLinesType TargetLines = TargetLinesType.Manual;
		public bool UsePlayerStanceColors = false;

		public bool AllowDownloading = true;

		[Desc("Filename of the authentication profile to use.")]
		public string AuthProfile = "player.oraid";

		public Modifiers ZoomModifier = Modifiers.None;

		public bool FetchNews = true;

		[Desc("Version of introduction prompt that the player last viewed.")]
		public int IntroductionPromptVersion = 0;

		public MPGameFilters MPGameFilters = MPGameFilters.Waiting | MPGameFilters.Empty | MPGameFilters.Protected | MPGameFilters.Started;

		public bool PauseShellmap = false;

		[Desc("Allow mods to enable the Discord service that can interact with a local Discord client.")]
		public bool EnableDiscordService = true;

		public TextNotificationPoolFilters TextNotificationPoolFilters = TextNotificationPoolFilters.Feedback | TextNotificationPoolFilters.Transients;
	}

	public class Settings
	{
		readonly string settingsFile;

		public readonly PlayerSettings Player = new();
		public readonly GameSettings Game = new();
		public readonly SoundSettings Sound = new();
		public readonly GraphicSettings Graphics = new();
		public readonly ServerSettings Server = new();
		public readonly DebugSettings Debug = new();
		internal Dictionary<string, Hotkey> Keys = new();

		public readonly Dictionary<string, object> Sections;

		// A direct clone of the file loaded from disk.
		// Any changed settings will be merged over this on save,
		// allowing us to persist any unknown configuration keys
		readonly List<MiniYamlNode> yamlCache = new();

		public Settings(string file, Arguments args)
		{
			settingsFile = file;
			Sections = new Dictionary<string, object>()
			{
				{ "Player", Player },
				{ "Game", Game },
				{ "Sound", Sound },
				{ "Graphics", Graphics },
				{ "Server", Server },
				{ "Debug", Debug },
			};

			// Override fieldloader to ignore invalid entries
			var err1 = FieldLoader.UnknownFieldAction;
			var err2 = FieldLoader.InvalidValueAction;
			try
			{
				FieldLoader.UnknownFieldAction = (s, f) => Console.WriteLine($"Ignoring unknown field `{s}` on `{f.Name}`");

				if (File.Exists(settingsFile))
				{
					yamlCache = MiniYaml.FromFile(settingsFile, false);
					foreach (var yamlSection in yamlCache)
					{
						if (yamlSection.Key != null && Sections.TryGetValue(yamlSection.Key, out var settingsSection))
							LoadSectionYaml(yamlSection.Value, settingsSection);
					}

					var keysNode = yamlCache.FirstOrDefault(n => n.Key == "Keys");
					if (keysNode != null)
						foreach (var node in keysNode.Value.Nodes)
							if (node.Key != null)
								Keys[node.Key] = FieldLoader.GetValue<Hotkey>(node.Key, node.Value.Value);
				}

				// Override with commandline args
				foreach (var kv in Sections)
					foreach (var f in kv.Value.GetType().GetFields())
						if (args.Contains(kv.Key + "." + f.Name))
							FieldLoader.LoadField(kv.Value, f.Name, args.GetValue(kv.Key + "." + f.Name, ""));
			}
			finally
			{
				FieldLoader.UnknownFieldAction = err1;
				FieldLoader.InvalidValueAction = err2;
			}
		}

		public void Save()
		{
			var yamlCacheBuilder = yamlCache.ConvertAll(n => new MiniYamlNodeBuilder(n));
			foreach (var kv in Sections)
			{
				var sectionYaml = yamlCacheBuilder.FirstOrDefault(x => x.Key == kv.Key);
				if (sectionYaml == null)
				{
					sectionYaml = new MiniYamlNodeBuilder(kv.Key, new MiniYamlBuilder(""));
					yamlCacheBuilder.Add(sectionYaml);
				}

				var defaultValues = Activator.CreateInstance(kv.Value.GetType());
				var fields = FieldLoader.GetTypeLoadInfo(kv.Value.GetType());
				foreach (var fli in fields)
				{
					var serialized = FieldSaver.FormatValue(kv.Value, fli.Field);
					var defaultSerialized = FieldSaver.FormatValue(defaultValues, fli.Field);

					// Fields with their default value are not saved in the settings yaml
					// Make sure that we erase any previously defined custom values
					if (serialized == defaultSerialized)
						sectionYaml.Value.Nodes.RemoveAll(n => n.Key == fli.YamlName);
					else
					{
						// Update or add the custom value
						var fieldYaml = sectionYaml.Value.NodeWithKeyOrDefault(fli.YamlName);
						if (fieldYaml != null)
							fieldYaml.Value.Value = serialized;
						else
							sectionYaml.Value.Nodes.Add(new MiniYamlNodeBuilder(fli.YamlName, new MiniYamlBuilder(serialized)));
					}
				}
			}

			var keysYaml = yamlCacheBuilder.FirstOrDefault(x => x.Key == "Keys");
			if (keysYaml == null)
			{
				keysYaml = new MiniYamlNodeBuilder("Keys", new MiniYamlBuilder(""));
				yamlCacheBuilder.Add(keysYaml);
			}

			keysYaml.Value.Nodes.Clear();
			foreach (var kv in Keys)
				keysYaml.Value.Nodes.Add(new MiniYamlNodeBuilder(kv.Key, FieldSaver.FormatValue(kv.Value)));

			yamlCacheBuilder.WriteToFile(settingsFile);
			yamlCache.Clear();
			yamlCache.AddRange(yamlCacheBuilder.Select(n => n.Build()));
		}

		static string SanitizedName(string dirty)
		{
			if (string.IsNullOrEmpty(dirty))
				return null;

			var clean = dirty;

			// reserved characters for MiniYAML and JSON
			var disallowedChars = new char[] { '#', '@', ':', '\n', '\t', '[', ']', '{', '}', '<', '>', '"', '`' };
			foreach (var disallowedChar in disallowedChars)
				clean = clean.Replace(disallowedChar.ToString(), string.Empty);

			return clean;
		}

		public string SanitizedServerName(string dirty)
		{
			var clean = SanitizedName(dirty);
			if (string.IsNullOrWhiteSpace(clean))
				return $"{SanitizedPlayerName(Player.Name)}'s Game";
			else
				return clean;
		}

		public static string SanitizedPlayerName(string dirty)
		{
			var forbiddenNames = new string[] { "Open", "Closed" };

			var clean = SanitizedName(dirty);

			if (string.IsNullOrWhiteSpace(clean) || forbiddenNames.Contains(clean))
				clean = new PlayerSettings().Name;

			// avoid UI glitches
			if (clean.Length > 16)
				clean = clean[..16];

			return clean;
		}

		static void LoadSectionYaml(MiniYaml yaml, object section)
		{
			var defaults = Activator.CreateInstance(section.GetType());
			FieldLoader.InvalidValueAction = (s, t, f) =>
			{
				var ret = defaults.GetType().GetField(f).GetValue(defaults);
				Console.WriteLine($"FieldLoader: Cannot parse `{s}` into `{f}:{t.Name}`; substituting default `{ret}`");
				return ret;
			};

			FieldLoader.Load(section, yaml);
		}
	}
}
