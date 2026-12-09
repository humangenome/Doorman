namespace Doorman.Core
{
    public enum InviteVerdict
    {
        /// <summary>Let the player in.</summary>
        Allow,

        /// <summary>Steam has not confirmed who this is yet. Ask again shortly.</summary>
        Wait,

        /// <summary>Not on the invited list: disconnect with the plain reason.</summary>
        TurnAway
    }

    /// <summary>What the server knows about one connection at the moment of asking.</summary>
    public struct ConnectionIdentity
    {
        /// <summary>The server's own hidden player, never a real person.</summary>
        public bool IsLoopback;

        /// <summary>The Steam ID that Steam itself confirmed (empty until it has).</summary>
        public string ConfirmedSteamId;

        /// <summary>The Steam ID the player's own game reported. Not proof.</summary>
        public string ReportedSteamId;

        /// <summary>True when this server makes Steam confirm every player (the mod's Steam authentication is on).</summary>
        public bool ServerConfirmsIdentity;

        /// <summary>True once the mod has finished letting the player in.</summary>
        public bool JoinFinished;

        /// <summary>Seconds since the whitelist first looked at this connection.</summary>
        public double WaitedSeconds;

        /// <summary>The mod's own limit for one Steam check (authTimeoutSeconds). Sets the longest wait with or without the check.</summary>
        public int SteamCheckSeconds;
    }

    /// <summary>
    /// The one decision behind "invited players only". Kept free of game code so it can be tested
    /// without a game: nobody may join the test server, so this function is where the proof is.
    /// </summary>
    public static class InviteGate
    {
        /// <summary>The lowest personal Steam ID (account 1).</summary>
        public const string LowestSteamId64 = "76561197960265729";

        /// <summary>The highest personal Steam ID (account 4294967295).</summary>
        public const string HighestSteamId64 = "76561202255233023";

        /// <summary>
        /// A personal Steam account's ID as the mod writes it: exactly 17 ASCII digits, from
        /// 76561197960265729 to 76561202255233023. Today's IDs all start 7656119; newer accounts
        /// will start 7656120, so the check is the whole range, not the first digits.
        /// </summary>
        public static bool IsSteamId64(string value)
        {
            if (value == null || value.Length != 17)
            {
                return false;
            }

            for (int i = 0; i < value.Length; i++)
            {
                if (value[i] < '0' || value[i] > '9')
                {
                    return false;
                }
            }

            // Same length, digits only: comparing the text is comparing the numbers.
            return string.CompareOrdinal(value, LowestSteamId64) >= 0
                && string.CompareOrdinal(value, HighestSteamId64) <= 0;
        }

        public static InviteVerdict Decide(AddonConfig config, ConnectionIdentity who)
        {
            if (config == null || !config.InvitedOnlyEnabled)
            {
                return InviteVerdict.Allow;
            }

            if (who.IsLoopback)
            {
                return InviteVerdict.Allow;
            }

            // Steam's own word comes first, and is the only thing trusted when the server asks for it.
            if (IsSteamId64(who.ConfirmedSteamId))
            {
                return config.InvitedSteamIds.Contains(who.ConfirmedSteamId) ? InviteVerdict.Allow : InviteVerdict.TurnAway;
            }

            if (who.ServerConfirmsIdentity)
            {
                // Still in the Steam check. The mod starts its limit again each time the player's game says
                // hello, so a game that keeps saying it would never be decided: the wait has its own end.
                // A player who is somehow all the way in with no confirmed ID is not let stay.
                return WaitIsOver(who) ? InviteVerdict.TurnAway : InviteVerdict.Wait;
            }

            // A server that does not ask Steam: the reported ID is all there is (and a player can fake it).
            if (IsSteamId64(who.ReportedSteamId))
            {
                return config.InvitedSteamIds.Contains(who.ReportedSteamId) ? InviteVerdict.Allow : InviteVerdict.TurnAway;
            }

            // Nothing reported yet. The same end to the wait as above: a connection that never says who it is
            // is not left open for ever.
            return WaitIsOver(who) ? InviteVerdict.TurnAway : InviteVerdict.Wait;
        }

        private static bool WaitIsOver(ConnectionIdentity who)
        {
            return who.JoinFinished || who.WaitedSeconds >= LongestWaitSeconds(who.SteamCheckSeconds);
        }

        /// <summary>
        /// The longest a connection waits without an ID the whitelist can use, with or without the mod's
        /// Steam authentication: the mod's limit to begin the Steam check, its limit again to finish it,
        /// and half a minute over, so a slow honest join is never cut here first.
        /// </summary>
        public static double LongestWaitSeconds(int steamCheckSeconds)
        {
            return 2d * (steamCheckSeconds > 0 ? System.Math.Min(120, steamCheckSeconds) : 30) + 30d;
        }

        /// <summary>
        /// The Steam ID to show for a connection, or empty. Steam's word only, on a server that asks
        /// Steam: until then the player's own game is the only source, and it can claim anybody.
        /// </summary>
        public static string IdToShow(ConnectionIdentity who)
        {
            if (IsSteamId64(who.ConfirmedSteamId))
            {
                return who.ConfirmedSteamId;
            }

            return !who.ServerConfirmsIdentity && IsSteamId64(who.ReportedSteamId) ? who.ReportedSteamId : string.Empty;
        }
    }
}
