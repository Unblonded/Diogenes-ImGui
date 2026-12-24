using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;

namespace Diogenes
{
    // The amg-menu app (github.com/Unblonded/amg-menu) switches the AMG menu in the IC204 instrument cluster on and off.
    // Everything that touches the car stays in there. This only finds it, sets the config it starts with and opens it.
    public static class AmgMenuApp
    {
        public class Config
        {
            public string Id;       // the name in amg-menu's config.txt
            public string Group;
            public string Name;
            public string Note;
        }

        // the same list and names as in amg-menu
        public static readonly Config[] Configs =
        {
            New("COLOR_5POT_AIR4", "Color", "AMG CLS W218", "Confirmed on a CLS W218: three dials with Airmatic"),
            New("COLOR_5POT_AIR1", "Color", "AMG Color airmatic I"),
            New("COLOR_5POT_AIR2", "Color", "AMG Color airmatic II"),
            New("COLOR_5POT_AIR3", "Color", "AMG Color airmatic III"),
            New("COLOR_5POT_V1", "Color", "AMG Color sport"),
            New("COLOR_5POT_V2", "Color", "AMG Color basic"),
            New("COLOR_3POT", "Color", "AMG 3-pot", "Without Airmatic"),
            New("COLOR_3POT_AIR", "Color", "AMG 3-pot plus", "Without Airmatic"),
            New("MONO_FULL_V3", "Monochrome", "AMG Mono full"),
            New("MONO_FULL_V1", "Monochrome", "AMG Mono basic I"),
            New("MONO_FULL_V2", "Monochrome", "AMG Mono basic II"),
            New("MONO_MINI", "Monochrome", "AMG Mono sport"),
            New("MONO_MINI_AIR", "Monochrome", "AMG Mono airmatic"),
            New("OFF", "Off", "AMG menu off", "Clears the setting"),
        };

        // what amg-menu uses when nothing was picked yet
        public const string DefaultConfig = "COLOR_5POT_AIR4";
        const string ConfigKey = "amg_preset=";

        static Config New(string id, string group, string name, string note = null) => new Config { Id = id, Group = group, Name = name, Note = note };

        // it's only made for the Mac here, the Windows build of Diogenes doesn't show the page
        public static bool Supported => OperatingSystem.IsMacOS();

        static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        // where the app keeps its settings and backups, wherever it is installed
        public static string DataFolder => Path.Combine(Home, "amg-menu");
        static string ConfigPath => Path.Combine(DataFolder, "config.txt");
        static string JournalPath => Path.Combine(DataFolder, "backups", "ic204_write_journal.log");

        public class State
        {
            public string AppPath;      // null when it isn't there
            public bool Running;
            public Config Config;
            public DateTime? LastWrite;
            public string LastCoding;   // hex bytes, null when the log has no finished write
            public bool LastWasOff;
        }

        // reads files and the process list, so not on every frame
        public static State Look(string chosenApp)
        {
            var state = new State { AppPath = Find(chosenApp), Running = IsRunning(), Config = ReadConfig() };
            ReadLastWrite(state);
            return state;
        }

        // the app the user picked, otherwise the newest one in the usual places
        public static string Find(string chosenApp)
        {
            if (IsApp(chosenApp))
            {
                return chosenApp;
            }
            return new[]
            {
                Path.Combine(DataFolder, "build-release", "amg-menu.app"),
                Path.Combine(DataFolder, "build", "amg-menu.app"),
                Path.Combine(Home, "Applications", "amg-menu.app"),
                "/Applications/amg-menu.app",
            }.Where(IsApp).OrderByDescending(p => File.GetLastWriteTimeUtc(Executable(p))).FirstOrDefault();
        }

        static string Executable(string app) => Path.Combine(app, "Contents", "MacOS", "amg-menu");
        public static bool IsApp(string path) => !string.IsNullOrEmpty(path) && File.Exists(Executable(path));

        static bool IsRunning()
        {
            var found = Process.GetProcessesByName("amg-menu");
            foreach (var process in found)
            {
                process.Dispose();
            }
            return found.Length > 0;
        }

        static Config ReadConfig()
        {
            string id = null;
            try
            {
                if (File.Exists(ConfigPath))
                {
                    id = File.ReadLines(ConfigPath).LastOrDefault(l => l.StartsWith(ConfigKey))?.Substring(ConfigKey.Length).Trim();
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
            }
            return Configs.FirstOrDefault(c => c.Id == id) ?? Configs.First(c => c.Id == DefaultConfig);
        }

        // changes only the config line, the rest of the file belongs to amg-menu
        public static void SaveConfig(Config config)
        {
            Directory.CreateDirectory(DataFolder);
            var lines = File.Exists(ConfigPath) ? File.ReadAllLines(ConfigPath).Where(l => !l.StartsWith(ConfigKey)).ToList() : new List<string>();
            lines.Add(ConfigKey + config.Id);
            string temp = ConfigPath + ".new";
            File.WriteAllText(temp, string.Join("\n", lines) + "\n");
            File.Move(temp, ConfigPath, true);
        }

        // "20261116_195322  result: Write verified: 0x1D0 now FF FF ... FF. Cluster restarted..."
        static void ReadLastWrite(State state)
        {
            const string marker = "result: Write verified: 0x1D0 now ";
            try
            {
                string line = File.Exists(JournalPath) ? File.ReadLines(JournalPath).LastOrDefault(l => l.Contains(marker)) : null;
                if (line is null)
                {
                    return;
                }
                string coding = line.Substring(line.IndexOf(marker) + marker.Length).Split('.')[0].Trim();
                if (line.Length < 15 || coding.Length == 0 || !DateTime.TryParseExact(line.Substring(0, 15), "yyyyMMdd_HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
                {
                    return;
                }
                state.LastWrite = time;
                state.LastCoding = coding;
                state.LastWasOff = coding.Split(' ').All(b => b == "FF");
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
            }
        }

        // brings it to the front when it is open already
        public static void Open(string app)
        {
            var start = new ProcessStartInfo("open") { RedirectStandardError = true, UseShellExecute = false };
            start.ArgumentList.Add(app);
            using var process = Process.Start(start);
            string error = process.StandardError.ReadToEnd().Trim();
            process.WaitForExit();
            if (process.ExitCode != 0)
            {
                throw new Exception($"amg-menu could not be opened. {error}");
            }
        }
    }
}
