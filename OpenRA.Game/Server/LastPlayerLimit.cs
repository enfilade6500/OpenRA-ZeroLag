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

namespace OpenRA.Server
{
	/// <summary>
	/// Server.LastPlayerTimeLimit: how long a game may go on once it is down to one human player.
	///
	/// A dedicated server starts its next lobby only when a started game has no connections left, so one person
	/// who leaves a finished game open keeps the server occupied for as long as their window stays open, which
	/// has been as long as 20 hours (NETCODE.md has the numbers).
	///
	/// The clock starts when a human player's leaving brings a game down to one human player, or to none with
	/// spectators still watching. Spectators and bots do not count as players, and a game that began with a single
	/// human player is not timed until that player leaves. Five minutes in, whoever is still connected is told the
	/// limit and the time that remains (nobody is told before that: most people leave a finished game within a
	/// minute), and again five minutes before the end. Then the server disconnects everyone with the reason, which
	/// ends the game the usual way: the replay is closed and the next lobby opens.
	///
	/// This class is the clock and the wording; the server tells it who left and does what it says.
	/// </summary>
	public sealed class LastPlayerLimit
	{
		const long Minute = 60000;

		// The first notice goes out this long after the clock started, and the last this long before the end.
		// Shorter limits drop the first notice (10 minutes or less) and shorten the lead of the last (5 minutes or less).
		const int NoticeAfterMinutes = 5;
		const int WarningLeadMinutes = 5;

		readonly long limitMs;
		readonly long noticeAtMs;
		readonly long warningAtMs;

		long startedAt = -1;
		bool noticeSent;
		bool warningSent;
		bool ended;

		public LastPlayerLimit(int limitMinutes)
		{
			LimitMinutes = limitMinutes;
			limitMs = limitMinutes * Minute;

			var lead = limitMinutes > WarningLeadMinutes ? WarningLeadMinutes : limitMinutes > 1 ? 1 : 0;
			warningAtMs = lead > 0 ? limitMs - lead * Minute : -1;
			noticeAtMs = limitMinutes > NoticeAfterMinutes + WarningLeadMinutes ? NoticeAfterMinutes * Minute : -1;
		}

		public int LimitMinutes { get; }

		/// <summary>The limit in words: "20 minutes".</summary>
		public string LimitText => Minutes(LimitMinutes);

		/// <summary>The clock is running: the game is down to one human player or none.</summary>
		public bool Running => startedAt >= 0;

		/// <summary>
		/// A human player has left the game and humanPlayers of them are still connected. Starts the clock if that is
		/// one or none and it is not running yet; returns whether it started now.
		/// </summary>
		public bool PlayerLeft(long now, int humanPlayers)
		{
			if (startedAt >= 0 || humanPlayers > 1)
				return false;

			startedAt = now;
			return true;
		}

		/// <summary>
		/// To be called about once a second while the game runs. Message, when not null, is a line for everyone still
		/// connected; End is true once, when the limit is reached and the server is to disconnect them.
		/// </summary>
		public (string Message, bool End) Tick(long now, int humanPlayers)
		{
			if (startedAt < 0 || ended)
				return (null, false);

			var elapsed = now - startedAt;
			if (elapsed >= limitMs)
			{
				ended = true;
				return (null, true);
			}

			// A server that was held up past both moments says the later thing once, with the time that is really left
			var due = false;
			if (warningAtMs >= 0 && elapsed >= warningAtMs && !warningSent)
				due = warningSent = noticeSent = true;
			else if (noticeAtMs >= 0 && elapsed >= noticeAtMs && !noticeSent)
				due = noticeSent = true;

			if (!due)
				return (null, false);

			var remaining = (int)((limitMs - elapsed + Minute - 1) / Minute);
			return ($"{Situation(humanPlayers)} The server ends such a game after {Minutes(LimitMinutes)}: " +
				$"{Minutes(remaining)} {(remaining == 1 ? "remains" : "remain")}.", false);
		}

		/// <summary>What each person still connected is told as the server disconnects them.</summary>
		public string EndMessage(int humanPlayers)
		{
			return $"The server ended this game: it had {(humanPlayers == 1 ? "one player" : "no players")} left for " +
				$"{Minutes(LimitMinutes)}, the limit on this server.";
		}

		static string Situation(int humanPlayers)
		{
			return humanPlayers == 1 ? "Only one player is left in this game." : "No players are left in this game.";
		}

		static string Minutes(int minutes)
		{
			return minutes == 1 ? "1 minute" : minutes + " minutes";
		}
	}
}
