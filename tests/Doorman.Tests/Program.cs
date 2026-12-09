using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Doorman.Core;

// The add-on's logic, checked without a game. Nobody may join the test game server, so the
// invited-list decision, the idle rule, the settings reader and the failure lines are proven here.
// Run: dotnet run --project tests/Doorman.Tests   (exits 1 on any failure)
internal static class Program
{
    private static int _checks;
    private static readonly List<string> Failures = new List<string>();

    private static void Check(string label, bool ok, string detail = "")
    {
        _checks++;
        if (!ok)
        {
            Failures.Add(label + (detail.Length > 0 ? " -- " + detail : ""));
        }
    }

    private const string Invited = "76561198000000001";
    private const string Other = "76561198000000002";

    private static int Main()
    {
        Settings();
        Kept();
        Invites();
        Book();
        Shown();
        Idle();
        Feed();
        Steps();

        if (Failures.Count > 0)
        {
            Console.WriteLine("FAIL (" + Failures.Count + " of " + _checks + ")");
            foreach (string failure in Failures)
            {
                Console.WriteLine(" - " + failure);
            }

            return 1;
        }

        Console.WriteLine("OK: " + _checks + " checks");
        return 0;
    }

    // ---- settings file

    private static void Settings()
    {
        AddonConfig d = AddonConfig.Defaults();
        Check("defaults: idle saver off", !d.IdleSaverEnabled);
        Check("defaults: invited only off", !d.InvitedOnlyEnabled && d.InvitedSteamIds.Count == 0);
        Check("defaults: live feed on, every 5s", d.LiveFeedEnabled && d.LiveFeedIntervalSeconds == 5);
        Check("defaults: idle 10 frames, 15s quiet", d.IdleFrameRate == 10 && d.IdleGraceSeconds == 15);

        AddonConfig empty = AddonConfig.Parse("{}");
        Check("empty object: readable, same as defaults", empty.Readable && empty.SameAs(d) && empty.Notes.Count == 0);

        // a full settings file, as a hosting tool would write it (keep this text identical in any tool that writes the
        // file, so the two sides cannot drift apart)
        string full = "{\"version\":1,\"idleSaver\":{\"enabled\":true,\"frameRate\":10,\"graceSeconds\":15},\"liveFeed\":{\"enabled\":true,\"intervalSeconds\":5},\"invitedOnly\":{\"enabled\":true,\"steamIds\":[\"" + Invited + "\",\"" + Other + "\"]}}";
        AddonConfig p = AddonConfig.Parse(full);
        Check("full file: all three read", p.Readable && p.IdleSaverEnabled && p.LiveFeedEnabled && p.InvitedOnlyEnabled);
        Check("full file: the list", p.InvitedSteamIds.Count == 2 && p.InvitedSteamIds.Contains(Invited) && p.InvitedSteamIds.Contains(Other));
        Check("full file: no message given keeps the plain default", p.InvitedOnlyMessage == AddonConfig.DefaultInvitedOnlyMessage);
        Check("a message in the file is used", AddonConfig.Parse(full.Replace("]}}", "],\"message\":\"Private server.\"}}")).InvitedOnlyMessage == "Private server.");
        // a written file with every switch at its default
        AddonConfig plain = AddonConfig.Parse("{\"version\":1,\"idleSaver\":{\"enabled\":false,\"frameRate\":10,\"graceSeconds\":15},\"liveFeed\":{\"enabled\":true,\"intervalSeconds\":5},\"invitedOnly\":{\"enabled\":false,\"steamIds\":[]}}");
        Check("file with the defaults: the same as no file at all", plain.Readable && plain.SameAs(d) && plain.Notes.Count == 0);
        Check("full file: no notes", p.Notes.Count == 0, string.Join("; ", p.Notes));
        Check("describe: says what is on", p.Describe() == "idle saver ON (10 frames a second when empty, after 15s), status file ON (every 5s), whitelist ON (2 on the list)", p.Describe());
        Check("describe: says what is off", d.Describe() == "idle saver off, status file ON (every 5s), whitelist off", d.Describe());

        // a switch is on only when the file really says so
        Check("switch: the word on", AddonConfig.Parse("{\"idleSaver\":{\"enabled\":\"on\"}}").IdleSaverEnabled);
        Check("switch: the word true", AddonConfig.Parse("{\"idleSaver\":{\"enabled\":\"true\"}}").IdleSaverEnabled);
        Check("switch: 1", AddonConfig.Parse("{\"idleSaver\":{\"enabled\":1}}").IdleSaverEnabled);
        Check("switch: any other word leaves it off", !AddonConfig.Parse("{\"idleSaver\":{\"enabled\":\"yes please\"}}").IdleSaverEnabled);
        Check("switch: null leaves it off", !AddonConfig.Parse("{\"idleSaver\":{\"enabled\":null}}").IdleSaverEnabled);
        Check("switch: missing section leaves it off", !AddonConfig.Parse("{\"invitedOnly\":{\"steamIds\":[\"" + Invited + "\"]}}").InvitedOnlyEnabled);
        Check("switch: the feed can be turned off", !AddonConfig.Parse("{\"liveFeed\":{\"enabled\":false}}").LiveFeedEnabled);
        Check("switch: a section that is not an object is ignored", !AddonConfig.Parse("{\"idleSaver\":true}").IdleSaverEnabled);

        // numbers are kept inside safe limits
        AddonConfig low = AddonConfig.Parse("{\"idleSaver\":{\"enabled\":true,\"frameRate\":0,\"graceSeconds\":-5},\"liveFeed\":{\"intervalSeconds\":0}}");
        Check("limits: frame rate never below 2", low.IdleFrameRate == 2 && low.Notes.Count == 3, string.Join("; ", low.Notes));
        Check("limits: quiet stretch never negative", low.IdleGraceSeconds == 0);
        Check("limits: feed never faster than 2s", low.LiveFeedIntervalSeconds == 2);
        AddonConfig high = AddonConfig.Parse("{\"idleSaver\":{\"frameRate\":500,\"graceSeconds\":100000},\"liveFeed\":{\"intervalSeconds\":3600}}");
        Check("limits: frame rate never above 60", high.IdleFrameRate == 60);
        Check("limits: quiet stretch at most 10 minutes", high.IdleGraceSeconds == 600);
        Check("limits: feed at least once a minute", high.LiveFeedIntervalSeconds == 60);
        AddonConfig words = AddonConfig.Parse("{\"idleSaver\":{\"frameRate\":\"fast\"},\"liveFeed\":{\"intervalSeconds\":\"7\"}}");
        Check("limits: a word where a number belongs gives the default and a note", words.IdleFrameRate == 10 && words.Notes.Count == 1);
        Check("limits: a number written as text is read", words.LiveFeedIntervalSeconds == 7);

        // the list takes Steam IDs only
        AddonConfig list = AddonConfig.Parse("{\"invitedOnly\":{\"enabled\":true,\"steamIds\":[\"" + Invited + "\",\" " + Other + " \",\"" + Invited + "\",\"12345\",\"7656119800000000x\",\"86561198000000001\",null,42,76561198000000003]}}");
        Check("list: spaces trimmed, repeats dropped, a bare number read", list.InvitedSteamIds.Count == 3 && list.InvitedSteamIds.Contains(Other) && list.InvitedSteamIds.Contains("76561198000000003"), list.InvitedSteamIds.Count.ToString());
        Check("list: what was left out is said once", list.Notes.Count == 1 && list.Notes[0].StartsWith("5 entries on the whitelist weren't a Steam ID"), string.Join("; ", list.Notes));
        AddonConfig range = AddonConfig.Parse("{\"invitedOnly\":{\"enabled\":true,\"steamIds\":[\"76561197960265729\",\"76561200000000001\",76561202255233023,\"76561197960265728\",\"76561202255233024\"]}}");
        Check("list: newer IDs starting 7656120 and both ends of the range are kept, one past each end is not",
            range.InvitedSteamIds.Count == 3 && range.InvitedSteamIds.Contains("76561200000000001") && range.InvitedSteamIds.Contains("76561197960265729") && range.InvitedSteamIds.Contains("76561202255233023")
            && range.Notes.Count == 1 && range.Notes[0].StartsWith("2 entries on the whitelist weren't a Steam ID"), string.Join(",", range.InvitedSteamIds) + " / " + string.Join("; ", range.Notes));
        Check("list: on with nobody listed is still on (nobody gets in)", AddonConfig.Parse("{\"invitedOnly\":{\"enabled\":true}}").InvitedOnlyEnabled);
        Check("list: a list that is not a list is ignored", AddonConfig.Parse("{\"invitedOnly\":{\"enabled\":true,\"steamIds\":\"" + Invited + "\"}}").InvitedSteamIds.Count == 0);

        // the message is shown to a person
        AddonConfig msg = AddonConfig.Parse("{\"invitedOnly\":{\"message\":\"  line one\\nline two\\t!  \"}}");
        Check("message: one clean line", msg.InvitedOnlyMessage == "line one line two !", msg.InvitedOnlyMessage);
        Check("message: empty keeps the default", AddonConfig.Parse("{\"invitedOnly\":{\"message\":\"   \"}}").InvitedOnlyMessage == AddonConfig.DefaultInvitedOnlyMessage);
        Check("message: never longer than 200", AddonConfig.Parse("{\"invitedOnly\":{\"message\":\"" + new string('a', 500) + "\"}}").InvitedOnlyMessage.Length == 200);
        Check("message: the default is plain and names no hardware or supplier", AddonConfig.DefaultInvitedOnlyMessage == "Ask the server owner to add your Steam ID to the whitelist.");

        // a file that is not a settings file is refused, so good settings in use are kept
        foreach (string bad in new[] { "", "   ", "not json", "{\"idleSaver\":{\"enabled\":true}", "[1,2]", "\"text\"", "null" })
        {
            AddonConfig b = AddonConfig.Parse(bad);
            Check("unreadable: " + (bad.Length == 0 ? "(empty)" : bad), !b.Readable && !b.IdleSaverEnabled && !b.InvitedOnlyEnabled && b.Notes.Count == 1);
        }

        Check("unreadable: null", !AddonConfig.Parse(null).Readable);
        foreach (string bad in new[]
        {
            "{\"invitedOnly\":{\"enabled\":true,\"message\":\"\\uD800\"}}",
            "{\"invitedOnly\":{\"enabled\":\"\\uDC00\"}}",
            "{\"invitedOnly\":{\"enabled\":true,\"steamIds\":[\"\\uD800\"]}}",
        })
        {
            AddonConfig half = null;
            try { half = AddonConfig.Parse(bad); } catch (Exception) { }
            Check("unreadable, never thrown: half a UTF-16 pair " + bad, half != null && !half.Readable && half.Notes.Count == 1);
        }
        Check("comments and a trailing comma are tolerated", AddonConfig.Parse("{ /* a note */ \"idleSaver\": {\"enabled\": true,}, }").IdleSaverEnabled);

        // same / different, for "settings changed" in the log
        Check("same: two reads of one file", p.SameAs(AddonConfig.Parse(full)));
        Check("different: one more invited", !p.SameAs(AddonConfig.Parse(full.Replace("\"" + Other + "\"", "\"" + Other + "\",\"76561198000000009\""))));
        Check("different: the switch", !p.SameAs(AddonConfig.Parse(full.Replace("\"idleSaver\":{\"enabled\":true", "\"idleSaver\":{\"enabled\":false"))));
        Check("different: nothing to compare with", !p.SameAs(null));
    }

