using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Caesar;
using Diogenes.Translation;

namespace Diogenes.UI
{
    // The control units in the car and their fault memories, shared by the quick test and fault pages
    public partial class App
    {
        const int DiagnosticBaudrate = 500000;

        int SeenLibraryVersion = -1;
        int SeenUnitCount = -1;

        public DateTime? LastTest => Units.Max(u => u.Tested);
        public int TotalFaults => Units.Sum(u => u.FaultCount);
        public string Vin => Units.Select(u => u.Vin).FirstOrDefault(v => v?.Length == 17);

        // every frame, only does something when a unit or CBF was added
        void MatchUnitsToCbfs()
        {
            if (SeenLibraryVersion == CbfLibrary.Version && SeenUnitCount == Units.Count)
            {
                return;
            }
            SeenLibraryVersion = CbfLibrary.Version;
            SeenUnitCount = Units.Count;
            foreach (var unit in Units)
            {
                unit.Cbf = CbfLibrary.Find(unit);
            }
        }

        // The whole start of a job in one click: find the control units, read their faults, open the ones worth
        // watching with the user's CBFs, and connect
        public void StartDiagnosis()
        {
            CurrentPage = Page.QuickTest;
            RunQuickTest(search: Units.Count == 0, thenConnect: true);
        }

        // one row of the list, on the page about just that control unit
        public void OpenUnit(ControlUnit unit, UnitPage.Tab tab = UnitPage.Tab.Overview)
        {
            Unit.Current = tab;
            SwitchMain(BestDefinition(unit), Page.Unit);
        }

        void ConnectAfterTest()
        {
            // what was open last time may have been in another car
            if (!CbfLoaded || Units.All(u => u.RequestId != PrimarySlot.RequestId || !u.Answered))
            {
                var first = Units.FirstOrDefault(u => u.RequestId == 0x7E0 && u.Answered) ?? Units.FirstOrDefault(u => u.Answered);
                if (first is null)
                {
                    return;
                }
                OpenEcu(BestDefinition(first));
            }
            if (Settings.UseMatchingCbf)
            {
                SwapToCbfs(Units);
            }
            // live data and the gearbox page need these two, whatever else is open
            foreach (int id in new[] { 0x7E0, 0x7E1 })
            {
                var unit = Units.FirstOrDefault(u => u.RequestId == id && u.Answered);
                if (unit != null && EcuSlots.All(s => s.RequestId != id))
                {
                    AddExtra(BestDefinition(unit));
                }
            }
            ConnectNow();
        }

        // Asks every control unit for its faults. search = look for control units first, always done the first time
        public void RunQuickTest(bool search, bool thenConnect = false)
        {
            bool worked = false;
            var target = Units;
            var known = target.ToList();
            bool save = !IsDemoCar;
            search |= known.Count == 0;
            var likely = known.Select(u => u.RequestId).Concat(EcuSlots.Select(s => s.RequestId))
                .Concat(CbfLibrary.Entries.SelectMany(e => e.Addresses).Select(a => a.RequestId))
                .Append(0x7E0).Append(0x7E1).Distinct().ToList();

            RunOnOwnConnection("Quick test", connection =>
            {
                var cancel = AllowCancel();
                var units = known;
                float start = 0;
                if (search)
                {
                    List<(int request, int response)> found;
                    using (var bus = connection.OpenCanBus(DiagnosticBaudrate))
                    {
                        found = VehicleScan.FindControlUnits(bus, likely, (part, text) => Report(part * 0.6f, text), cancel);
                    }
                    if (found.Count == 0)
                    {
                        throw new Exception("No control unit answered.\n\nSwitch the ignition on and check that the plug is all the way in, then try again.");
                    }
                    units = found.Select(f => known.FirstOrDefault(u => u.RequestId == f.request && u.ResponseId == f.response)
                        ?? new ControlUnit { RequestId = f.request, ResponseId = f.response }).ToList();
                    // ones that were there before and aren't now are worth knowing about
                    foreach (var gone in known.Except(units))
                    {
                        gone.Error = "did not answer the last search";
                        gone.Faults = null;
                        gone.Tested = DateTime.Now;
                    }
                    var all = units.Union(known).OrderBy(u => u.RequestId).ToList();
                    OnMainThread(() =>
                    {
                        target.Clear();
                        target.AddRange(all);
                    });
                    start = 0.6f;
                }
                for (int i = 0; i < units.Count; i++)
                {
                    cancel.ThrowIfCancellationRequested();
                    Report(start + (1 - start) * i / units.Count, $"Testing control unit {i + 1} of {units.Count}");
                    if (search || units[i].VariantId < 0)
                    {
                        VehicleScan.Identify(connection, units[i], Trace);
                    }
                    VehicleScan.ReadFaults(connection, units[i], Trace);
                }
                FindMeanings(units);
                int faults = units.Sum(u => u.FaultCount);
                Console.WriteLine($"Quick test: {units.Count(u => u.Answered)} control units answered, {(faults == 0 ? "no faults stored" : $"{faults} fault(s) stored")}");
                worked = true;
            }, () =>
            {
                SeenUnitCount = -1;
                if (save)
                {
                    Settings.Save();
                }
                if (worked && thenConnect)
                {
                    ConnectAfterTest();
                }
            });
        }

        void Report(float progress, string text)
        {
            Progress = progress;
            ProgressText = text;
        }

