using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.RegularExpressions;
using Caesar;
using Diogenes.Translation;
using ImGuiNET;

namespace Diogenes.UI
{
    // The 7G-Tronic (722.9) at a glance: fluid temperature and level check, gears, pressures, shift quality and adaptation.
    // Without a CBF only the temperature is known, the rest needs the gearbox's CBF (VGSNAG2).
    public class GearboxPage
    {
        // address of the gearbox control unit, fixed by ISO 15765-4
        const int GearboxRequestId = 0x7E1;

        static AppSettings Settings => AppSettings.Current;

        // what to show, and the CBF command it comes from
        static readonly (string command, string label)[] Overview =
        {
            ("DT_End_of_line_Test_Istgang", "Gear"),
            ("DT_End_of_line_Test_Zielgang", "Target gear"),
            ("DT_End_of_line_Test_Waehlhebel_intern", "Selector lever"),
            ("DT_End_of_line_Test_Fahrprogramm", "Drive program"),
            ("DT_End_of_line_Test_Ueberbrueckungskupplungs_Status", "Lock-up clutch"),
            ("DT_End_of_line_Test_Wandlerschlupfdrehzahl", "Converter slip"),
            ("DT_End_of_line_Test_DrehzahldifferenzSoll", "Target slip"),
            ("DT_End_of_line_Test_Motormoment", "Engine torque"),
            ("DT_End_of_line_Test_Abtriebsdrehzahl_gefiltert", "Output shaft speed"),
            ("DT_End_of_line_Test_Notlauf", "Limp mode"),
        };

        static readonly (string command, string label)[] Pressures =
        {
            ("DT_Ventile_Arbeitsdruck", "Working pressure"),
            ("DT_Ventile_Druck_KueB", "Lock-up clutch"),
            ("DT_Ventile_Druck_K1", "Clutch K1"),
            ("DT_Ventile_Druck_K2", "Clutch K2"),
            ("DT_Ventile_Druck_K3", "Clutch K3"),
            ("DT_Ventile_Druck_B1", "Brake B1"),
            ("DT_Ventile_Druck_B2_BR", "Brakes B2 and BR"),
            ("DT_Ventile_Druck_B3", "Brake B3"),
        };

        const string TemperatureCommand = "DT_End_of_line_Test_Getriebeoeltemperatur";
        const string ShiftQualityPrefix = "DT_Schaltqualitaet_";

        // Routines that only restart learned values, or save them. The control unit has more (valve calibration, coding,
        // immobilizer), those are left out on purpose because the values they wipe can't be learned again by driving
        static readonly (string command, string label, string explanation)[] Routines =
        {
            ("RT_Routine_EEProm_KA_i_Starten", "Reset clutch adaptation", "Forgets what the gearbox learned about filling its shift clutches and brakes. Usually done after a repair or fluid change that changed how it shifts."),
            ("RT_Routine_EEProm_KUEB_i_Starten", "Reset lock-up clutch adaptation", "Forgets what it learned about the torque converter's lock-up clutch."),
            ("RT_Routine_EEProm_CCSQ_i_Starten", "Reset shift quality records", "Clears the recorded shift quality grades. Doesn't change how it shifts."),
            ("RT_Adaptionsdaten_KA_EEPROM_Schreiben_Starten", "Save clutch adaptation now", "Stores the values it has learned so far instead of waiting until the ignition is off."),
            ("RT_Adaptionsdaten_KUEB_EEPROM_Schreiben_Starten", "Save lock-up clutch adaptation now", "Same for the torque converter's lock-up clutch."),
        };

        class Item
        {
            public string Label;
            public VitalCatalog.Source Source;
            public VitalCatalog.Reading Last;

            public string Text
            {
                get
                {
                    if (Last is null || Last.Error != null)
                    {
                        return "--";
                    }
                    if (Last.Number is double n)
                    {
                        var (value, unit) = VitalCatalog.ToDisplay(n, Source.UnitText, Settings.UsUnits);
                        return $"{VitalCatalog.FormatNumber(value)} {unit}".Trim();
                    }
                    return string.IsNullOrWhiteSpace(Last.Text) ? "--" : Last.Text;
                }
            }
        }

