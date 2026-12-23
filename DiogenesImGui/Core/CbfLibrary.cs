using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Caesar;
using CaesarConnection.ComParam;
using Diogenes.Translation;

namespace Diogenes
{
    // What's worth knowing about a CBF file without opening it again
    public class CbfEntry
    {
        public class Address
        {
            public int RequestId { get; set; }
            public int ResponseId { get; set; }
            public int Baudrate { get; set; }
            public bool Kwp { get; set; }
        }

        public string Path { get; set; }
        public string EcuName { get; set; }             // null when the file isn't readable
        public string Description { get; set; }         // German
        public List<Address> Addresses { get; set; } = new List<Address>();
        public List<int> VariantIds { get; set; } = new List<int>();
        public List<string> Provides { get; set; } = new List<string>();    // ids of the vitals it has
        public List<string> Actions { get; set; }       // ids of the one-click actions it has, null in an index from an older version

        [JsonIgnore] public string FileName => System.IO.Path.GetFileName(Path);
        [JsonIgnore] public string EnglishDescription => string.IsNullOrWhiteSpace(Description) ? "" : Tr.Text(Description, Tr.Kind.Sentence);
    }

    // Keeps an index of the CBF files in the user's own folders, so the app can pick the right one for a control
    // unit by itself instead of making them look for it. The index is cached, each file is only parsed once.
    public static class CbfLibrary
    {
        const int MaxFiles = 600;

        static string CachePath => Path.Combine(AppSettings.SettingsFolder, "cbf-library.json");

        // file path, size and date -> entry
        static Dictionary<string, CbfEntry> Cache = null;
        static readonly object CacheLock = new object();
        static int Generation = 0;

        public static List<CbfEntry> Entries { get; private set; } = new List<CbfEntry>();
        public static int Pending { get; private set; }
        public static int Version { get; private set; }     // goes up whenever Entries changed

        static string KeyFor(FileInfo info) => $"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";