    // ---- the settings file at start, and Doorman's own copy of the whitelist

    private static bool Same(byte[] a, byte[] b)
    {
        if (a == null || b == null || a.Length != b.Length)
        {
            return false;
        }

        for (int i = 0; i < a.Length; i++)
        {
            if (a[i] != b[i])
            {
                return false;
            }
        }

        return true;
    }

    private static string First(SettingsLook look)
    {
        return look.Lines.Count > 0 ? look.Lines[0].Text : "(no line)";
    }

    private static void Kept()
    {
        string on = "{\"version\":1,\"idleSaver\":{\"enabled\":true,\"frameRate\":10,\"graceSeconds\":15},\"liveFeed\":{\"enabled\":true,\"intervalSeconds\":5},\"invitedOnly\":{\"enabled\":true,\"steamIds\":[\"" + Other + "\",\"" + Invited + "\"]}}";
        string oneListed = "{\"version\":1,\"invitedOnly\":{\"enabled\":true,\"steamIds\":[\"" + Invited + "\"]}}";
        DateTime stamp = new DateTime(2026, 11, 23, 9, 0, 0, DateTimeKind.Utc);

        // a good read keeps the copy; a file that can't be read at the next start uses it
        string folder = Path.Combine(Path.GetTempPath(), "doorman-kept-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            double t = 0d;
            string settings = Path.Combine(folder, "Doorman.json");
            string copy = Path.Combine(folder, "Doorman", "whitelist-last-good.json");
            File.WriteAllText(settings, on);
            byte[] owner = File.ReadAllBytes(settings);

            SettingsKeeper keeper = new SettingsKeeper(folder, () => t);
            Check("kept: the copy lives in Doorman's own folder", keeper.CopyPath == copy && keeper.SettingsPath == settings);
            SettingsLook look = keeper.Look(true);
            Check("kept: a good read is used", look.Apply && keeper.From == SettingsFrom.File && keeper.FileState == SettingsFileState.Read && keeper.Config.InvitedOnlyEnabled && keeper.Config.IdleSaverEnabled);
            Check("kept: a good read writes the copy", File.Exists(copy));
            string copied = File.Exists(copy) ? File.ReadAllText(copy) : "";
            Check("kept: the copy holds the whitelist switch and list and nothing else", copied == "{\"version\":1,\"invitedOnly\":{\"enabled\":true,\"steamIds\":[\"" + Invited + "\",\"" + Other + "\"]}}", copied);
            Check("kept: written under a temp name and renamed, nothing left beside it", Directory.GetFiles(Path.Combine(folder, "Doorman")).Length == 1);
            Check("kept: a good read leaves the owner's file exactly as it is", Same(File.ReadAllBytes(settings), owner));
            Check("kept: a good read is one plain line in the log", look.Lines.Count == 1 && !look.Lines[0].Warning && look.Lines[0].Text.StartsWith("Settings read: "), First(look));
            Check("kept: nothing to say every minute after a good read", keeper.WarningDue() == null);

            File.WriteAllText(settings, oneListed);
            File.SetLastWriteTimeUtc(settings, stamp);
            look = keeper.Look(false);
            Check("kept: a later good read updates the copy", File.ReadAllText(copy) == oneListed && look.Lines.Exists(l => l.Text.StartsWith("Settings changed: ")), File.ReadAllText(copy));

            // while running, a file that can't be read keeps what is in use and leaves the copy alone
            File.WriteAllText(settings, "{\"invitedOnly\":{\"enabled\":tr");
            File.SetLastWriteTimeUtc(settings, stamp.AddMinutes(1));
            byte[] broken = File.ReadAllBytes(settings);
            look = keeper.Look(false);
            Check("running, broken file: the settings in use stay", !look.Apply && keeper.From == SettingsFrom.File && keeper.FileState == SettingsFileState.Unreadable && keeper.Config.InvitedOnlyEnabled && keeper.Config.InvitedSteamIds.Count == 1);
            Check("running, broken file: said once", look.Lines.Count == 1 && look.Lines[0].Warning && look.Lines[0].Text.StartsWith("Settings not used: the settings file is not valid JSON. Keeping: "), First(look));
            Check("running, broken file: the copy is not touched", File.ReadAllText(copy) == oneListed);

            // the next start with that broken file: the whitelist comes from the copy
            t = 1000d;
            SettingsKeeper boot = new SettingsKeeper(folder, () => t);
            look = boot.Look(true);
            Check("start, broken file, a copy: the whitelist comes from the copy",
                look.Apply && boot.From == SettingsFrom.LastGood && boot.FileState == SettingsFileState.Unreadable && boot.Config.InvitedOnlyEnabled && boot.Config.InvitedSteamIds.SetEquals(new[] { Invited }));
            Check("start, broken file, a copy: only the whitelist, everything else at its default",
                !boot.Config.IdleSaverEnabled && boot.Config.LiveFeedEnabled && boot.Config.InvitedOnlyMessage == AddonConfig.DefaultInvitedOnlyMessage);
            Check("start, broken file, a copy: one warning that says so",
                look.Lines.Count == 1 && look.Lines[0].Warning
                && look.Lines[0].Text == "Settings not used: the settings file is not valid JSON. Until Doorman.json can be read, the whitelist comes from Doorman's copy of the last settings it read: idle saver off, status file ON (every 5s), whitelist ON (1 on the list).", First(look));
            bool quiet = boot.WarningDue() == null;
            t = 1061d;
            Check("start, broken file, a copy: not repeated every minute", quiet && boot.WarningDue() == null);
            Check("start, broken file, a copy: the owner's file is left exactly as it is", Same(File.ReadAllBytes(settings), broken));
            Check("start, broken file, a copy: using the copy does not change it", File.ReadAllText(copy) == oneListed);
            look = boot.Look(false);
            Check("start, broken file, a copy: the next look changes nothing", !look.Apply && look.Lines.Count == 0 && boot.From == SettingsFrom.LastGood);
            FeedSnapshot state = new FeedSnapshot { WrittenUtc = stamp, SettingsFile = boot.FileState, SettingsFrom = boot.From };
            using (JsonDocument doc = JsonDocument.Parse(LiveFeed.ToJson(state)))
            {
                JsonElement said = doc.RootElement.GetProperty("settings");
                Check("start, broken file, a copy: the status file says so", said.GetProperty("file").GetString() == "unreadable" && said.GetProperty("from").GetString() == "lastGood");
            }

            File.WriteAllText(settings, on);
            File.SetLastWriteTimeUtc(settings, stamp.AddMinutes(2));
            look = boot.Look(false);
            Check("start, fixed later: the file is used from then on",
                look.Apply && boot.From == SettingsFrom.File && boot.FileState == SettingsFileState.Read && boot.Config.InvitedSteamIds.Count == 2 && boot.Config.IdleSaverEnabled
                && look.Lines.Exists(l => l.Text.StartsWith("Settings read: ")));

            // a file taken away means the defaults, never the copy
            File.Delete(settings);
            look = boot.Look(false);
            Check("removed: back to the defaults, not the copy",
                look.Apply && boot.From == SettingsFrom.Defaults && boot.FileState == SettingsFileState.Missing && boot.Config.SameAs(AddonConfig.Defaults())
                && look.Lines.Exists(l => l.Text.StartsWith("Settings file removed: ")));
            SettingsKeeper none = new SettingsKeeper(folder, () => t);
            look = none.Look(true);
            Check("no file at start: the defaults, even with a copy there",
                look.Apply && none.From == SettingsFrom.Defaults && none.FileState == SettingsFileState.Missing && none.Config.SameAs(AddonConfig.Defaults()) && none.WarningDue() == null
                && look.Lines.Count == 1 && !look.Lines[0].Warning && look.Lines[0].Text.StartsWith("No settings file (Doorman.json): "), First(look));

            // a copy saying the whitelist was off: it stays off, from the copy
            File.WriteAllText(settings, "{\"invitedOnly\":{\"enabled\":false,\"steamIds\":[\"" + Invited + "\"]}}");
            new SettingsKeeper(folder, () => t).Look(true);
            File.WriteAllText(settings, "{");
            SettingsKeeper offCopy = new SettingsKeeper(folder, () => t);
            offCopy.Look(true);
            Check("start, broken file, a copy with the whitelist off: off, from the copy", offCopy.From == SettingsFrom.LastGood && !offCopy.Config.InvitedOnlyEnabled && offCopy.WarningDue() == null);
        }
        finally
        {
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }

        // no copy: the whitelist stays off, a warning every minute, and the status file says so
        string bare = Path.Combine(Path.GetTempPath(), "doorman-kept-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(bare);
        string locked = null;
        try
        {
            double t = 50d;
            string settings = Path.Combine(bare, "Doorman.json");
            File.WriteAllText(settings, "{\"invitedOnly\":{\"enabled\":true,\"steamIds\":[\"" + Invited);
            byte[] broken = File.ReadAllBytes(settings);
            SettingsKeeper boot = new SettingsKeeper(bare, () => t);
            SettingsLook look = boot.Look(true);
            const string Line = "Settings not used: the settings file is not valid JSON. Doorman has no copy of the last settings it read, so the whitelist stays off until Doorman.json can be read.";
            Check("start, broken file, no copy: the whitelist is off, never on for nobody", look.Apply && !boot.Config.InvitedOnlyEnabled && boot.Config.SameAs(AddonConfig.Defaults()));
            Check("start, broken file, no copy: the state says the file can't be read and the defaults are used", boot.From == SettingsFrom.Defaults && boot.FileState == SettingsFileState.Unreadable);
            Check("start, broken file, no copy: a warning at once", look.Lines.Count == 1 && look.Lines[0].Warning && look.Lines[0].Text == Line, First(look));
            t = 109.9d;
            bool notYet = boot.WarningDue() == null;
            t = 110d;
            string again = boot.WarningDue();
            t = 110.1d;
            bool notTwice = boot.WarningDue() == null;
            t = 170d;
            string third = boot.WarningDue();
            Check("start, broken file, no copy: the warning again every minute", notYet && again == Line && notTwice && third == Line, again + " / " + third);
            Check("start, broken file, no copy: the owner's file is left exactly as it is", Same(File.ReadAllBytes(settings), broken));
            Check("start, broken file, no copy: a broken file makes no copy", !Directory.Exists(Path.Combine(bare, "Doorman")));
            FeedSnapshot state = new FeedSnapshot { WrittenUtc = new DateTime(2026, 11, 23, 9, 0, 0, DateTimeKind.Utc), SettingsFile = boot.FileState, SettingsFrom = boot.From };
            using (JsonDocument doc = JsonDocument.Parse(LiveFeed.ToJson(state)))
            {
                JsonElement said = doc.RootElement.GetProperty("settings");
                Check("start, broken file, no copy: the status file says so for the panel",
                    said.GetProperty("file").GetString() == "unreadable" && said.GetProperty("from").GetString() == "defaults" && !doc.RootElement.GetProperty("invitedOnly").GetProperty("on").GetBoolean());
            }

            File.WriteAllText(settings, oneListed);
            File.SetLastWriteTimeUtc(settings, stamp);
            look = boot.Look(false);
            t = 1000d;
            Check("start, fixed later: used, a copy kept, no more warnings",
                look.Apply && boot.From == SettingsFrom.File && boot.Config.InvitedOnlyEnabled && File.Exists(boot.CopyPath) && boot.WarningDue() == null);

            // a copy that can't be read is no copy
            File.WriteAllText(boot.CopyPath, "not json");
            File.WriteAllText(settings, "");
            SettingsKeeper badCopy = new SettingsKeeper(bare, () => t);
            look = badCopy.Look(true);
            Check("start, empty file, a broken copy: counts as no copy",
                badCopy.From == SettingsFrom.Defaults && badCopy.FileState == SettingsFileState.Unreadable && !badCopy.Config.InvitedOnlyEnabled
                && First(look) == "Settings not used: the settings file is empty. Doorman has no copy of the last settings it read, so the whitelist stays off until Doorman.json can be read.", First(look));

            // a file that can't even be opened at start (no read permission) is treated the same way
            File.WriteAllText(settings, oneListed);
            new SettingsKeeper(bare, () => t).Look(true);
            bool blocked = false;
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(settings, UnixFileMode.None);
                locked = settings;
                try { File.ReadAllText(settings); } catch (UnauthorizedAccessException) { blocked = true; }
            }

            // (where permissions can't stop this test's own reads, as root or on Windows, the two checks below pass empty)
            SettingsKeeper shut = new SettingsKeeper(bare, () => t);
            look = shut.Look(true);
            Check("start, file can't be opened, a copy: the whitelist comes from the copy",
                !blocked || (shut.From == SettingsFrom.LastGood && shut.FileState == SettingsFileState.Unreadable && shut.Config.InvitedOnlyEnabled
                && First(look).StartsWith("Settings not used: the settings file couldn't be opened (UnauthorizedAccessException: ")), First(look));
            SettingsLook second = shut.Look(false);
            SettingsLook thirdLook = shut.Look(false);
            Check("start, file can't be opened three looks running: a failing step, the copy still in use",
                !blocked || (second.Failure == null && second.Lines.Count == 0 && thirdLook.Failure is UnauthorizedAccessException && shut.From == SettingsFrom.LastGood));
        }
        finally
        {
            if (locked != null && !OperatingSystem.IsWindows())
            {
                try { File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }

            try { Directory.Delete(bare, true); } catch (IOException) { }
        }
    }

    // ---- invited players only

    private static AddonConfig InvitedOnly(bool on)
    {
        return AddonConfig.Parse("{\"invitedOnly\":{\"enabled\":" + (on ? "true" : "false") + ",\"steamIds\":[\"" + Invited + "\"]}}");
    }

    private static void Invites()
    {
        Check("steam id: a real one", InviteGate.IsSteamId64(Invited));
        Check("steam id: 16 digits", !InviteGate.IsSteamId64("7656119800000000"));
        Check("steam id: 18 digits", !InviteGate.IsSteamId64("765611980000000011"));
        Check("steam id: a letter", !InviteGate.IsSteamId64("7656119800000000a"));
        Check("steam id: wrong start", !InviteGate.IsSteamId64("12345678901234567"));
        Check("steam id: the mod's stand-in for its own hidden player", !InviteGate.IsSteamId64("ghost_host") && !InviteGate.IsSteamId64("0"));
        Check("steam id: empty and null", !InviteGate.IsSteamId64("") && !InviteGate.IsSteamId64(null));
        Check("steam id: other digit shapes", !InviteGate.IsSteamId64("７６５６１１９８０００００００１"));

        // the whole range of personal accounts, not the first digits: new accounts will start 7656120
        Check("steam id: the lowest (account 1)", InviteGate.IsSteamId64("76561197960265729"));
        Check("steam id: the first of the IDs starting 7656120", InviteGate.IsSteamId64("76561200000000001"));
        Check("steam id: the highest (account 4294967295)", InviteGate.IsSteamId64("76561202255233023"));
        Check("steam id: the ends are the constants", InviteGate.IsSteamId64(InviteGate.LowestSteamId64) && InviteGate.IsSteamId64(InviteGate.HighestSteamId64));
        Check("steam id: one below the lowest (account 0)", !InviteGate.IsSteamId64("76561197960265728"));
        Check("steam id: one above the highest", !InviteGate.IsSteamId64("76561202255233024"));
        Check("steam id: 17 digits far above the range", !InviteGate.IsSteamId64("86561198000000001"));
        Check("steam id: a leading space", !InviteGate.IsSteamId64(" " + Invited) && !InviteGate.IsSteamId64(" 7656119800000000"));
        Check("steam id: a trailing space", !InviteGate.IsSteamId64(Invited + " ") && !InviteGate.IsSteamId64("7656119800000000 "));
        Check("steam id: a trailing newline", !InviteGate.IsSteamId64(Invited + "\n") && !InviteGate.IsSteamId64("7656119800000000\n"));
        Check("steam id: 17 fullwidth digits", !InviteGate.IsSteamId64("７６５６１１９８０００００００００１"));

        AddonConfig on = InvitedOnly(true);
        AddonConfig off = InvitedOnly(false);

        ConnectionIdentity confirmedInvited = new ConnectionIdentity { ConfirmedSteamId = Invited, ReportedSteamId = Invited, ServerConfirmsIdentity = true };
        ConnectionIdentity confirmedOther = new ConnectionIdentity { ConfirmedSteamId = Other, ReportedSteamId = Other, ServerConfirmsIdentity = true };

        // switched off: everybody, always
        Check("off: an invited player", InviteGate.Decide(off, confirmedInvited) == InviteVerdict.Allow);
        Check("off: anybody else", InviteGate.Decide(off, confirmedOther) == InviteVerdict.Allow);
        Check("off: somebody Steam has not confirmed", InviteGate.Decide(off, new ConnectionIdentity { ServerConfirmsIdentity = true }) == InviteVerdict.Allow);
        Check("off: no settings at all", InviteGate.Decide(null, confirmedOther) == InviteVerdict.Allow);
        Check("off: the defaults", InviteGate.Decide(AddonConfig.Defaults(), confirmedOther) == InviteVerdict.Allow);

        // switched on, the mod's Steam authentication on (Steam confirms every player)
        Check("on: Steam confirmed an invited player", InviteGate.Decide(on, confirmedInvited) == InviteVerdict.Allow);
        Check("on: Steam confirmed somebody not on the list", InviteGate.Decide(on, confirmedOther) == InviteVerdict.TurnAway);
        Check("on: still in the Steam check", InviteGate.Decide(on, new ConnectionIdentity { ServerConfirmsIdentity = true }) == InviteVerdict.Wait);
        Check("on: the game CLAIMS an invited ID but Steam has not confirmed it", InviteGate.Decide(on, new ConnectionIdentity { ReportedSteamId = Invited, ServerConfirmsIdentity = true }) == InviteVerdict.Wait);
        Check("on: claims an invited ID, Steam confirms a different one", InviteGate.Decide(on, new ConnectionIdentity { ReportedSteamId = Invited, ConfirmedSteamId = Other, ServerConfirmsIdentity = true }) == InviteVerdict.TurnAway);
        Check("on: claims another ID, Steam confirms an invited one", InviteGate.Decide(on, new ConnectionIdentity { ReportedSteamId = Other, ConfirmedSteamId = Invited, ServerConfirmsIdentity = true }) == InviteVerdict.Allow);
        Check("on: all the way in with nothing confirmed is not left in", InviteGate.Decide(on, new ConnectionIdentity { ReportedSteamId = Invited, ServerConfirmsIdentity = true, JoinFinished = true }) == InviteVerdict.TurnAway);
        Check("on: a confirmed ID that is not a Steam ID counts as not confirmed", InviteGate.Decide(on, new ConnectionIdentity { ConfirmedSteamId = "ghost_host", ServerConfirmsIdentity = true }) == InviteVerdict.Wait);
        Check("on: the server's own hidden player is never turned away", InviteGate.Decide(on, new ConnectionIdentity { IsLoopback = true, ServerConfirmsIdentity = true, JoinFinished = true }) == InviteVerdict.Allow);
        Check("on: an empty list turns everybody away", InviteGate.Decide(AddonConfig.Parse("{\"invitedOnly\":{\"enabled\":true}}"), confirmedInvited) == InviteVerdict.TurnAway);
        const string Newer = "76561200000000001";
        AddonConfig newerOn = AddonConfig.Parse("{\"invitedOnly\":{\"enabled\":true,\"steamIds\":[\"" + Newer + "\"]}}");
        Check("on: an invited player whose ID starts 7656120 is let in", InviteGate.Decide(newerOn, new ConnectionIdentity { ConfirmedSteamId = Newer, ReportedSteamId = Newer, ServerConfirmsIdentity = true }) == InviteVerdict.Allow);
        Check("on: a player whose ID starts 7656120 and is not on the list is turned away, not left waiting", InviteGate.Decide(on, new ConnectionIdentity { ConfirmedSteamId = Newer, ReportedSteamId = Newer, ServerConfirmsIdentity = true }) == InviteVerdict.TurnAway);

        // the mod starts its Steam check's limit again on each hello, so the wait has its own end
        Check("wait: the mod's default gives 90 seconds", InviteGate.LongestWaitSeconds(30) == 90d && InviteGate.LongestWaitSeconds(0) == 90d);
        Check("wait: a 60 second check gives 150, and it never passes 270", InviteGate.LongestWaitSeconds(60) == 150d && InviteGate.LongestWaitSeconds(100000) == 270d);
        Check("wait: just inside is still waiting", InviteGate.Decide(on, new ConnectionIdentity { ServerConfirmsIdentity = true, SteamCheckSeconds = 60, WaitedSeconds = 149.9d }) == InviteVerdict.Wait);
        Check("wait: at the end, unconfirmed is turned away, whatever ID it claims", InviteGate.Decide(on, new ConnectionIdentity { ReportedSteamId = Invited, ServerConfirmsIdentity = true, SteamCheckSeconds = 60, WaitedSeconds = 150d }) == InviteVerdict.TurnAway);
        Check("wait: Steam's yes counts however late", InviteGate.Decide(on, new ConnectionIdentity { ConfirmedSteamId = Invited, ServerConfirmsIdentity = true, SteamCheckSeconds = 60, WaitedSeconds = 900d }) == InviteVerdict.Allow);

        // switched on, a server that does not ask Steam: the reported ID is all there is
        Check("no Steam check: reported and invited", InviteGate.Decide(on, new ConnectionIdentity { ReportedSteamId = Invited }) == InviteVerdict.Allow);
        Check("no Steam check: reported and not invited", InviteGate.Decide(on, new ConnectionIdentity { ReportedSteamId = Other }) == InviteVerdict.TurnAway);
        Check("no Steam check: nothing reported yet", InviteGate.Decide(on, new ConnectionIdentity()) == InviteVerdict.Wait);
        Check("no Steam check: in with nothing reported", InviteGate.Decide(on, new ConnectionIdentity { JoinFinished = true }) == InviteVerdict.TurnAway);

        // without the Steam check the wait has the same end: a connection that never reports an ID is not left open
        Check("no Steam check: nothing reported, just inside the wait is still waiting", InviteGate.Decide(on, new ConnectionIdentity { SteamCheckSeconds = 30, WaitedSeconds = 89.9d }) == InviteVerdict.Wait);
        Check("no Steam check: nothing reported by the end of the wait is turned away", InviteGate.Decide(on, new ConnectionIdentity { SteamCheckSeconds = 30, WaitedSeconds = 90d }) == InviteVerdict.TurnAway);
        Check("no Steam check: the same end as with the Steam check, whatever the mod's limit",
            InviteGate.Decide(on, new ConnectionIdentity { SteamCheckSeconds = 60, WaitedSeconds = 149.9d }) == InviteVerdict.Wait
            && InviteGate.Decide(on, new ConnectionIdentity { SteamCheckSeconds = 60, WaitedSeconds = 150d }) == InviteVerdict.TurnAway
            && InviteGate.Decide(on, new ConnectionIdentity { WaitedSeconds = 90d }) == InviteVerdict.TurnAway);
        Check("no Steam check: a report that is no Steam ID is nothing reported", InviteGate.Decide(on, new ConnectionIdentity { ReportedSteamId = "ghost_host", SteamCheckSeconds = 30, WaitedSeconds = 90d }) == InviteVerdict.TurnAway);
        Check("no Steam check: an invited ID reported late is still let in", InviteGate.Decide(on, new ConnectionIdentity { ReportedSteamId = Invited, SteamCheckSeconds = 30, WaitedSeconds = 900d }) == InviteVerdict.Allow);
        Check("no Steam check: switched off, nobody is turned away however long", InviteGate.Decide(off, new ConnectionIdentity { SteamCheckSeconds = 30, WaitedSeconds = 900d }) == InviteVerdict.Allow);
    }

    // ---- one decision per connection, and nobody not on the list stays

    private static void Book()
    {
        InviteBook book = new InviteBook();
        DateTime when = new DateTime(2026, 10, 30, 20, 0, 0, DateTimeKind.Utc);
        string a = InviteBook.Key(1, when);
        string b = InviteBook.Key(2, when);

        Check("book: a connection is its client number and its start time", a != b && a != InviteBook.Key(1, when.AddSeconds(1)) && a == InviteBook.Key(1, when));

        // let in once, never looked at again, whatever the list does later
        book.BeginRound();
        Check("book: a new connection needs a decision", book.NeedsDecision(a, 10d));
        Check("book: let in does nothing to the connection", book.Record(a, InviteVerdict.Allow, 10d) == InviteAction.Nothing);
        book.EndRound();
        book.BeginRound();
        Check("book: let in stays let in, however long it plays", !book.NeedsDecision(a, 100000d));
        book.EndRound();
        Check("book: being let in is not being turned away", book.Tries(a) == 0);

        // still in the Steam check: asked again next look, nothing remembered
        book = new InviteBook();
        book.BeginRound();
        Check("book: in the Steam check needs a decision", book.NeedsDecision(b, 10d));
        Check("book: in the Steam check nothing happens to it", book.Record(b, InviteVerdict.Wait, 10d) == InviteAction.Nothing);
        Check("book: in the Steam check nothing is remembered", book.Count == 0 && book.Tries(b) == 0);
        book.EndRound();
        book.BeginRound();
        Check("book: still in the Steam check, asked again on the very next look", book.NeedsDecision(b, 10.25d));
        Check("book: Steam then says it is on the list", book.Record(b, InviteVerdict.Allow, 10.25d) == InviteAction.Nothing);
        Check("book: and it is in", !book.NeedsDecision(b, 11d));
        book.EndRound();

        // turned away: told once, then closed directly while it is still there
        book = new InviteBook();
        book.BeginRound();
        Check("away: needs a decision", book.NeedsDecision(a, 20d));
        Check("away: the first time it is told, then disconnected", book.Record(a, InviteVerdict.TurnAway, 20d) == InviteAction.TellAndDisconnect);
        Check("away: one try so far", book.Tries(a) == 1);
        book.EndRound();
        book.BeginRound();
        Check("away: gets a moment to go", !book.NeedsDecision(a, 20.25d) && !book.NeedsDecision(a, 22.9d));
        book.EndRound();
        book.BeginRound();
        Check("away: still here after 3 seconds needs a decision again", book.NeedsDecision(a, 23d));
        Check("away: and this time the connection is closed directly", book.Record(a, InviteVerdict.TurnAway, 23d) == InviteAction.DisconnectNow);
        Check("away: two tries", book.Tries(a) == 2);
        book.EndRound();
        book.BeginRound();
        Check("away: the next try waits 3 seconds too", !book.NeedsDecision(a, 25.9d) && book.NeedsDecision(a, 26d));
        Check("away: and closes directly again", book.Record(a, InviteVerdict.TurnAway, 26d) == InviteAction.DisconnectNow && book.Tries(a) == 3);
        book.EndRound();

        // added to the list while it was being turned away
        book.BeginRound();
        Check("away: added to the list in time, looked at again", book.NeedsDecision(a, 29d));
        Check("away: and let in", book.Record(a, InviteVerdict.Allow, 29d) == InviteAction.Nothing);
        Check("away: and left alone from then on", !book.NeedsDecision(a, 1000d));
        book.EndRound();

        // leaving: a connection the look did not see is forgotten, the others are kept
        book = new InviteBook();
        book.BeginRound();
        book.NeedsDecision(a, 30d);
        book.Record(a, InviteVerdict.Allow, 30d);
        book.NeedsDecision(b, 30d);
        book.Record(b, InviteVerdict.TurnAway, 30d);
        book.EndRound();
        Check("gone: two remembered", book.Count == 2);
        book.BeginRound();
        book.NeedsDecision(a, 31d);
        book.EndRound();
        Check("gone: the one that left is forgotten", book.Count == 1 && book.Tries(b) == 0);
        book.BeginRound();
        Check("gone: the one that stayed is still let in", !book.NeedsDecision(a, 32d));
        book.EndRound();
        book.BeginRound();
        book.EndRound();
        Check("gone: nobody connected, nothing remembered", book.Count == 0);

        // the same client number on a new connection is a new decision
        book = new InviteBook();
        book.BeginRound();
        book.NeedsDecision(a, 40d);
        book.Record(a, InviteVerdict.Allow, 40d);
        book.EndRound();
        string again = InviteBook.Key(1, when.AddMinutes(5));
        book.BeginRound();
        Check("again: the same number on a new connection needs a decision", book.NeedsDecision(again, 41d));
        book.EndRound();

        // the wait is counted from the first look, across looks, and forgotten with the connection
        book = new InviteBook();
        book.BeginRound();
        book.NeedsDecision(a, 100d);
        book.Record(a, InviteVerdict.Wait, 100d);
        book.EndRound();
        book.BeginRound();
        book.NeedsDecision(a, 190d);
        Check("wait: counted from the first look", book.Waited(a, 190d) == 90d);
        book.EndRound();
        book.BeginRound();
        book.EndRound();
        Check("wait: forgotten with the connection", book.Waited(a, 200d) == 0d);

        // without the Steam check, a connection that never reports an ID: left alone for the wait, then disconnected
        AddonConfig gate = InvitedOnly(true);
        book = new InviteBook();
        string silent = InviteBook.Key(3, when);
        bool leftAlone = true;
        for (double t = 500d; t < 590d; t += 0.25d)
        {
            book.BeginRound();
            if (book.NeedsDecision(silent, t)
                && book.Record(silent, InviteGate.Decide(gate, new ConnectionIdentity { SteamCheckSeconds = 30, WaitedSeconds = book.Waited(silent, t) }), t) != InviteAction.Nothing)
            {
                leftAlone = false;
            }

            book.EndRound();
        }

        Check("no Steam check, no ID: left alone for the 90 seconds of the wait", leftAlone);
        book.BeginRound();
        book.NeedsDecision(silent, 590d);
        Check("no Steam check, no ID: at 90 seconds told and disconnected", book.Record(silent, InviteGate.Decide(gate, new ConnectionIdentity { SteamCheckSeconds = 30, WaitedSeconds = book.Waited(silent, 590d) }), 590d) == InviteAction.TellAndDisconnect);
        book.EndRound();
        book.BeginRound();
        Check("no Steam check, no ID: still there 3 seconds later, closed directly",
            book.NeedsDecision(silent, 593d) && book.Record(silent, InviteGate.Decide(gate, new ConnectionIdentity { SteamCheckSeconds = 30, WaitedSeconds = book.Waited(silent, 593d) }), 593d) == InviteAction.DisconnectNow);
        book.EndRound();

        // an empty round after nothing, and the switch going off
        book = new InviteBook();
        book.BeginRound();
        book.EndRound();
        Check("clear: nothing to do with nothing", book.Count == 0);
        book.BeginRound();
        book.NeedsDecision(a, 50d);
        book.Record(a, InviteVerdict.Allow, 50d);
        book.Clear();
        Check("clear: the switch going off forgets everybody", book.Count == 0);
        book.BeginRound();
        Check("clear: the next switch-on checks everybody", book.NeedsDecision(a, 51d));
        book.EndRound();
    }

    // ---- which Steam ID is shown for a connection

    private static void Shown()
    {
        Check("shown: Steam's word", InviteGate.IdToShow(new ConnectionIdentity { ConfirmedSteamId = Invited, ReportedSteamId = Invited, ServerConfirmsIdentity = true }) == Invited);
        Check("shown: Steam's word over the game's", InviteGate.IdToShow(new ConnectionIdentity { ConfirmedSteamId = Invited, ReportedSteamId = Other, ServerConfirmsIdentity = true }) == Invited);
        Check("shown: a game's claim during the Steam check is not shown", InviteGate.IdToShow(new ConnectionIdentity { ReportedSteamId = Invited, ServerConfirmsIdentity = true }) == "");
        Check("shown: nothing yet", InviteGate.IdToShow(new ConnectionIdentity { ServerConfirmsIdentity = true }) == "");
        Check("shown: a confirmed value that is no Steam ID is not shown", InviteGate.IdToShow(new ConnectionIdentity { ConfirmedSteamId = "ghost_host", ServerConfirmsIdentity = true }) == "");
        Check("shown: a server that does not ask Steam shows what the game reports", InviteGate.IdToShow(new ConnectionIdentity { ReportedSteamId = Other }) == Other);
        Check("shown: a server that does not ask Steam, a report that is no Steam ID", InviteGate.IdToShow(new ConnectionIdentity { ReportedSteamId = "12" }) == "");
        Check("shown: a confirmed ID starting 7656120", InviteGate.IdToShow(new ConnectionIdentity { ConfirmedSteamId = "76561200000000001", ServerConfirmsIdentity = true }) == "76561200000000001");

        // a player's name on its way to the log: their own game chooses it
        Check("name: an ordinary name is left alone", StepHealth.OneLine("Mick the Dealer", 64) == "Mick the Dealer");
        Check("name: a line break cannot start a new log line", StepHealth.OneLine("Mick\r\n[Doorman] Ready.", 64) == "Mick [Doorman] Ready.");
        Check("name: nothing is empty", StepHealth.OneLine(null, 64) == "" && StepHealth.OneLine("", 64) == "");
        Check("name: only spaces is empty", StepHealth.OneLine(" \t ", 64) == "");
        Check("name: cut to length", StepHealth.OneLine(new string('a', 200), 64).Length == 64);
    }

    // ---- idle saver

    private static void Idle()
    {
        double t = 0d;
        IdlePolicy idle = new IdlePolicy(() => t);

        Check("idle: off by default", !idle.IsIdle && idle.WaitMilliseconds(1d) == 0);
        idle.ServerReady();
        t = 1000d;
        Check("idle: ready but switched off never waits", !idle.IsIdle && idle.WaitMilliseconds(1d) == 0);

        // switched on: only after the server is ready and a quiet stretch
        t = 0d;
        idle = new IdlePolicy(() => t);
        idle.Configure(true, 10, 15);
        t = 100d;
        Check("idle: not while the server is still starting", !idle.IsIdle);
        idle.ServerReady();
        Check("idle: not the moment it is ready", !idle.IsIdle);
        t = 114.9d;
        Check("idle: not before the quiet stretch is over", !idle.IsIdle);
        t = 115d;
        Check("idle: after 15 quiet seconds", idle.IsIdle);
        Check("idle: a 2ms frame waits out the rest of 100ms", idle.WaitMilliseconds(2d) == 98);
        Check("idle: a frame that already took 100ms does not wait", idle.WaitMilliseconds(100d) == 0);
        Check("idle: a frame that took longer does not wait", idle.WaitMilliseconds(250d) == 0);
        Check("idle: part milliseconds round up", idle.WaitMilliseconds(99.5d) == 1);

        // a connection starting is full speed at once, before anybody has counted it
        idle.ConnectionStarted();
        Check("join: full speed the instant a connection starts", !idle.IsIdle && idle.WaitMilliseconds(2d) == 0);
        t = 200d;
        Check("join: stays at full speed however long the join takes", !idle.IsIdle);
        idle.ReportConnections(1);
        t = 5000d;
        Check("join: full speed for as long as somebody is connected", !idle.IsIdle && idle.Connections == 1);
        idle.ReportConnections(2);
        idle.ReportConnections(1);
        t = 5100d;
        Check("join: one of two leaving changes nothing", !idle.IsIdle);

        // the last one leaves
        idle.ReportConnections(0);
        Check("leave: not slow the moment the last player goes", !idle.IsIdle);
        t = 5114d;
        idle.ReportConnections(0);
        Check("leave: still full speed inside the quiet stretch", !idle.IsIdle);
        t = 5115.1d;
        idle.ReportConnections(0);
        Check("leave: slow again 15 seconds after the last player left", idle.IsIdle);

        // a connection that starts and is counted as nobody (refused: server full) still gets its stretch
        idle.ConnectionStarted();
        idle.ReportConnections(0);
        Check("refused: full speed after a connection that came to nothing", !idle.IsIdle);
        t = 5131d;
        idle.ReportConnections(0);
        Check("refused: slow again after the quiet stretch", idle.IsIdle);

        // a save: full speed from the moment it starts until a short tail after it is reported finished
        idle.SaveStarted();
        Check("save: full speed the moment a save starts", !idle.IsIdle && idle.WaitMilliseconds(2d) == 0);
        t = 5136d;
        Check("save: still full speed while it runs", !idle.IsIdle);
        idle.SaveFinished();
        t = 5145.9d;
        Check("save: a short full-speed tail after it is reported finished", !idle.IsIdle);
        t = 5146.1d;
        Check("save: slow again 10 seconds after the save finished, not a minute", idle.IsIdle);
        idle.SaveStarted();
        t = 5200d;
        Check("save: a save nobody reports finished holds full speed for a minute", !idle.IsIdle);
        t = 5206.2d;
        Check("save: and no longer", idle.IsIdle);
        idle.SaveStarted();
        idle.ConnectionStarted();
        idle.SaveFinished();
        idle.ReportConnections(1);
        t = 5300d;
        Check("save: finishing a save never makes a server with a player on it slow", !idle.IsIdle);
        idle.ReportConnections(0);
        t = 5316d;
        idle.ReportConnections(0);
        Check("save: slow again once that player has gone", idle.IsIdle);

        // switching
        idle.Configure(false, 10, 15);
        Check("switch off while idle: full speed at once", !idle.IsIdle && idle.WaitMilliseconds(1d) == 0);
        idle.Configure(true, 10, 15);
        Check("switch on while running: a quiet stretch first", !idle.IsIdle);
        t = 5332d;
        Check("switch on while running: then slow", idle.IsIdle);
        idle.Configure(true, 2, 15);
        Check("a new idle rate while idle applies without a gap", idle.IsIdle && idle.WaitMilliseconds(0d) == 500);
        idle.Configure(true, 0, 15);
        Check("the rule keeps the rate inside 2 to 60 by itself", idle.IdleFrameRate == 2);
        idle.Configure(true, 1000, 15);
        Check("the rule keeps the rate inside 2 to 60 by itself (high)", idle.IdleFrameRate == 60 && idle.WaitMilliseconds(0d) == 17);

        // stopping
        idle.ServerStopping();
        Check("stopping: never slow while the server shuts down", !idle.IsIdle);

        // odd input
        idle = new IdlePolicy(() => t);
        idle.Configure(true, 10, 0);
        idle.ServerReady();
        Check("no quiet stretch asked for: idle at once when ready and empty", idle.IsIdle);
        idle.ReportConnections(-3);
        Check("a negative count is nobody", idle.Connections == 0 && idle.IsIdle);
        bool threw = false;
        try { new IdlePolicy(null); } catch (ArgumentNullException) { threw = true; }
        Check("a missing clock is refused", threw);
    }

    // ---- live feed

    private static void Feed()
    {
        DateTime written = new DateTime(2026, 10, 9, 19, 30, 5, DateTimeKind.Utc);
        FeedSnapshot empty = new FeedSnapshot
        {
            AddonVersion = "1.0.0",
            WrittenUtc = written,
            ReadyUtc = written.AddMinutes(-10),
            ClockAvailable = true,
            Day = 12,
            Hour = 7,
            Minute = 5,
            MaxPlayers = 16,
            SaveFilesUtc = written.AddMinutes(-3),
            IdleSaverOn = true,
            IdleNow = true,
            IdleFrameRate = 10,
            NormalFrameRate = 60,
            MeasuredFrameRate = 9.96d
        };

        string json = LiveFeed.ToJson(empty);
        string expected = "{\"format\":1,\"addon\":\"1.0.0\",\"written\":\"2026-10-09T19:30:05Z\",\"writtenUnix\":1791574205,\"ready\":\"2026-10-09T19:20:05Z\","
            + "\"clock\":{\"available\":true,\"day\":12,\"hour\":7,\"minute\":5,\"time\":\"07:05\"},"
            + "\"lastSave\":{\"files\":\"2026-10-09T19:27:05Z\",\"reported\":null},"
            + "\"playerCount\":0,\"maxPlayers\":16,\"players\":[],"
            + "\"frameRate\":{\"idleSaver\":true,\"idleNow\":true,\"idleLimit\":10,\"normalLimit\":60,\"measured\":10},"
            + "\"invitedOnly\":{\"on\":false,\"checking\":false,\"listed\":0},"
            + "\"settings\":{\"file\":\"read\",\"from\":\"file\"}}";
        Check("feed: nobody connected, exact text", json == expected, json);

        FeedSnapshot two = new FeedSnapshot { AddonVersion = "1.0.0", WrittenUtc = written, MaxPlayers = 16, NormalFrameRate = 60, IdleFrameRate = 10, InvitedOnlyOn = true, InvitedCount = 3 };
        two.Players.Add(new FeedPlayer { Name = "Mick \"the\" <b>Dealer</b> \\ é\n", SteamId = Invited, ConnectedUtc = written.AddSeconds(-125), Joined = true, HasPosition = true, X = -12.34f, Z = 45.678f });
        two.Players.Add(new FeedPlayer { Name = null, SteamId = null, ConnectedUtc = written.AddSeconds(5), Joined = false, HasPosition = false });
        two.Players.Add(new FeedPlayer { Name = "NaN", SteamId = Other, ConnectedUtc = written, Joined = true, HasPosition = true, X = float.NaN, Z = 1f });
        string text = LiveFeed.ToJson(two);
        using (JsonDocument doc = JsonDocument.Parse(text))
        {
            JsonElement root = doc.RootElement;
            JsonElement players = root.GetProperty("players");
            Check("feed: it is valid JSON whatever a player is called", players.GetArrayLength() == 3);
            Check("feed: the name comes back exactly", players[0].GetProperty("name").GetString() == "Mick \"the\" <b>Dealer</b> \\ é\n");
            Check("feed: Steam ID as text (a 17-digit number does not survive JavaScript)", players[0].GetProperty("steamId").ValueKind == JsonValueKind.String && players[0].GetProperty("steamId").GetString() == Invited);
            Check("feed: time connected", players[0].GetProperty("connected").GetString() == "2026-10-09T19:28:00Z" && players[0].GetProperty("seconds").GetInt64() == 125);
            Check("feed: position to one decimal", players[0].GetProperty("x").GetDouble() == -12.3d && players[0].GetProperty("z").GetDouble() == 45.7d, players[0].GetRawText());
            Check("feed: a player still being let in has no position and is marked", players[1].GetProperty("x").ValueKind == JsonValueKind.Null && players[1].GetProperty("z").ValueKind == JsonValueKind.Null && !players[1].GetProperty("joined").GetBoolean());
            Check("feed: missing name and ID are empty text, never null", players[1].GetProperty("name").GetString() == "" && players[1].GetProperty("steamId").GetString() == "");
            Check("feed: time connected is never negative", players[1].GetProperty("seconds").GetInt64() == 0);
            Check("feed: a position that is not a number is left out", players[2].GetProperty("x").ValueKind == JsonValueKind.Null && players[2].GetProperty("z").ValueKind == JsonValueKind.Null);
            Check("feed: the count matches the list", root.GetProperty("playerCount").GetInt32() == 3);
            Check("feed: clock not available says so and gives no numbers", !root.GetProperty("clock").GetProperty("available").GetBoolean() && !root.GetProperty("clock").TryGetProperty("day", out _));
            Check("feed: no save yet is null twice", root.GetProperty("lastSave").GetProperty("files").ValueKind == JsonValueKind.Null && root.GetProperty("lastSave").GetProperty("reported").ValueKind == JsonValueKind.Null);
            Check("feed: not measured yet is null", root.GetProperty("frameRate").GetProperty("measured").ValueKind == JsonValueKind.Null);
            Check("feed: ready not known is null", root.GetProperty("ready").ValueKind == JsonValueKind.Null);
            Check("feed: invited only shows the switch and the size of the list, never the list", root.GetProperty("invitedOnly").GetProperty("on").GetBoolean() && root.GetProperty("invitedOnly").GetProperty("listed").GetInt32() == 3 && !text.Contains("steamIds"));
            Check("feed: on, but the check has not run, is not checking", !root.GetProperty("invitedOnly").GetProperty("checking").GetBoolean());
        }

        two.InvitedChecking = true;
        using (JsonDocument doc = JsonDocument.Parse(LiveFeed.ToJson(two)))
        {
            JsonElement invited = doc.RootElement.GetProperty("invitedOnly");
            Check("feed: on and the check running is checking", invited.GetProperty("on").GetBoolean() && invited.GetProperty("checking").GetBoolean());
        }

        two.InvitedOnlyOn = false;
        using (JsonDocument doc = JsonDocument.Parse(LiveFeed.ToJson(two)))
        {
            Check("feed: switched off is never checking, whatever the step last did", !doc.RootElement.GetProperty("invitedOnly").GetProperty("checking").GetBoolean());
        }

        FeedSnapshot longNames = new FeedSnapshot { WrittenUtc = written };
        longNames.Players.Add(new FeedPlayer { Name = new string('a', 300000), ConnectedUtc = written });
        longNames.Players.Add(new FeedPlayer { Name = new string('b', 63) + "\U0001F600" + "c", ConnectedUtc = written });
        using (JsonDocument doc = JsonDocument.Parse(LiveFeed.ToJson(longNames)))
        {
            JsonElement named = doc.RootElement.GetProperty("players");
            Check("feed: a name of any length is cut to 64", named[0].GetProperty("name").GetString() == new string('a', 64));
            Check("feed: the cut never splits a two-part character", named[1].GetProperty("name").GetString() == new string('b', 63));
        }

        Check("feed: one line, no growth with time", !json.Contains("\n") && LiveFeed.ToJson(empty).Length == json.Length);

        // the file itself: replaced whole, nothing left beside it
        string folder = Path.Combine(Path.GetTempPath(), "ssaddon-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string path = Path.Combine(folder, "Doorman.live.json");
            Check("file: first write", LiveFeed.WriteAtomic(path, json) && File.ReadAllText(path) == json);
            Check("file: no byte-order mark (PHP's json_decode refuses one)", File.ReadAllBytes(path)[0] == (byte)'{');
            Check("file: second write replaces the first", LiveFeed.WriteAtomic(path, text) && File.ReadAllText(path) == text);
            Check("file: no temp file left behind", Directory.GetFiles(folder).Length == 1);
            for (int i = 0; i < 200; i++)
            {
                LiveFeed.WriteAtomic(path, i % 2 == 0 ? json : text);
            }

            Check("file: 200 writes later there is still one file", Directory.GetFiles(folder).Length == 1 && new FileInfo(path).Length == System.Text.Encoding.UTF8.GetByteCount(text));
            Check("file: a folder that is not there is a quiet no", !LiveFeed.WriteAtomic(Path.Combine(folder, "missing", "x.json"), json));

            // last save time from the save folder's own files
            string save = Path.Combine(folder, "DedicatedServerSave");
            Check("save time: no folder yet", LiveFeed.NewestSaveFileUtc(save) == null && LiveFeed.NewestSaveFileUtc(null) == null && LiveFeed.NewestSaveFileUtc("") == null);
            Directory.CreateDirectory(save);
            Check("save time: an empty folder", LiveFeed.NewestSaveFileUtc(save) == null);
            File.WriteAllText(Path.Combine(save, "Game.json"), "{}");
            File.WriteAllText(Path.Combine(save, "Time.json"), "{}");
            File.WriteAllText(Path.Combine(save, "notes.txt"), "not a save file");
            DateTime older = new DateTime(2026, 10, 9, 18, 0, 0, DateTimeKind.Utc);
            DateTime newer = new DateTime(2026, 10, 9, 18, 30, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(Path.Combine(save, "Game.json"), older);
            File.SetLastWriteTimeUtc(Path.Combine(save, "Time.json"), newer);
            File.SetLastWriteTimeUtc(Path.Combine(save, "notes.txt"), newer.AddHours(5));
            Check("save time: the newest of the save's own files", LiveFeed.NewestSaveFileUtc(save) == newer, LiveFeed.NewestSaveFileUtc(save).ToString());
        }
        finally
        {
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
    }

    // ---- failure lines (each step on its own; the log says what fails without filling up)

    private static void Steps()
    {
        double t = 0d;
        StepHealth step = new StepHealth("whitelist check", () => t);

        Check("step: a step that never failed says nothing when it works", step.Succeeded() == null && !step.Failing);
        Check("step: worked just now", step.WorkedWithin(5d));
        t = 6d;
        Check("step: worked, but not within the window", !step.WorkedWithin(5d));
        step.Succeeded();

        string first = step.Failed(new InvalidOperationException("Clients is gone"));
        Check("step: the first failure is said at once, with the exception", first == "Whitelist check failed, and is tried again each time: InvalidOperationException: Clients is gone.", first);
        Check("step: failing, so not working within any window", step.Failing && !step.WorkedWithin(1000d) && step.FailuresInARow == 1);

        // the same failure four times a second for almost five minutes: no more lines
        int lines = 0;
        for (int i = 1; i < 1199; i++)
        {
            t = 6d + i * 0.25d;
            if (step.Failed(new InvalidOperationException("Clients is gone")) != null)
            {
                lines++;
            }
        }

        Check("step: the same failure again is only counted", lines == 0 && step.FailuresInARow == 1199, lines.ToString());
        t = 306d;
        string again = step.Failed(new InvalidOperationException("Clients is gone"));
        Check("step: five minutes on it is said again, with a count", again == "Whitelist check is still failing (1198 failures since the last line): InvalidOperationException: Clients is gone.", again);
        t = 307d;
        Check("step: and then quiet again", step.Failed(new InvalidOperationException("Clients is gone")) == null);

        // a different failure: said, but never two lines within 10 seconds
        t = 310d;
        Check("step: a new kind inside 10 seconds of the last line waits", step.Failed(new NullReferenceException("Object reference not set")) == null);
        t = 316.5d;
        string newer = step.Failed(new NullReferenceException("Object reference not set"));
        Check("step: a new kind is said once the 10 seconds are up", newer == "Whitelist check failed in a new way (2 failures since the last line): NullReferenceException: Object reference not set.", newer);
        t = 330d;
        Check("step: flipping back to a kind already said is only counted", step.Failed(new InvalidOperationException("Clients is gone")) == null && step.Failed(new NullReferenceException("Object reference not set")) == null);

        // works again
        t = 331d;
        string back = step.Succeeded();
        Check("step: one line when it works again", back == "Whitelist check is working again after 1205 failures.", back);
        Check("step: and it is working", !step.Failing && step.FailuresInARow == 0 && step.WorkedWithin(5d));
        Check("step: no second working line", step.Succeeded() == null);
        t = 332d;
        string relapse = step.Failed(new InvalidOperationException("Clients is gone"));
        Check("step: after working, the old failure is a first failure again", relapse != null && relapse.StartsWith("Whitelist check failed, and is tried again each time: "), relapse);
        step.Succeeded();

        // a message that changes every time (an index, a name) cannot fill the log
        StepHealth noisy = new StepHealth("player count", () => t);
        int noisyLines = 0;
        for (int i = 0; i < 5000; i++)
        {
            t = 1000d + i;
            if (noisy.Failed(new ArgumentOutOfRangeException("index", "Index " + i + " was out of range")) != null)
            {
                noisyLines++;
            }
        }

        Check("step: changing messages give at most 16 kinds, then a line every five minutes", noisyLines <= StepHealth.MaxKinds + (int)(5000 / StepHealth.RepeatSeconds) + 1, noisyLines.ToString());
        Check("step: and still at least the first", noisyLines >= 1);

        // what a line carries
        StepHealth plain = new StepHealth("writing the status file", () => t);
        string reason = plain.Failed(null, "Doorman.live.json could not be written five times in a row");
        Check("step: a plain reason without an exception type", reason == "Writing the status file failed, and is tried again each time: Doorman.live.json could not be written five times in a row.", reason);
        plain.Succeeded();
        string odd = plain.Failed("IOException", "line one\nline two\t\r  end");
        Check("step: one line, whatever the message holds", odd == "Writing the status file failed, and is tried again each time: IOException: line one line two end.", odd);
        plain.Succeeded();
        string longOne = plain.Failed("IOException", new string('x', 1000));
        Check("step: a long message is cut", longOne.Length < StepHealth.MaxDetail + 100, longOne.Length.ToString());
        plain.Succeeded();
        Check("step: nothing at all to say still says something", plain.Failed((Exception)null) == "Writing the status file failed, and is tried again each time: no reason given.");
        bool threw = false;
        try { new StepHealth("x", null); } catch (ArgumentNullException) { threw = true; }
        Check("step: a missing clock is refused", threw);
    }
}