        readonly App App;
        EcuSlot Slot;
        Item Temperature;
        List<Item> OverviewItems = new List<Item>();
        List<Item> PressureItems = new List<Item>();
        List<Item> QualityItems = new List<Item>();
        DateTime NextPoll = DateTime.MinValue;
        bool QualityPending = false;
        int PanType = 0;    // 0 = not chosen yet

        public GearboxPage(App app)
        {
            App = app;
        }

        public void NotifyCbfOrVariantChange()
        {
            Slot = App.EcuSlots.FirstOrDefault(s => s.RequestId == GearboxRequestId);
            Temperature = null;
            OverviewItems.Clear();
            PressureItems.Clear();
            QualityItems.Clear();
            if (Slot is null)
            {
                return;
            }
            var wanted = new HashSet<string>(Overview.Concat(Pressures).Select(x => x.command)) { TemperatureCommand };
            List<VitalCatalog.Source> sources;
            using (Tr.Use(Slot.Container))
            {
                sources = VitalCatalog.FindReadableValues(Slot.Ecu, Slot.Services.Where(s => s != null && (wanted.Contains(s.Qualifier) || (s.Qualifier.StartsWith(ShiftQualityPrefix) && !s.Qualifier.Contains("_Dump_")))), Slot);
                if (Slot.IsBuiltIn)
                {
                    sources.AddRange(VitalCatalog.FindReadableValues(Slot.Ecu, Slot.Services.Where(s => s.Qualifier.Contains("fluid_temperature")), Slot));
                }
            }
            List<Item> Pick((string command, string label)[] list) => list
                .Select(x => (x.label, source: sources.FirstOrDefault(s => s.Service.Qualifier == x.command))).Where(x => x.source != null)
                .Select(x => new Item { Label = x.label, Source = x.source }).ToList();

            OverviewItems = Pick(Overview);
            PressureItems = Pick(Pressures);
            Temperature = Pick(new[] { (TemperatureCommand, "Fluid temperature") }).FirstOrDefault()
                ?? (Slot.IsBuiltIn ? sources.Select(s => new Item { Label = "Fluid temperature", Source = s }).FirstOrDefault() : null);
            QualityItems = sources.Where(s => s.Service.Qualifier.StartsWith(ShiftQualityPrefix))
                .Select(s => new Item { Label = s.Service.Name_CTF >= 0 ? s.Name : Tr.Qualifier(s.Service.Qualifier), Source = s }).ToList();
        }

        bool Connected => Slot != null && Slot.Connected && App.Connected;

        // ---------------------------------------------------------------- reading

        void Tick()
        {
            if (!Connected || App.BusyAtAll || (DateTime.Now < NextPoll && !QualityPending))
            {
                return;
            }
            var items = OverviewItems.Concat(PressureItems).Append(Temperature).Where(i => i != null).ToList();
            if (QualityPending)
            {
                items.AddRange(QualityItems);
            }
            QualityPending = false;
            // several values come out of one answer, ask for each answer once
            var groups = items.GroupBy(i => Convert.ToHexString(i.Source.Service.RequestBytes)).ToList();
            var answers = new Dictionary<string, byte[]>();
            var slot = Slot;
            App.RunBackground("Reading the gearbox", () =>
            {
                foreach (var group in groups)
                {
                    answers[group.Key] = slot.Channel?.Send(group.First().Source.Service.RequestBytes) ?? Array.Empty<byte>();
                }
            }, () =>
            {
                NextPoll = DateTime.Now.AddSeconds(Math.Max(0.25f, Settings.VitalsInterval));
                using (Tr.Use(slot.Container))
                {
                    foreach (var group in groups)
                    {
                        answers.TryGetValue(group.Key, out byte[] answer);
                        foreach (var item in group)
                        {
                            item.Last = VitalCatalog.Decode(item.Source, answer);
                        }
                    }
                }
            }, quiet: true);
        }

        // ---------------------------------------------------------------- drawing