        public void AskEraseFaults(List<ControlUnit> units)
        {
            int faults = units.Sum(u => u.FaultCount);
            string where = units.Count == 1 ? units[0].Name : $"{units.Count} control units";
            ConfirmDangerous($"Erase the faults in {where}?",
                $"This erases {(faults == 1 ? "1 fault" : $"{faults} faults")} and the data stored with {(faults == 1 ? "it" : "them")}. Save a report first if you might need it later. A fault whose cause is still there comes back." +
                (units.Any(u => u.RequestId == 0x7E0) ? "\n\nFor the engine this also resets the readiness monitors, which an emissions test checks. They need a few drives to complete again." : ""),
                () => EraseFaults(units));
        }

        void EraseFaults(List<ControlUnit> units)
        {
            var refused = new List<string>();
            bool finished = false;
            RunOnOwnConnection("Erasing faults", connection =>
            {
                for (int i = 0; i < units.Count; i++)
                {
                    Report((float)i / units.Count, $"Erasing {units[i].Name}");
                    string error = VehicleScan.EraseFaults(connection, units[i], Trace);
                    Console.WriteLine($"Erase faults in {units[i].Name}: {error ?? "done"}");
                    if (error != null)
                    {
                        refused.Add($"{units[i].Name}: {error}");
                    }
                }
                FindMeanings(units);
                finished = true;
            }, () =>
            {
                if (!finished)
                {
                    return;
                }
                var lines = new List<string>(refused);
                var left = units.Where(u => u.FaultCount > 0).ToList();
                if (left.Count > 0)
                {
                    lines.Add("These are still there or came straight back, so their cause probably still exists:");
                    lines.AddRange(left.SelectMany(u => u.Faults.Select(f => $"{u.Name}: {f.Code} ({f.State.ToLowerInvariant()})")));
                }
                var unread = units.Where(u => u.Error != null).ToList();
                if (unread.Count > 0)
                {
                    lines.Add($"Could not be read back: {string.Join(", ", unread.Select(u => u.Name))}");
                }
                ShowMessage(refused.Count > 0 ? "Some faults were not erased" : "Faults erased", lines.Count > 0 ? string.Join("\n", lines) : "No faults are stored any more.");
            });
        }

        // right after connecting: the control units that are open anyway, over their own channels
        public void ReadOpenFaults()
        {
            var jobs = EcuSlots.Where(s => s.Connected && s.RequestId > 0).Select(s => (slot: s, unit: UnitFor(s), codes: s.Codes)).ToList();
            RunBackground("Reading faults", () =>
            {
                foreach (var (slot, unit, codes) in jobs)
                {
                    FaultMemoryReader.Result result;
                    try
                    {
                        result = FaultMemoryReader.Read(slot.Channel, slot.Name, codes);
                    }
                    catch (Exception ex)
                    {
                        result = new FaultMemoryReader.Result { Error = ex.Message };
                    }
                    OnMainThread(() =>
                    {
                        using (Tr.Use(slot.Container))
                        {
                            FaultMemoryReader.TakeTexts(result.Faults);
                        }
                        VehicleScan.Store(unit, result, keepOld: true);
                    });
                }
            });
        }

        // Background thread. Control units that aren't open have their CBF read just for the fault texts
        void FindMeanings(List<ControlUnit> units)
        {
            foreach (var unit in units.Where(u => u.FaultCount > 0))
            {
                var faults = unit.Faults;
                var open = EcuSlots.FirstOrDefault(s => s.RequestId == unit.RequestId && !s.IsBuiltIn);
                var cbf = CbfLibrary.Find(unit);
                CaesarContainer container = open?.Container;
                if (container is null && cbf != null)
                {
                    ProgressText = $"Looking up the faults in {cbf.FileName}";
                    try
                    {
                        using (LogBuffer.Mute())
                        {
                            container = new CaesarContainer(File.ReadAllBytes(cbf.Path));
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"Could not look up faults in {cbf.FileName}: {ex.Message}");
                    }
                }
                if (container is null)
                {
                    continue;
                }
                var ecu = container.CaesarECUs[0];
                var version = ecu.ECUVariants.FirstOrDefault(v => unit.VariantId >= 0 && v.VariantPatterns.Any(p => (p.VariantID & 0xFFFF) == unit.VariantId));
                FaultMemoryReader.Describe(faults, version != null && version.DTCs.Length > 0 ? version.DTCs : ecu.GlobalDTCs);
                OnMainThread(() =>
                {
                    using (Tr.Use(container))
                    {
                        FaultMemoryReader.TakeTexts(faults);
                    }
                });
            }
        }

        public void SaveReport()
        {
            string path = FileDialogs.SaveFile("Save the test report", "Web page (*.html)|*.html|All files (*.*)|*.*", $"Diogenes report {DateTime.Now:yyyy-MM-dd HH.mm}.html");
            if (path is null)
            {
                return;
            }
            try
            {
                File.WriteAllText(path, TestReport.Html(Units, Vin, Adapter?.Name, Vitals.Snapshot()));
                Console.WriteLine($"Report saved to {path}");
                ShowMessage("Report saved", $"{path}\n\nIt opens in any web browser and prints on one or two pages." + (Vin is null ? "" : "\n\nIt contains the car's VIN, keep that in mind before posting it publicly."));
            }
            catch (Exception ex)
            {
                ShowMessage("Could not save the report", ex.Message);
            }
        }
    }
}
