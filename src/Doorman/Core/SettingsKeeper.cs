using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Doorman.Core
{
    /// <summary>Where the settings in use came from.</summary>
    public enum SettingsFrom
    {
        /// <summary>UserData\Doorman.json, the last time it could be read.</summary>
        File,

        /// <summary>The built-in defaults: there is no settings file, or it can't be read and there is nothing better.</summary>
        Defaults,

        /// <summary>The settings file can't be read since the server started: the whitelist comes from Doorman's own copy.</summary>
        LastGood
    }

    /// <summary>What the last look at the settings file found.</summary>
    public enum SettingsFileState
    {
        Read,
        Missing,
        Unreadable
    }

    /// <summary>One line for the log.</summary>
    public struct SettingsLine
    {
        public bool Warning;
        public string Text;
    }

    /// <summary>What one look at the settings file did.</summary>
    public sealed class SettingsLook
    {
        /// <summary>The settings in use were set again: apply them.</summary>
        public bool Apply;

        public readonly List<SettingsLine> Lines = new List<SettingsLine>();

        /// <summary>Set when the file has not been readable for several looks in a row: the step is failing.</summary>
        public Exception Failure;

        internal void Say(bool warning, string text)
        {
            Lines.Add(new SettingsLine { Warning = warning, Text = text });
        }
    }

    /// <summary>
    /// Reads UserData\Doorman.json and decides which settings are in use. The owner's file is only
    /// ever read. After each good read, the whitelist switch and list are also kept in Doorman's own
    /// folder (UserData\Doorman\whitelist-last-good.json), so a settings file that can't be read
    /// when the server starts neither turns the whitelist on for nobody nor leaves it quietly off:
    /// the whitelist comes from that copy. With no copy it stays off, and that is said every minute
    /// and in the status file. Kept free of game code so it can be tested without a game.
    /// </summary>
    public sealed class SettingsKeeper
    {
        public const string SettingsFileName = "Doorman.json";
        public const string CopyFolderName = "Doorman";
        public const string CopyFileName = "whitelist-last-good.json";

        /// <summary>How often the log says again that the whitelist is off because the file can't be read.</summary>
        public const double WarningEverySeconds = 60d;

        /// <summary>A file being replaced misses once; this many misses in a row is a failing step.</summary>
        public const int MissesBeforeFailure = 3;

        private readonly Func<double> _now;
        private DateTime _stamp = DateTime.MinValue;
        private long _length = -1;
        private int _misses;

        // read well, or found missing, since the server started: from then on an unreadable file keeps what is in use
        private bool _settled;

        // the file could not be read since the start, so the whitelist came from the copy, or is off with no copy
        private bool _fallback;
        private string _reason = string.Empty;
        private double _nextWarning;

        public SettingsKeeper(string userDataFolder, Func<double> now)
        {
            _now = now ?? throw new ArgumentNullException(nameof(now));
            SettingsPath = Path.Combine(userDataFolder ?? string.Empty, SettingsFileName);
            CopyPath = Path.Combine(userDataFolder ?? string.Empty, CopyFolderName, CopyFileName);
        }

        public string SettingsPath { get; }

        public string CopyPath { get; }

        /// <summary>The settings in use.</summary>
        public AddonConfig Config { get; private set; } = AddonConfig.Defaults();

        public SettingsFrom From { get; private set; } = SettingsFrom.Defaults;

        public SettingsFileState FileState { get; private set; } = SettingsFileState.Missing;

        /// <summary>Looks at the settings file (at start with <paramref name="first"/>, then every few seconds).</summary>
        public SettingsLook Look(bool first)
        {
            SettingsLook look = new SettingsLook();
            if (first)
            {
                look.Apply = true;
            }

            DateTime stamp;
            long length;
            try
            {
                FileInfo info = new FileInfo(SettingsPath);
                if (!info.Exists)
                {
                    NoFile(first, look);
                    return look;
                }

                stamp = info.LastWriteTimeUtc;
                length = info.Length;
            }
            catch (IOException ex)
            {
                Missed(ex, look);
                return look;
            }
            catch (UnauthorizedAccessException ex)
            {
                Missed(ex, look);
                return look;
            }

            if (!first && stamp == _stamp && length == _length)
            {
                _misses = 0;
                return look;
            }

            string text;
            try
            {
                text = File.ReadAllText(SettingsPath);
            }
            catch (IOException ex)
            {
                // being replaced right now: read it on the next look
                Missed(ex, look);
                return look;
            }
            catch (UnauthorizedAccessException ex)
            {
                Missed(ex, look);
                return look;
            }

            _misses = 0;
            _stamp = stamp;
            _length = length;

            AddonConfig parsed = AddonConfig.Parse(text);
            if (!parsed.Readable)
            {
                string reason = string.Join("; ", parsed.Notes);
                if (_settled || _fallback)
                {
                    // read well earlier, or already on the copy: what is in use stays
                    FileState = SettingsFileState.Unreadable;
                    _reason = reason;
                    look.Say(true, "Settings not used: " + reason + ". Keeping: " + Config.Describe() + ".");
                }
                else
                {
                    FallBack(reason, look);
                }

                return look;
            }

            GoodRead(parsed, first, look);
            return look;
        }

        /// <summary>
        /// The warning to log now, or null. Only while the settings file has not been readable since the
        /// start and there was no copy, so the whitelist is off: then once a minute.
        /// </summary>
        public string WarningDue()
        {
            if (!_fallback || From != SettingsFrom.Defaults)
            {
                return null;
            }

            double now = _now();
            if (now < _nextWarning)
            {
                return null;
            }

            _nextWarning = now + WarningEverySeconds;
            return NoCopyLine();
        }

        /// <summary>The copy's text: the whitelist switch and list only, in a fixed order.</summary>
        public static string CopyText(AddonConfig config)
        {
            List<string> ids = new List<string>(config.InvitedSteamIds);
            ids.Sort(StringComparer.Ordinal);
            using (MemoryStream stream = new MemoryStream(256))
            {
                using (Utf8JsonWriter w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = false }))
                {
                    w.WriteStartObject();
                    w.WriteNumber("version", 1);
                    w.WriteStartObject("invitedOnly");
                    w.WriteBoolean("enabled", config.InvitedOnlyEnabled);
                    w.WriteStartArray("steamIds");
                    foreach (string id in ids)
                    {
                        w.WriteStringValue(id);
                    }

                    w.WriteEndArray();
                    w.WriteEndObject();
                    w.WriteEndObject();
                }

                return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
            }
        }

        private void GoodRead(AddonConfig parsed, bool first, SettingsLook look)
        {
            bool firstRead = first || _fallback;
            bool changed = firstRead || !parsed.SameAs(Config);
            Config = parsed;
            From = SettingsFrom.File;
            FileState = SettingsFileState.Read;
            _settled = true;
            _fallback = false;
            _reason = string.Empty;
            look.Apply = true;

            foreach (string note in parsed.Notes)
            {
                look.Say(true, "Settings: " + note + ".");
            }

            if (changed)
            {
                look.Say(false, (firstRead ? "Settings read: " : "Settings changed: ") + Config.Describe() + ".");
            }

            string problem = SaveCopy(parsed);
            if (problem != null)
            {
                look.Say(true, "Couldn't keep a copy of the whitelist settings (" + problem + "). If " + SettingsFileName + " can't be read at the next start, the whitelist will be off.");
            }
        }

        private void NoFile(bool first, SettingsLook look)
        {
            _misses = 0;
            SettingsFileState before = FileState;
            _settled = true;
            _fallback = false;
            _reason = string.Empty;
            _stamp = DateTime.MinValue;
            _length = -1;
            FileState = SettingsFileState.Missing;

            if (first)
            {
                Config = AddonConfig.Defaults();
                From = SettingsFrom.Defaults;
                look.Say(false, "No settings file (" + SettingsFileName + "): " + Config.Describe() + ".");
            }
            else if (before != SettingsFileState.Missing)
            {
                // the file was taken away while running: back to the safe defaults, never to the copy
                Config = AddonConfig.Defaults();
                From = SettingsFrom.Defaults;
                look.Apply = true;
                look.Say(false, "Settings file removed: " + Config.Describe() + ".");
            }
        }

        private void Missed(Exception ex, SettingsLook look)
        {
            _misses++;
            string reason = "the settings file couldn't be opened (" + ex.GetType().Name + ": " + StepHealth.OneLine(ex.Message, 160) + ")";
            if (!_settled)
            {
                // nothing read since the start: the whitelist can't wait for the next look
                FallBack(reason, look);
            }

            if (_misses >= MissesBeforeFailure)
            {
                FileState = SettingsFileState.Unreadable;
                _reason = reason;
                look.Failure = ex;
            }
        }

        // The settings file exists but nothing has been read from it since the start.
        private void FallBack(string reason, SettingsLook look)
        {
            FileState = SettingsFileState.Unreadable;
            _reason = reason;
            if (_fallback)
            {
                return;
            }

            _fallback = true;
            AddonConfig copy = LoadCopy();
            if (copy != null)
            {
                Config = copy;
                From = SettingsFrom.LastGood;
                look.Apply = true;
                look.Say(true, "Settings not used: " + reason + ". Until " + SettingsFileName + " can be read, the whitelist comes from Doorman's copy of the last settings it read: " + Config.Describe() + ".");
                return;
            }

            Config = AddonConfig.Defaults();
            From = SettingsFrom.Defaults;
            look.Apply = true;
            look.Say(true, NoCopyLine());
            _nextWarning = _now() + WarningEverySeconds;
        }

        private string NoCopyLine()
        {
            return "Settings not used: " + _reason + ". Doorman has no copy of the last settings it read, so the whitelist stays off until " + SettingsFileName + " can be read.";
        }

        // The whitelist switch and list from the copy, everything else at its default. Null when there is no usable copy.
        private AddonConfig LoadCopy()
        {
            try
            {
                if (!System.IO.File.Exists(CopyPath))
                {
                    return null;
                }

                AddonConfig copy = AddonConfig.Parse(System.IO.File.ReadAllText(CopyPath));
                return copy.Readable ? AddonConfig.WhitelistFrom(copy) : null;
            }
            catch (IOException)
            {
                return null;
            }
            catch (UnauthorizedAccessException)
            {
                return null;
            }
        }

        // Written under a temp name and renamed, so a copy is always whole. Null when it was kept.
        private string SaveCopy(AddonConfig config)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(CopyPath));
            }
            catch (IOException ex)
            {
                return ex.GetType().Name;
            }
            catch (UnauthorizedAccessException ex)
            {
                return ex.GetType().Name;
            }

            return LiveFeed.WriteAtomic(CopyPath, CopyText(config)) ? null : "the file couldn't be written";
        }
    }
}