        public void Draw()
        {
            Widgets.PageTitle("7G-Tronic", "The 722.9 gearbox: fluid, gears, pressures and what it has learned.");
            if (Slot is null)
            {
                Widgets.EmptyState(Icons.Cog, "The gearbox isn't open", "Its fluid temperature and faults work without any files. With the gearbox's CBF you also get gears, pressures and adaptation.");
                float width = Widgets.S(220);
                Widgets.CenterNext(width);
                if (Widgets.PrimaryButton($"{Icons.Add}  Open the gearbox", Theme.Accent, new Vector2(width, 0), !App.Busy))
                {
                    var unit = App.Units.FirstOrDefault(u => u.RequestId == GearboxRequestId);
                    App.AddExtra(unit is null ? BuiltInEcus.Gearbox : App.BestDefinition(unit));
                }
                return;
            }
            Tick();
            if (!Connected)
            {
                Widgets.Pill(Slot.Error != null && App.Connected ? $"The gearbox didn't connect: {Slot.Error}" : "Not connected, press Connect at the top", Slot.Error != null && App.Connected ? Theme.Warn : Theme.Dim);
                ImGui.Spacing();
            }

            bool wide = ImGui.GetContentRegionAvail().X > Widgets.S(860);
            if (ImGui.BeginTable("top", wide ? 2 : 1, ImGuiTableFlags.SizingStretchProp))
            {
                if (wide)
                {
                    ImGui.TableSetupColumn("fluid", ImGuiTableColumnFlags.WidthStretch, 1.1f);
                    ImGui.TableSetupColumn("state", ImGuiTableColumnFlags.WidthStretch, 1f);
                }
                ImGui.TableNextColumn();
                Widgets.AutoCard("fluidcard", DrawFluid);
                ImGui.TableNextColumn();
                if (OverviewItems.Count > 0)
                {
                    Widgets.AutoCard("statecard", DrawState);
                }
                else
                {
                    Widgets.AutoCard("cbfcard", DrawNeedsCbf);
                }
                ImGui.EndTable();
            }
            if (PressureItems.Count > 0)
            {
                Widgets.AutoCard("pressurecard", DrawPressures);
            }
            if (QualityItems.Count > 0)
            {
                Widgets.AutoCard("qualitycard", DrawQuality);
            }
            DrawAdaptation();
        }

        void DrawFluid()
        {
            Widgets.Heading("Fluid temperature");
            double? celsius = Temperature?.Last?.Number;
            Fonts.Push(Fonts.Display);
            ImGui.PushStyleColor(ImGuiCol.Text, celsius is null ? Theme.Dim : celsius >= 125 ? Theme.Bad : celsius >= 110 ? Theme.Warn : Theme.Text);
            ImGui.TextUnformatted(Temperature?.Text ?? "--");
            ImGui.PopStyleColor();
            Fonts.Pop();
            Widgets.Dim(celsius is null ? (Temperature?.Last?.Error ?? "Shown once connected")
                : celsius >= 125 ? "Overheating. Stop and let it cool with the engine idling."
                : celsius >= 110 ? "Hot. The fluid ages quickly if it stays like this."
                : celsius < 40 ? "Still cold, shifts can be firmer until it is warm."
                : "Normal is about 70 to 100 °C when driving.");

            ImGui.Dummy(new Vector2(0, Widgets.S(6)));
            Widgets.Heading("Checking the fluid level");
            Widgets.Dim("There is no dipstick. With the engine running and the car level, the level is right when fluid only drips from the overflow pipe behind the drain plug. That is only true at one temperature, which depends on the oil pan:");
            if (Widgets.Radio("Bevelled pan edge, white or green pipe: 45 °C", PanType == 45))
            {
                PanType = 45;
            }
            if (Widgets.Radio("Straight pan edge, black pipe: 35 °C", PanType == 35))
            {
                PanType = 35;
            }
            if (PanType == 0)
            {
                Widgets.Dim("Look at the pan and pipe before choosing. Ask a dealer with your VIN if you can't tell.");
            }
            else if (celsius is double c)
            {
                double off = c - PanType;
                string message = Math.Abs(off) <= 2 ? "Check it now" : off < 0 ? $"{-off:0} °C to go" : $"{off:0} °C too warm, let it cool";
                var color = Math.Abs(off) <= 2 ? Theme.Good : off < 0 ? Theme.Accent : Theme.Warn;
                Widgets.Bar(c / PanType, color);
                Widgets.Pill(message, color);
            }
            if (ImGui.TreeNode("Which fluid?"))
            {
                ImGui.TextWrapped("Gearboxes built up to 21 June 2010 use the red fluid to MB 236.14. From 22 June 2010 (7G-Tronic Plus) it is the blue one to MB 236.15. They must not be mixed. The date is the gearbox's, a CLS W218 normally has the later one.");
                ImGui.TreePop();
            }
        }

