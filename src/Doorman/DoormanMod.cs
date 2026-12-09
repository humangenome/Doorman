using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using DedicatedServerMod.API;
using DedicatedServerMod.Server.Player;
using DedicatedServerMod.Shared.Configuration;
using Il2CppFishNet;
using Il2CppFishNet.Connection;
using Il2CppFishNet.Transporting;
using MelonLoader;
using MelonLoader.Utils;
using Doorman.Core;

[assembly: MelonInfo(typeof(Doorman.DoormanMod), "Doorman", Doorman.DoormanMod.Version, "HumanGenome")]
[assembly: MelonGame("TVGS", "Schedule I")]

namespace Doorman
{
    /// <summary>
    /// Doorman, a server-side add-on for Schedule I dedicated servers on the S1DedicatedServers mod.
    /// Server only: it declares no client companion, so players install nothing for it.
    ///
    /// Three things, each with its own switch in UserData\Doorman.json:
    ///   idle saver          fewer frames a second while nobody is connected (ships OFF)
    ///   live feed           a small JSON status file other tools can read (ON)
    ///   invited players only  a Steam ID list checked when somebody connects (ships OFF)
    /// It never gives items or cash, never moves a player and never touches a quest.
    /// </summary>
    public sealed class DoormanMod : ServerMelonModBase
    {
        public const string Version = "1.0.6";

        private const string FeedFileName = "Doorman.live.json";

        // the feed says invited players only is checking while the check has run this recently
        // (it runs four times a second, and always before the feed in the same frame)
        private const double InviteCheckingWindowSeconds = 5d;

        private const string InviteNote = " Until it works again, nobody who joins is checked against the whitelist, and the status file says so.";

        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly Stopwatch _frame = Stopwatch.StartNew();
        private readonly HashSet<int> _startedConnections = new HashSet<int>();
        private readonly InviteBook _inviteBook = new InviteBook();

        private IdlePolicy _idle;
        private StepHealth _settingsStep;
        private StepHealth _countStep;
        private StepHealth _inviteStep;
        private StepHealth _feedStep;
        private StepHealth _feedFileStep;
        private AddonConfig _config = AddonConfig.Defaults();
        private SettingsKeeper _settings;
        private string _feedPath;

        private bool _ready;
        private bool _connectionHooked;
        private bool _idleBroken;
        private bool _wasIdle;
        private bool _saidNoSteamCheck;
        private DateTime? _readyUtc;
        private DateTime? _saveReportedUtc;

        private double _nextConnectionCount;
        private double _nextSettingsCheck;
        private double _nextFeed;
        private double _nextInviteCheck;
        private double _lastFeedAt = -1d;
        private double _noPlayerListSince = -1d;
        private long _framesSinceFeed;
        private int _feedWriting;
        private int _feedFailures;
        private volatile bool _feedWanted = true; // on unless the file switches it off

        public override void OnInitializeMelon()
        {
            Func<double> now = () => _clock.Elapsed.TotalSeconds;
            _idle = new IdlePolicy(now);
            _settingsStep = new StepHealth("settings check", now);
            _countStep = new StepHealth("player count", now);
            _inviteStep = new StepHealth("whitelist check", now);
            _feedStep = new StepHealth("status file", now);
            _feedFileStep = new StepHealth("writing the status file", now);
            _settings = new SettingsKeeper(MelonEnvironment.UserDataDirectory, now);
            _feedPath = Path.Combine(MelonEnvironment.UserDataDirectory, FeedFileName);
            LoadSettings(true);
        }

        public override void OnLateInitializeMelon()
        {
            // The mod finds add-ons by itself. This only covers a load order where it looked before
            // this add-on existed; registering twice is ignored by the mod.
            try
            {
                ModManager.RegisterServerMod(this);
            }
            catch (Exception ex)
            {
                LoggerInstance.Warning("Could not register with the dedicated server mod: " + ex.Message);
            }
        }

        public override void OnServerStarted()
        {
            _ready = true;
            _readyUtc = DateTime.UtcNow;
            HookConnections();
            _idle.ServerReady();
            LoggerInstance.Msg("Ready. " + _config.Describe() + ".");
        }

        public override void OnServerShutdown()
        {
            _ready = false;
            _idle.ServerStopping();
            UnhookConnections();
        }

        public override void OnBeforeSave()
        {
            // a save should never run on stretched frames
            _idle.SaveStarted();
        }

        public override void OnAfterSave()
        {
            _saveReportedUtc = DateTime.UtcNow;
            _idle.SaveFinished();
        }