        // the folders picked in Settings, plus wherever CBFs were opened from before
        public static List<string> Folders()
        {
            var settings = AppSettings.Current;
            return settings.CbfFolders.Concat(settings.RecentCbfFiles.Concat(settings.ExtraCbfFiles).Where(f => !BuiltInEcus.IsBuiltIn(f)).Select(Path.GetDirectoryName))
                .Where(d => !string.IsNullOrEmpty(d) && Directory.Exists(d)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        // call from the main thread, onChanged also runs there
        public static void Refresh(Action<Action> onMainThread)
        {
            int generation = ++Generation;
            var folders = Folders();
            Task.Run(() =>
            {
                try
                {
                    LoadCache();
                    var files = new List<FileInfo>();
                    foreach (string folder in folders)
                    {
                        try
                        {
                            files.AddRange(new DirectoryInfo(folder).EnumerateFiles("*.cbf", new EnumerationOptions { MatchCasing = MatchCasing.CaseInsensitive, IgnoreInaccessible = true }));
                        }
                        catch (Exception)
                        {
                            // unreadable folder, skip it
                        }
                    }
                    files = files.Where(f => !f.Name.StartsWith("._")).DistinctBy(f => f.FullName).Take(MaxFiles).ToList();

                    List<CbfEntry> Known()
                    {
                        lock (CacheLock)
                        {
                            return files.Select(f => Cache.TryGetValue(KeyFor(f), out var entry) ? entry : null).Where(e => e?.EcuName != null).ToList();
                        }
                    }

                    List<FileInfo> missing;
                    lock (CacheLock)
                    {
                        missing = files.Where(f => !Cache.ContainsKey(KeyFor(f))).OrderBy(f => f.Length).ToList();
                    }
                    Publish(onMainThread, generation, Known(), missing.Count);

                    for (int i = 0; i < missing.Count && generation == Generation; i++)
                    {
                        var entry = Analyze(missing[i].FullName);
                        lock (CacheLock)
                        {
                            Cache[KeyFor(missing[i])] = entry;
                        }
                        Publish(onMainThread, generation, Known(), missing.Count - i - 1);
                    }
                    if (missing.Count > 0)
                    {
                        SaveCache();
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Could not look through the CBF folders: {ex.Message}");
                }
            });
        }

        static void Publish(Action<Action> onMainThread, int generation, List<CbfEntry> entries, int pending)
        {
            onMainThread(() =>
            {
                if (generation == Generation)
                {
                    Entries = entries;
                    Pending = pending;
                    Version++;
                }
            });
        }

        static void LoadCache()
        {
            lock (CacheLock)
            {
                if (Cache != null)
                {
                    return;
                }
                try
                {
                    Cache = File.Exists(CachePath) ? JsonSerializer.Deserialize<Dictionary<string, CbfEntry>>(File.ReadAllText(CachePath)) : null;
                    foreach (string old in Cache?.Where(x => x.Value.EcuName != null && x.Value.Actions is null).Select(x => x.Key).ToList() ?? new List<string>())
                    {
                        Cache.Remove(old);
                    }
                }
                catch (Exception)
                {
                    // damaged cache, it is simply built again
                }
                Cache ??= new Dictionary<string, CbfEntry>();
            }
        }

        static void SaveCache()
        {
            try
            {
                string json;
                lock (CacheLock)
                {
                    json = JsonSerializer.Serialize(Cache);
                }
                Directory.CreateDirectory(AppSettings.SettingsFolder);
                File.WriteAllText(CachePath, json);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Could not save the CBF index: {ex.Message}");
            }
        }

        static CbfEntry Analyze(string path)
        {
            var entry = new CbfEntry { Path = path };
            // the parser prints debug notes for some files, keep them out of the log
            using (LogBuffer.Mute())
            {
                try
                {
                    byte[] bytes = File.ReadAllBytes(path);
                    if (!CaesarContainer.VerifyChecksum(bytes, out _))
                    {
                        return entry;
                    }
                    var container = new CaesarContainer(bytes);
                    var ecu = container.CaesarECUs.FirstOrDefault();
                    if (ecu is null)
                    {
                        return entry;
                    }
                    var texts = container.CaesarCTFHeader?.CtfLanguages?.FirstOrDefault();
                    string Text(int id) => texts is null || id < 0 || id >= texts.StringEntries.Count ? "" : texts.StringEntries[id] ?? "";

                    entry.Description = Text(ecu.EcuDescription_CTF).Split('\n')[0].Trim();
                    foreach (var iface in ecu.ECUInterfaceSubtypes)
                    {
                        int Value(string name) => iface.CommunicationParameters.FirstOrDefault(p => p.ParamName == name)?.ComParamValue ?? 0;
                        if (Value(CP.REQUEST_CANIDENTIFIER) > 0)
                        {
                            entry.Addresses.Add(new CbfEntry.Address
                            {
                                RequestId = Value(CP.REQUEST_CANIDENTIFIER),
                                ResponseId = Value(CP.RESPONSE_CANIDENTIFIER),
                                Baudrate = Value(CP.BAUDRATE),
                                Kwp = iface.ParentInterfaceIndex < ecu.ECUInterfaces.Count && ecu.ECUInterfaces[iface.ParentInterfaceIndex].Qualifier == "KW2C3PE",
                            });
                        }
                    }
                    entry.VariantIds = ecu.ECUVariants.SelectMany(v => v.VariantPatterns).Select(p => p.VariantID & 0xFFFF).Distinct().ToList();
                    entry.Provides = VitalCatalog.WhatCbfProvides(ecu, Text);
                    entry.Actions = QuickActions.In(ecu);
                    entry.EcuName = ecu.Qualifier;
                }
                catch (Exception)
                {
                    // not a CBF this app can read. Remembered so it isn't tried again on every start
                    entry.EcuName = null;
                }
            }
            return entry;
        }

        // the CBF for a control unit found in the car: same address, and preferably one that knows its software version
        public static CbfEntry Find(ControlUnit unit)
        {
            return Entries.Where(e => e.Addresses.Any(a => a.RequestId == unit.RequestId && a.ResponseId == unit.ResponseId && a.Kwp == unit.Kwp))
                .OrderByDescending(e => unit.VariantId >= 0 && e.VariantIds.Contains(unit.VariantId)).ThenBy(e => e.FileName).FirstOrDefault();
        }

        public static bool KnowsVersion(CbfEntry entry, ControlUnit unit) => unit.VariantId >= 0 && entry.VariantIds.Contains(unit.VariantId);
    }
}