        void DrawState()
        {
            Widgets.Heading("Right now");
            if (!ImGui.BeginTable("state", 2, ImGuiTableFlags.BordersInnerH))
            {
                return;
            }
            ImGui.TableSetupColumn("name", ImGuiTableColumnFlags.WidthStretch, 1f);
            ImGui.TableSetupColumn("value", ImGuiTableColumnFlags.WidthStretch, 1f);
            foreach (var item in OverviewItems)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextDisabled(item.Label);
                ImGui.TableNextColumn();
                bool limp = item.Label == "Limp mode" && item.Last?.Text != null && !IsNo(item.Last.Text);
                ImGui.PushStyleColor(ImGuiCol.Text, limp ? Theme.Bad : Theme.Text);
                ImGui.TextUnformatted(item.Text);
                ImGui.PopStyleColor();
                Widgets.Tooltip(item.Last?.Error);
            }
            ImGui.EndTable();
        }

        static bool IsNo(string text) => text.Trim().ToLowerInvariant() is "no" or "nein";

        void DrawNeedsCbf()
        {
            Widgets.Heading("More with the gearbox's CBF");
            ImGui.TextWrapped("Gears, clutch pressures, shift quality and adaptation are Mercedes' own data, and only the gearbox's CBF file (VGSNAG2 for the 722.9) says how to read them.");
            Widgets.Dim("If you have it, add its folder in the settings. It is then used by itself the next time you connect.");
            if (ImGui.Button("Open settings"))
            {
                App.CurrentPage = Page.Settings;
            }
        }

        void DrawPressures()
        {
            Widgets.Heading("Pressures");
            double highest = Math.Max(1, PressureItems.Max(i => i.Last?.Number ?? 0));
            // round the scale up so the bars don't jump about with every reading
            double step = Math.Pow(10, Math.Floor(Math.Log10(highest)));
            double scale = Math.Ceiling(highest / step) * step;
            if (!ImGui.BeginTable("pressures", 3))
            {
                return;
            }
            ImGui.TableSetupColumn("name", ImGuiTableColumnFlags.WidthFixed, Widgets.S(180));
            ImGui.TableSetupColumn("bar", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("value", ImGuiTableColumnFlags.WidthFixed, Widgets.S(110));
            foreach (var item in PressureItems)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextDisabled(item.Label);
                ImGui.TableNextColumn();
                Widgets.Bar((item.Last?.Number ?? 0) / scale, Theme.Accent);
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(item.Text);
                Widgets.Tooltip(item.Last?.Error);
            }
            ImGui.EndTable();
        }

        void DrawQuality()
        {
            Widgets.Heading("Shift quality");
            Widgets.Dim("The gearbox grades its own shifts. These are what it recorded over time, not a live value.");
            if (Widgets.Button($"{Icons.Refresh}  Read the records", Connected && !App.Busy && !QualityPending, "Connect to the car first"))
            {
                QualityPending = true;
            }
            var read = QualityItems.Where(i => i.Last != null && i.Last.Error is null).ToList();
            if (read.Count == 0)
            {
                string error = QualityItems.Select(i => i.Last?.Error).FirstOrDefault(e => e != null);
                if (error != null)
                {
                    Widgets.Dim($"This gearbox didn't return them: {error}");
                }
                return;
            }
            DrawGrades(read);
            if (ImGui.TreeNode("Worst shifts and details"))
            {
                if (ImGui.BeginTable("quality", 2, ImGuiTableFlags.BordersInnerH))
                {
                    foreach (var item in read.Where(i => !GradeCommand.IsMatch(i.Source.Service.Qualifier)))
                    {
                        ImGui.TableNextRow();
                        ImGui.TableNextColumn();
                        ImGui.TextWrapped(item.Label);
                        ImGui.TableNextColumn();
                        ImGui.TextUnformatted(item.Text);
                    }
                    ImGui.EndTable();
                }
                ImGui.TreePop();
            }
        }