        public override void OnUpdate()
        {
            if (!_ready)
            {
                return;
            }

            _framesSinceFeed++;
            double now = _clock.Elapsed.TotalSeconds;

            // Each step is tried on its own: one that keeps failing (after a mod update changes
            // something it reads, say) never stops the others, and each says so in the log.
            if (now >= _nextSettingsCheck)
            {
                _nextSettingsCheck = now + 5d;
                try
                {
                    LoadSettings(false);
                    Report(_settingsStep, _settingsStep.Succeeded(), false);
                }
                catch (Exception ex)
                {
                    Report(_settingsStep, _settingsStep.Failed(ex), true);
                }

                // the whitelist is off because the file has not been readable since the start: said every minute
                try
                {
                    string due = _settings.WarningDue();
                    if (due != null)
                    {
                        LoggerInstance.Warning(due);
                    }
                }
                catch (Exception)
                {
                }
            }

            if (now >= _nextConnectionCount)
            {
                _nextConnectionCount = now + 1d;
                try
                {
                    CountConnections();
                    Report(_countStep, _countStep.Succeeded(), false);
                }
                catch (Exception ex)
                {
                    // not knowing who is on means full speed until a count works again
                    try
                    {
                        _idle.ConnectionStarted();
                    }
                    catch (Exception)
                    {
                    }

                    Report(_countStep, _countStep.Failed(ex), true, " Until it works again the idle saver keeps the server at full speed.");
                }
            }

            if (_config.InvitedOnlyEnabled && now >= _nextInviteCheck)
            {
                _nextInviteCheck = now + 0.25d;
                try
                {
                    if (CheckInvites(now))
                    {
                        _noPlayerListSince = -1d;
                        Report(_inviteStep, _inviteStep.Succeeded(), false);
                    }
                    else if (_noPlayerListSince < 0d)
                    {
                        // the mod has no player list to look at: nothing was checked, and the feed
                        // says so at once; the log waits a little in case it is only a slow start
                        _noPlayerListSince = now;
                    }
                    else if (now - _noPlayerListSince >= 10d)
                    {
                        Report(_inviteStep, _inviteStep.Failed(null, "the dedicated server mod has had no player list for 10 seconds"), true, InviteNote);
                    }
                }
                catch (Exception ex)
                {
                    Report(_inviteStep, _inviteStep.Failed(ex), true, InviteNote);
                }
            }

            if (_config.LiveFeedEnabled && now >= _nextFeed)
            {
                _nextFeed = now + _config.LiveFeedIntervalSeconds;
                try
                {
                    WriteFeed(now);
                    Report(_feedStep, _feedStep.Succeeded(), false);
                }
                catch (Exception ex)
                {
                    Report(_feedStep, _feedStep.Failed(ex), true);
                }
            }
        }

        // One line from a step's health, if it has one to say. The note goes on the first failure's line only.
        private void Report(StepHealth step, string line, bool warning, string firstFailureNote = null)
        {
            if (line == null)
            {
                return;
            }

            try
            {
                if (warning)
                {
                    LoggerInstance.Warning(firstFailureNote != null && step.FailuresInARow == 1 ? line + firstFailureNote : line);
                }
                else
                {
                    LoggerInstance.Msg(line);
                }
            }
            catch (Exception)
            {
            }
        }

        public override void OnLateUpdate()
        {
            // The idle saver: wait out the rest of a long frame while nobody is connected.
            // Nothing in the game or the mod is changed, so there is nothing to put back.
            if (!_ready || _idleBroken)
            {
                _frame.Restart();
                return;
            }

            try
            {
                bool idle = _idle.IsIdle;

                // Two log lines per visit, not per save: a save also runs at full speed for a
                // few seconds, and saying so every time would only grow the log.
                if (idle && !_wasIdle)
                {
                    _wasIdle = true;
                    LoggerInstance.Msg("Idle saver: nobody is connected, running at " + _idle.IdleFrameRate + " frames a second.");
                }
                else if (!idle && _wasIdle && (_idle.Connections > 0 || !_idle.Enabled))
                {
                    _wasIdle = false;
                    LoggerInstance.Msg(_idle.Enabled ? "Idle saver: a connection started, back to full speed." : "Idle saver: switched off, back to full speed.");
                }

                int wait = idle ? _idle.WaitMilliseconds(_frame.Elapsed.TotalMilliseconds) : 0;
                if (wait > 0)
                {
                    Thread.Sleep(wait);
                }
            }
            catch (Exception ex)
            {
                _idleBroken = true;
                LoggerInstance.Warning("Idle saver switched itself off after a problem: " + ex.GetType().Name + ": " + ex.Message);
            }

            _frame.Restart();
        }