        // "..._Note_9_10_Anzahl_Schaltungen_ATZ_Buffer_1": how many shifts got grade 9 or 10
        static readonly Regex GradeCommand = new Regex("Note_([0-9_]+)_Anzahl_Schaltungen_ATZ_Buffer_([12])$");

        static void DrawGrades(List<Item> read)
        {
            var grades = read.Select(i => (item: i, match: GradeCommand.Match(i.Source.Service.Qualifier))).Where(x => x.match.Success)
                .GroupBy(x => x.match.Groups[1].Value).Reverse().ToList();
            if (grades.Count == 0)
            {
                return;
            }
            ImGui.Spacing();
            Widgets.Dim("Shifts per grade, on the scale from 1 to 10 where 10 is best:");
            double most = Math.Max(1, grades.Max(g => g.Max(x => x.item.Last.Number ?? 0)));
            if (!ImGui.BeginTable("grades", 3))
            {
                return;
            }
            ImGui.TableSetupColumn("grade", ImGuiTableColumnFlags.WidthFixed, Widgets.S(180));
            ImGui.TableSetupColumn("first", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("second", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TableNextColumn();
            ImGui.TextDisabled("Record 1");
            ImGui.TableNextColumn();
            ImGui.TextDisabled("Record 2");
            foreach (var grade in grades)
            {
                string[] parts = grade.Key.Split('_');
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextDisabled(parts.Length > 1 ? $"Grade {parts[0]} to {parts[parts.Length - 1]}" : $"Grade {parts[0]}");
                foreach (var (item, _) in grade.OrderBy(x => x.match.Groups[2].Value))
                {
                    ImGui.TableNextColumn();
                    double count = item.Last.Number ?? 0;
                    float number = Widgets.S(44);
                    Widgets.Bar(count / most, Theme.Accent, Math.Max(1, ImGui.GetContentRegionAvail().X - number));
                    ImGui.SameLine();
                    ImGui.TextUnformatted($"{count:0}");
                }
            }
            ImGui.EndTable();
        }

        void DrawAdaptation()
        {
            var services = Slot.Services.Where(s => s != null).ToList();
            var available = Routines.Select(r => (r.label, r.explanation, service: services.FirstOrDefault(s => s.Qualifier == r.command)))
                .Where(r => r.service != null && r.service.RequestBytes.Length > 1 && r.service.RequestBytes[0] == 0x31).ToList();
            if (available.Count == 0)
            {
                return;
            }
            Widgets.AutoCard("adaptcard", () =>
            {
                Widgets.Heading("Adaptation");
                Widgets.Dim("The gearbox keeps adjusting itself to wear. After a reset it starts over, and can shift roughly until it has learned again over a normal mixed drive. Park with the lever in P before using these.");
                foreach (var (label, explanation, service) in available)
                {
                    ImGui.PushID(service.Qualifier);
                    if (Widgets.Button(label, Connected && !App.Busy, "Connect to the car first", new Vector2(Widgets.S(300), 0)))
                    {
                        App.ConfirmDangerous($"{label}?", explanation + "\n\nThe car has to stand still with the lever in P.", () => Run(label, service));
                    }
                    ImGui.SameLine();
                    ImGui.AlignTextToFramePadding();
                    Widgets.Dim(explanation);
                    ImGui.PopID();
                }
            });
        }

        void Run(string label, DiagService service)
        {
            var slot = Slot;
            App.RunBackground(label, () =>
            {
                byte[] response = slot.Channel?.Send(service.RequestBytes, true) ?? throw new Exception("The gearbox isn't connected any more.");
                if (response.Length == 0)
                {
                    throw new Exception("The gearbox didn't answer.");
                }
                if (response[0] != 0x71)
                {
                    throw new Exception($"The gearbox refused: {ServiceCategories.NegativeResponseMeaning(response.Length > 2 ? response[2] : (byte)0)}. Nothing was changed.");
                }
                Console.WriteLine($"{label}: done");
                App.ShowMessage("Done", $"{label}: the gearbox accepted it.");
            });
        }
    }
}