        // ---- settings

        // Doorman.json is read, never written (SettingsKeeper). What a look found goes to the log; a file
        // that can't be read several looks running is a failing step with its own line.
        private void LoadSettings(bool first)
        {
            SettingsLook look = _settings.Look(first);
            foreach (SettingsLine line in look.Lines)
            {
                if (line.Warning)
                {
                    LoggerInstance.Warning(line.Text);
                }
                else
                {
                    LoggerInstance.Msg(line.Text);
                }
            }

            if (look.Apply)
            {
                _config = _settings.Config;
                ApplySettings();
            }

            if (look.Failure != null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(look.Failure).Throw();
            }
        }

        private void ApplySettings()
        {
            _feedWanted = _config.LiveFeedEnabled;
            _idle.Configure(_config.IdleSaverEnabled, _config.IdleFrameRate, _config.IdleGraceSeconds);
            if (_config.IdleSaverEnabled && _ready && !_connectionHooked)
            {
                HookConnections();
            }

            if (!_config.InvitedOnlyEnabled)
            {
                _inviteBook.Clear();
                _noPlayerListSince = -1d;
            }

            if (!_config.LiveFeedEnabled)
            {
                // a feed nobody is writing must not be left looking alive
                try
                {
                    File.Delete(_feedPath);
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }

        // ---- connections (the idle saver's eyes)

        private void HookConnections()
        {
            if (_connectionHooked)
            {
                return;
            }

            try
            {
                if (InstanceFinder.ServerManager == null)
                {
                    LoggerInstance.Warning("Idle saver: the network layer is not up, so the idle saver stays off this run.");
                    _idleBroken = true;
                    return;
                }

                // The earliest sign of a joining player the game gives: the transport reports the
                // connection as started, before the Steam check and the handshake begin.
                InstanceFinder.ServerManager.OnRemoteConnectionState += new Action<NetworkConnection, RemoteConnectionStateArgs>(OnRemoteConnectionState);
                _connectionHooked = true;
            }
            catch (Exception ex)
            {
                // without this signal a join could start on slow frames, so the saver is not used at all
                _idleBroken = true;
                LoggerInstance.Warning("Idle saver: could not watch for new connections (" + ex.GetType().Name + ": " + ex.Message + "), so the idle saver stays off this run.");
            }
        }

        private void UnhookConnections()
        {
            if (!_connectionHooked)
            {
                return;
            }

            _connectionHooked = false;
            try
            {
                if (InstanceFinder.ServerManager != null)
                {
                    InstanceFinder.ServerManager.OnRemoteConnectionState -= new Action<NetworkConnection, RemoteConnectionStateArgs>(OnRemoteConnectionState);
                }
            }
            catch (Exception)
            {
            }
        }

        private void OnRemoteConnectionState(NetworkConnection connection, RemoteConnectionStateArgs args)
        {
            try
            {
                if (connection == null)
                {
                    return;
                }

                int id = connection.ClientId;

                // the server's own hidden player is not a person
                if (connection.IsLocalClient || id == 0)
                {
                    return;
                }

                if (args.ConnectionState == RemoteConnectionState.Started)
                {
                    _startedConnections.Add(id);
                    _idle.ConnectionStarted();
                }
                else if (args.ConnectionState == RemoteConnectionState.Stopped)
                {
                    _startedConnections.Remove(id);
                }
            }
            catch (Exception)
            {
                // when in doubt, full speed
                _idle.ConnectionStarted();
            }
        }

        // Once a second: a fresh count from the mod's own list, so a missed signal either way
        // cannot leave the server slow with somebody on it, or fast for ever with nobody.
        private void CountConnections()
        {
            int tracked = 0;
            PlayerManager players = S1DS.Server.Players;
            if (players != null)
            {
                tracked = players.GetConnectedPlayers().Count;
            }

            if (tracked == 0 && _startedConnections.Count > 0 && InstanceFinder.ServerManager != null)
            {
                // the mod sees nobody: drop any connection the network layer no longer has either
                List<int> gone = null;
                foreach (int id in _startedConnections)
                {
                    if (!InstanceFinder.ServerManager.Clients.ContainsKey(id))
                    {
                        (gone ?? (gone = new List<int>())).Add(id);
                    }
                }

                if (gone != null)
                {
                    foreach (int id in gone)
                    {
                        _startedConnections.Remove(id);
                    }
                }
            }

            _idle.ReportConnections(Math.Max(tracked, _startedConnections.Count));
        }

        // ---- invited players only

        // True when every connected player was looked at; false when the mod has no player list yet.
        private bool CheckInvites(double now)
        {
            PlayerManager players = S1DS.Server.Players;
            if (players == null)
            {
                return false;
            }

            IReadOnlyList<ConnectedPlayerInfo> connected = players.GetConnectedPlayers();
            bool serverConfirms = ServerConfirmsIdentity();
            if (!serverConfirms && !_saidNoSteamCheck)
            {
                _saidNoSteamCheck = true;
                LoggerInstance.Warning("Whitelist: the mod's Steam authentication is off, so the whitelist can only go by the ID a player's own game reports, and a player can fake that. Set authProvider to SteamGameServer in server_config.toml.");
            }

            _inviteBook.BeginRound();
            Exception failed = null;
            for (int i = 0; i < connected.Count; i++)
            {
                try
                {
                    CheckOne(players, connected[i], serverConfirms, now);
                }
                catch (Exception ex)
                {
                    // one connection that can't be read never leaves the ones after it unchecked
                    failed = failed ?? ex;
                }
            }

            _inviteBook.EndRound();
            if (failed != null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failed).Throw();
            }

            return true;
        }

        private void CheckOne(PlayerManager players, ConnectedPlayerInfo player, bool serverConfirms, double now)
        {
            if (player == null)
            {
                return;
            }

            string key = InviteBook.Key(player.ClientId, player.ConnectTime);
            if (!_inviteBook.NeedsDecision(key, now))
            {
                return;
            }

            ConnectionIdentity who = Identity(player, serverConfirms);
            who.WaitedSeconds = _inviteBook.Waited(key, now);
            who.SteamCheckSeconds = ServerConfig.Instance?.AuthTimeoutSeconds ?? 0;
            InviteAction action = _inviteBook.Record(key, InviteGate.Decide(_config, who), now);
            if (action == InviteAction.TellAndDisconnect)
            {
                if (players.NotifyAndDisconnectPlayer(player, "Not on the whitelist", _config.InvitedOnlyMessage))
                {
                    LoggerInstance.Msg("Whitelist: turned away " + DescribeForLog(player, who) + ", not on the whitelist.");
                }
                else
                {
                    // the mod could not send its message or start its timer: they still do not stay
                    LoggerInstance.Warning("Whitelist: couldn't send the message to " + DescribeForLog(player, who) + ", so they were disconnected without it.");
                    CloseConnection(player);
                }
            }
            else if (action == InviteAction.DisconnectNow)
            {
                if (_inviteBook.Tries(key) == 2)
                {
                    LoggerInstance.Warning("Whitelist: " + DescribeForLog(player, who) + " was still connected " + InviteBook.RetrySeconds + " seconds after being turned away, so they were disconnected.");
                }

                CloseConnection(player);
            }
        }

        // A server the mod's settings cannot be read for counts as one that asks Steam: nobody is taken at their own word.
        private static bool ServerConfirmsIdentity()
        {
            ServerConfig config = ServerConfig.Instance;
            return config == null || config.AuthenticationEnabled;
        }

        private static ConnectionIdentity Identity(ConnectedPlayerInfo player, bool serverConfirms)
        {
            return new ConnectionIdentity
            {
                IsLoopback = player.IsLoopbackConnection,
                ConfirmedSteamId = player.AuthenticatedSteamId,
                ReportedSteamId = player.SteamId,
                ServerConfirmsIdentity = serverConfirms,
                JoinFinished = player.HasCompletedJoinFlow
            };
        }

        private static string DescribeForLog(ConnectedPlayerInfo player, ConnectionIdentity who)
        {
            string id = InviteGate.IdToShow(who);
            return StepHealth.OneLine(player.DisplayName, 64) + " (Steam ID " + (id.Length > 0 ? id : "not confirmed") + ")";
        }

        private static void CloseConnection(ConnectedPlayerInfo player)
        {
            NetworkConnection connection = player.Connection;
            if (connection != null && connection.IsActive)
            {
                connection.Disconnect(true);
            }
        }

        // ---- live feed

        private void WriteFeed(double now)
        {
            FeedSnapshot snapshot = new FeedSnapshot
            {
                AddonVersion = Version,
                WrittenUtc = DateTime.UtcNow,
                ReadyUtc = _readyUtc,
                SaveReportedUtc = _saveReportedUtc,
                IdleSaverOn = _config.IdleSaverEnabled && !_idleBroken,
                IdleNow = !_idleBroken && _idle.IsIdle,
                IdleFrameRate = _config.IdleFrameRate,
                InvitedOnlyOn = _config.InvitedOnlyEnabled,
                InvitedChecking = _config.InvitedOnlyEnabled && _inviteStep.WorkedWithin(InviteCheckingWindowSeconds),
                InvitedCount = _config.InvitedSteamIds.Count,
                SettingsFile = _settings.FileState,
                SettingsFrom = _settings.From
            };

            if (_lastFeedAt >= 0d && now > _lastFeedAt)
            {
                snapshot.MeasuredFrameRate = _framesSinceFeed / (now - _lastFeedAt);
            }

            _lastFeedAt = now;
            _framesSinceFeed = 0;

            ServerConfig serverConfig = ServerConfig.Instance;
            if (serverConfig != null)
            {
                snapshot.MaxPlayers = serverConfig.MaxPlayers;
                snapshot.NormalFrameRate = serverConfig.TargetFrameRate;
            }

            try
            {
                var time = S1DS.Server.GameSystems?.TimeSystem?.GetTimeInfo();
                if (time != null && time.IsAvailable)
                {
                    snapshot.ClockAvailable = true;
                    snapshot.Day = time.Day;
                    snapshot.Hour = time.Hour;
                    snapshot.Minute = time.Minute;
                }
            }
            catch (Exception)
            {
                snapshot.ClockAvailable = false;
            }

            PlayerManager players = S1DS.Server.Players;
            if (players != null)
            {
                bool serverConfirms = ServerConfirmsIdentity();
                IReadOnlyList<ConnectedPlayerInfo> connected = players.GetConnectedPlayers();
                for (int i = 0; i < connected.Count; i++)
                {
                    ConnectedPlayerInfo player = connected[i];
                    if (player == null || player.IsLoopbackConnection)
                    {
                        continue;
                    }

                    FeedPlayer entry = new FeedPlayer
                    {
                        Name = player.DisplayName ?? string.Empty,
                        SteamId = InviteGate.IdToShow(Identity(player, serverConfirms)),
                        ConnectedUtc = player.ConnectTime,
                        Joined = player.HasCompletedJoinFlow
                    };

                    try
                    {
                        var body = player.PlayerInstance;
                        if (body != null)
                        {
                            UnityEngine.Vector3 position = body.transform.position;
                            entry.HasPosition = true;
                            entry.X = position.x;
                            entry.Z = position.z;
                        }
                    }
                    catch (Exception)
                    {
                        entry.HasPosition = false;
                    }

                    snapshot.Players.Add(entry);
                }
            }

            // The disk is touched off the game thread, one write at a time. If the last write is
            // still going (a slow disk), this one is skipped: the next has newer numbers anyway.
            if (Interlocked.CompareExchange(ref _feedWriting, 1, 0) != 0)
            {
                return;
            }

            string saveFolder = null;
            try
            {
                saveFolder = ServerConfig.GetResolvedSaveGamePath();
            }
            catch (Exception)
            {
            }

            string feedPath = _feedPath;
            WaitCallback write = _ =>
            {
                try
                {
                    snapshot.SaveFilesUtc = LiveFeed.NewestSaveFileUtc(saveFolder);
                    if (LiveFeed.WriteAtomic(feedPath, LiveFeed.ToJson(snapshot)))
                    {
                        Interlocked.Exchange(ref _feedFailures, 0);
                        if (!_feedWanted)
                        {
                            // switched off while this write was queued: it must not leave a file looking alive
                            File.Delete(feedPath);
                        }
                    }
                    else
                    {
                        Interlocked.Increment(ref _feedFailures);
                    }
                }
                catch (Exception)
                {
                    Interlocked.Increment(ref _feedFailures);
                }
                finally
                {
                    Interlocked.Exchange(ref _feedWriting, 0);
                }
            };

            try
            {
                ThreadPool.QueueUserWorkItem(write);
            }
            catch (Exception)
            {
                // never queued: free the slot, or no feed would ever be written again
                Interlocked.Exchange(ref _feedWriting, 0);
                throw;
            }

            // the disk side, from the writes that have finished: five misses in a row is a failure
            // worth a line (repeated every few minutes while it lasts), one good write is the end of it
            int misses = Volatile.Read(ref _feedFailures);
            if (misses >= 5)
            {
                Report(_feedFileStep, _feedFileStep.Failed(null, FeedFileName + " could not be written five times in a row"), true);
            }
            else if (misses == 0)
            {
                Report(_feedFileStep, _feedFileStep.Succeeded(), false);
            }
        }
    }
}
