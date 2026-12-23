using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Diogenes.Translation;
using ImGuiNET;

namespace Diogenes.UI
{
    // One control unit with everything it can do, on tabs: who it is, its faults, actual values, activations,
    // procedures, coding and the raw commands
    public class UnitPage
    {
        public enum Tab { Overview, Faults, Values, Activations, Procedures, Coding, Commands }

        static readonly string[] TabNames = { "Overview", "Fault codes", "Actual values", "Activations", "Procedures", "Coding", "All commands" };
        static readonly (string label, int seconds)[] Times = { ("3 s", 3), ("10 s", 10), ("30 s", 30), ("Until stopped", 0) };
        const int MostReadsAtOnce = 24;

        class ValueRow
        {
            public string Name;
            public VitalCatalog.Source Source;
            public VitalCatalog.Reading Last;
        }

        static AppSettings Settings => AppSettings.Current;

        readonly App App;
        readonly Action DrawCoding, DrawCommands;
        public Tab Current = Tab.Overview;

        // found when their tab is opened, some control units have thousands
        List<ValueRow> Values;
        List<ActivationGroup> Groups;
        List<Procedure> Procedures;
        string ValueSearch = "", PartSearch = "";
        int Seconds = 10;
        DateTime NextPoll = DateTime.MinValue;

        public UnitPage(App app, Action drawCoding, Action drawCommands)
        {
            App = app;
            DrawCoding = drawCoding;
            DrawCommands = drawCommands;
        }

        public void NotifyCbfOrVariantChange()
        {
            Values = null;
            Groups = null;
            Procedures = null;
        }

        EcuSlot Slot => App.PrimarySlot;
        bool Ready => App.Connected && Slot?.Connected == true && !App.Busy;

        // ---------------------------------------------------------------- drawing

        public void Draw()
        {
            if (ImGui.Button($"{Icons.CheckList}  All control units"))
            {
                App.CurrentPage = Page.QuickTest;
            }
            if (Slot is null)
            {
                Widgets.EmptyState(Icons.Chip, "No control unit open", "Start the diagnosis and open one from the list.");
                return;
            }
            var unit = App.UnitFor(Slot);
            ImGui.SameLine(0, Widgets.S(14));
            ImGui.AlignTextToFramePadding();
            Fonts.Push(Fonts.Title);
            float lift = (ImGui.GetTextLineHeight() - ImGui.GetFrameHeight()) * 0.5f;
            ImGui.SetCursorPosY(ImGui.GetCursorPosY() - Math.Max(0, lift));
            ImGui.TextUnformatted(Slot.IsBuiltIn ? BuiltInEcus.DisplayName(Slot.Path) : unit.Name);
            Fonts.Pop();
            ImGui.SameLine(0, Widgets.S(14));
            ImGui.BeginGroup();
            ImGui.Dummy(new Vector2(0, Widgets.S(3)));
            Widgets.Pill(App.Connected ? "Connected" : "Not connected", App.Connected ? Theme.Good : Theme.Dim);
            ImGui.EndGroup();
            if (!App.Connected)
            {
                ImGui.SameLine();
                if (Widgets.ColoredButton($"{Icons.Plug}  Connect", Theme.Accent, default, !App.Busy))
                {
                    App.Connect();
                }
            }

            int tab = (int)Current;
            string[] names = TabNames.ToArray();
            if (unit.FaultCount > 0)
            {
                names[(int)Tab.Faults] += $" ({unit.FaultCount})";
            }
            Widgets.Tabs("unittabs", names, ref tab);
            Current = (Tab)tab;
            ImGui.Spacing();
            ImGui.PushID(tab);
            switch (Current)
            {
                case Tab.Overview: DrawOverview(unit); break;
                case Tab.Faults: DrawFaults(unit); break;
                case Tab.Values: DrawValues(); break;
                case Tab.Activations: DrawActivations(unit); ActivationsPage.LeaveRoomForStopBar(App); break;
                case Tab.Procedures: DrawProcedures(); ActivationsPage.LeaveRoomForStopBar(App); break;
                case Tab.Coding: DrawCoding(); break;
                case Tab.Commands: DrawCommands(); break;
            }
            ImGui.PopID();
        }

        void DrawOverview(ControlUnit unit)
        {
            Widgets.AutoCard("identity", () =>
            {
                Widgets.Heading("Identification");
                if (!ImGui.BeginTable("identity", 2, ImGuiTableFlags.BordersInnerH))
                {
                    return;
                }
                ImGui.TableSetupColumn("name", ImGuiTableColumnFlags.WidthFixed, Widgets.S(215));
                ImGui.TableSetupColumn("value", ImGuiTableColumnFlags.WidthStretch);
                void Row(string name, string value)
                {
                    if (string.IsNullOrWhiteSpace(value))
                    {
                        return;
                    }
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    ImGui.TextDisabled(name);
                    ImGui.TableNextColumn();
                    ImGui.TextWrapped(value);
                }
                Row("Control unit", App.EcuTitle(Slot));
                Row("What the CBF says", App.EcuDescription(Slot));
                Row("Hardware number", unit.HardwareNumber);
                Row("Software number", unit.SoftwareNumber);
                Row("Version", Slot.Variant != null ? App.VariantName(Slot.Variant) : unit.VariantId >= 0 ? $"{unit.VariantId:X4}" + (Slot.IsBuiltIn ? "" : ", not in this CBF") : null);
                Row("Vehicle identification number", unit.Vin);
                Row("Address", $"{unit.Ids}  ({(unit.Kwp ? "KWP2000" : "UDS")})");
                Row("Described by", Slot.IsBuiltIn ? "built-in definition, no CBF file" : System.IO.Path.GetFileName(Slot.Path));
                ImGui.EndTable();
            });
            if (Slot.IsBuiltIn)
            {
                Widgets.Dim("Activations, coding and most values are only described in this control unit's CBF file. When it is in one of your CBF folders it is used by itself.");
                return;
            }
            Widgets.AutoCard("next", () =>
            {
                Widgets.Heading("What would you like to do?");
                var tabs = new[] { (Tab.Faults, Icons.Warning, "Read fault codes"), (Tab.Values, Icons.Pulse, "See actual values"), (Tab.Activations, Icons.Play, "Activate parts"), (Tab.Procedures, Icons.Refresh, "Run procedures"), (Tab.Coding, Icons.Tune, "Look at the coding") };
                float spacing = ImGui.GetStyle().ItemSpacing.X, room = ImGui.GetContentRegionAvail().X;
                int columns = Math.Clamp((int)((room + spacing) / (Widgets.S(190) + spacing)), 1, tabs.Length);
                for (int i = 0; i < tabs.Length; i++)
                {
                    if (i % columns > 0)
                    {
                        ImGui.SameLine();
                    }
                    if (ImGui.Button($"{tabs[i].Item2}  {tabs[i].Item3}", new Vector2((room - spacing * (columns - 1)) / columns, Widgets.S(44))))
                    {
                        Current = tabs[i].Item1;
                    }
                }
            });
        }

        void DrawFaults(ControlUnit unit)
        {
            if (Widgets.PrimaryButton($"{Icons.Refresh}  Read", Theme.Accent, default, Ready))
            {
                App.ReadOpenFaults();
            }
            ImGui.SameLine();
            if (Widgets.ColoredButton($"{Icons.Delete}  Erase...", Theme.Bad, default, unit.FaultCount > 0 && !App.Busy))
            {
                App.AskEraseFaults(new List<ControlUnit> { unit });
            }
            if (unit.Tested is DateTime when)
            {
                ImGui.SameLine();
                ImGui.AlignTextToFramePadding();
                ImGui.TextDisabled($"Read {when:HH:mm}");
            }
            ImGui.Spacing();
            if (unit.Tested is null || unit.Error != null)
            {
                Widgets.Dim(unit.Error ?? "Not read yet.");
                return;
            }
            if (unit.FaultCount == 0)
            {
                Widgets.Pill($"{Icons.Check}  No faults stored", Theme.Good);
                return;
            }
            if (!ImGui.BeginTable("faults", 3, ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.PadOuterX))
            {
                return;
            }
            ImGui.TableSetupColumn("Code", ImGuiTableColumnFlags.WidthFixed, Widgets.S(110));
            ImGui.TableSetupColumn("State", ImGuiTableColumnFlags.WidthFixed, Widgets.S(130));
            ImGui.TableSetupColumn("Meaning", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableHeadersRow();
            foreach (var fault in unit.Faults.OrderBy(f => f.Active ? 0 : f.Pending ? 1 : 2))
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                Widgets.Mono(fault.Code);
                ImGui.TableNextColumn();
                FaultsPage.StatePill(fault);
                ImGui.TableNextColumn();
                ImGui.TextWrapped(fault.Meaning ?? QuickTestPage.NoMeaning(unit));
            }
            ImGui.EndTable();
        }

        // ---------------------------------------------------------------- actual values

        void FindValues()
        {
            using (Tr.Use(Slot.Container))
            {
                var sources = VitalCatalog.FindReadableValues(Slot.Ecu, Slot.Services, Slot);
                Values = sources.GroupBy(s => s.Service).SelectMany(g => g.Select(s =>
                {
                    string service = string.IsNullOrWhiteSpace(Tr.Original(s.Service.Name_CTF)) ? Tr.Qualifier(s.Service.Qualifier) : Tr.Ctf(s.Service.Name_CTF, Tr.Kind.Title);
                    return new ValueRow { Source = s, Name = g.Count() > 1 && s.Name != service ? $"{service}: {s.Name}" : service };
                })).OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase).ToList();
            }
        }

        void DrawValues()
        {
            if (Values is null)
            {
                FindValues();
            }
            if (Values.Count == 0)
            {
                Widgets.EmptyState(Icons.Pulse, "No values", Slot.IsBuiltIn ? "Which values this control unit has is described in its CBF file." : "This CBF describes no values that can simply be read.");
                return;
            }
            ImGui.SetNextItemWidth(Widgets.S(300));
            ImGui.InputTextWithHint("##find", $"Search {Values.Count} values", ref ValueSearch, 64);
            ImGui.SameLine();
            ImGui.TextDisabled("The ones on screen are read all the time.");
            string[] terms = ValueSearch.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var rows = terms.Length == 0 ? Values : Values.Where(v => terms.All(t => v.Name.ToLowerInvariant().Contains(t) || v.Source.SearchText.Contains(t))).ToList();

            ImGui.BeginChild("list", Vector2.Zero, ImGuiChildFlags.Border);
            // only the rows on screen are drawn, there can be thousands
            float height = ImGui.GetTextLineHeightWithSpacing(), width = ImGui.GetContentRegionAvail().X, top = ImGui.GetCursorPosY();
            int first = Math.Max(0, (int)(ImGui.GetScrollY() / height));
            int last = Math.Min(rows.Count, first + (int)(ImGui.GetWindowHeight() / height) + 2);
            var draw = ImGui.GetWindowDrawList();
            for (int i = first; i < last; i++)
            {
                var row = rows[i];
                ImGui.SetCursorPosY(top + i * height);
                var pos = ImGui.GetCursorScreenPos();
                if (i % 2 == 1)
                {
                    draw.AddRectFilled(pos - new Vector2(Widgets.S(4), 0), pos + new Vector2(width + Widgets.S(4), height), Theme.U32(Theme.WithAlpha(Theme.Dim, 0.06f)));
                }
                Widgets.Clipped(row.Name, width * 0.66f);
                Widgets.Tooltip(row.Source.Service.Qualifier);
                ImGui.SameLine(width * 0.7f);
                bool failed = row.Last?.Error != null;
                ImGui.PushStyleColor(ImGuiCol.Text, row.Last is null || failed ? Theme.Dim : Theme.Text);
                Widgets.Clipped(ValueText(row), width * 0.3f);
                ImGui.PopStyleColor();
            }
            ImGui.SetCursorPosY(top + rows.Count * height);
            ImGui.Dummy(new Vector2(1, 1));
            ImGui.EndChild();
            Poll(rows.Skip(first).Take(last - first).ToList());
        }

        static string ValueText(ValueRow row)
        {
            if (row.Last is null)
            {
                return "";
            }
            if (row.Last.Error != null)
            {
                return row.Last.Unsupported ? "not available" : row.Last.Error;
            }
            if (row.Last.Number is double n)
            {
                var (value, unit) = VitalCatalog.ToDisplay(n, row.Source.UnitText, Settings.UsUnits);
                return $"{VitalCatalog.FormatNumber(value)} {unit}".Trim();
            }
            return row.Last.Text ?? "";
        }

        void Poll(List<ValueRow> visible)
        {
            if (!Ready || App.BusyAtAll || DateTime.Now < NextPoll)
            {
                return;
            }
            var slot = Slot;
            // ones without a value yet go first, a value the control unit doesn't have is asked once
            var groups = visible.Where(v => v.Last?.Unsupported != true).GroupBy(v => Convert.ToHexString(v.Source.Service.RequestBytes))
                .OrderBy(g => g.Any(v => v.Last is null) ? 0 : 1).Take(MostReadsAtOnce).ToList();
            if (groups.Count == 0)
            {
                return;
            }
            var answers = new Dictionary<string, byte[]>();
            App.RunBackground("Reading values", () =>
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
                        foreach (var row in group)
                        {
                            row.Last = VitalCatalog.Decode(row.Source, answer);
                        }
                    }
                }
            }, quiet: true);
        }

        // ---------------------------------------------------------------- activations

        void DrawActivations(ControlUnit unit)
        {
            if (Groups is null)
            {
                using (Tr.Use(Slot.Container))
                {
                    Groups = ActivationCatalog.FindGroups(Slot);
                }
            }
            var quick = QuickActions.All.Where(a => !a.Teach && App.UnitWith(a) == unit).ToList();
            if (Groups.Count == 0 && quick.Count == 0)
            {
                Widgets.EmptyState(Icons.Play, "Nothing to activate", Slot.IsBuiltIn ? "Which parts this control unit can switch is described in its CBF file." : "This control unit has no parts that can be switched on for testing.");
                return;
            }
            if (quick.Count > 0)
            {
                Widgets.AutoCard("quick", () =>
                {
                    Widgets.Heading("One click");
                    ActivationsPage.DrawButtons(App, quick);
                });
            }
            if (Groups.Count == 0)
            {
                return;
            }
            ImGui.SetNextItemWidth(Widgets.S(260));
            ImGui.InputTextWithHint("##find", $"Search {Groups.Sum(g => g.Parts.Count)} parts", ref PartSearch, 64);
            Widgets.SameLineFor("Stays on for                                                          ");
            ImGui.AlignTextToFramePadding();
            ImGui.TextDisabled("Stays on for");
            foreach (var (label, seconds) in Times)
            {
                ImGui.SameLine();
                if (Widgets.Radio(label, Seconds == seconds))
                {
                    Seconds = seconds;
                }
            }
            Widgets.Tooltip("Parts that can trap someone always stop after 20 seconds at the latest.");
            ImGui.Spacing();

            string[] terms = PartSearch.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (!ImGui.BeginTable("parts", 3, ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.PadOuterX))
            {
                return;
            }
            float room = ImGui.GetContentRegionAvail().X;
            ImGui.TableSetupColumn("Part", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("Set to", ImGuiTableColumnFlags.WidthFixed, Math.Clamp(room * 0.28f, Widgets.S(120), Widgets.S(230)));
            ImGui.TableSetupColumn("##start", ImGuiTableColumnFlags.WidthFixed, Widgets.S(room < Widgets.S(700) ? 90 : 140));
            foreach (var group in Groups)
            {
                var parts = group.Parts.Where(p => terms.All(t => $"{group.Name} {p.Name} {group.Original} {p.Original}".ToLowerInvariant().Contains(t))).ToList();
                if (parts.Count == 0)
                {
                    continue;
                }
                ImGui.PushID(group.Key + group.Original);
                if (group.Parts.Count > 1)
                {
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    ImGui.Dummy(new Vector2(0, Widgets.S(4)));
                    Widgets.Heading(group.Name);
                    Widgets.Tooltip(group.Original);
                    if (group.Risk == ActivationRisk.Crush)
                    {
                        ImGui.SameLine();
                        Widgets.Pill("can trap someone", Theme.Warn);
                    }
                }
                for (int i = 0; i < parts.Count; i++)
                {
                    ImGui.PushID(i);
                    DrawPart(parts[i], group.Parts.Count > 1);
                    ImGui.PopID();
                }
                ImGui.PopID();
            }
            ImGui.EndTable();
        }

        void DrawPart(ActivationPart part, bool indent)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            if (indent)
            {
                ImGui.SetCursorPosX(ImGui.GetCursorPosX() + Widgets.S(16));
            }
            ImGui.AlignTextToFramePadding();
            Widgets.Clipped(part.Name, ImGui.GetContentRegionAvail().X - (!indent && part.Group.Risk == ActivationRisk.Crush ? Widgets.S(160) : 0));
            Widgets.Tooltip(part.Original);
            if (!indent && part.Group.Risk == ActivationRisk.Crush)
            {
                ImGui.SameLine();
                Widgets.Pill("can trap someone", Theme.Warn);
            }

            var run = App.RunningFor(part);
            ImGui.TableNextColumn();
            if (part.HasChoice)
            {
                ImGui.BeginDisabled(run != null);
                ImGui.SetNextItemWidth(-1);
                if (part.IsNumber)
                {
                    float value = (float)part.Picked;
                    if (ImGui.SliderFloat("##value", ref value, (float)part.Low, (float)part.High, $"%.4g {part.Unit.Replace("%", "%%")}".Trim(), ImGuiSliderFlags.AlwaysClamp))
                    {
                        part.Picked = value;
                        part.MustChoose = false;
                    }
                }
                else if (ImGui.BeginCombo("##choice", part.Show(part.Picked)))
                {
                    foreach (var (value, name) in part.Choices)
                    {
                        if (ImGui.Selectable($"{name}##{value}", value == (int)part.Picked))
                        {
                            part.Picked = value;
                        }
                    }
                    ImGui.EndCombo();
                }
                ImGui.EndDisabled();
            }
            else
            {
                ImGui.AlignTextToFramePadding();
                ImGui.TextDisabled(part.Show(part.Picked));
            }

            ImGui.TableNextColumn();
            if (run != null)
            {
                if (Widgets.PrimaryButton(ActivationsPage.StopLabel(run, ImGui.GetContentRegionAvail().X) + "###go", Theme.Bad, new Vector2(-1, 0)))
                {
                    App.Stop(part);
                }
            }
            else if (Widgets.Button("Start###go", Ready && !part.MustChoose, !App.Connected ? "Connect to the car first" : part.MustChoose ? "Set the value first" : "Wait until this has finished", new Vector2(-1, 0)))
            {
                App.Start(Slot, part, part.Picked, Seconds);
            }
        }

        // ---------------------------------------------------------------- procedures

        void DrawProcedures()
        {
            if (Procedures is null)
            {
                using (Tr.Use(Slot.Container))
                {
                    Procedures = ActivationCatalog.FindProcedures(Slot);
                }
            }
            if (Procedures.Count == 0)
            {
                Widgets.EmptyState(Icons.Refresh, "No procedures", Slot.RequestId == 0x7E1 ? "What the gearbox can learn again is on the 7G-Tronic page." :
                    Slot.IsBuiltIn ? "Which procedures this control unit has is described in its CBF file." : "This control unit has none that are safe to start by themselves.");
                return;
            }
            DrawProcedureList("Tests", "They check or show something and store nothing.", Procedures.Where(p => p.IsTest).ToList());
            DrawProcedureList("Teach in and reset", "These change what the control unit has learned. Only needed after a repair, and each asks twice.", Procedures.Where(p => !p.IsTest).ToList());
        }

        void DrawProcedureList(string title, string text, List<Procedure> list)
        {
            if (list.Count == 0)
            {
                return;
            }
            Widgets.AutoCard(title, () =>
            {
                Widgets.Heading(title);
                Widgets.Dim(text);
                if (!ImGui.BeginTable("list", 2, ImGuiTableFlags.BordersInnerH))
                {
                    return;
                }
                ImGui.TableSetupColumn("name", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("start", ImGuiTableColumnFlags.WidthFixed, Widgets.S(140));
                foreach (var procedure in list)
                {
                    string id = App.IdOf(Slot, procedure);
                    ImGui.PushID(id);
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    ImGui.AlignTextToFramePadding();
                    ImGui.TextWrapped(procedure.Name);
                    Widgets.Tooltip(procedure.Original + (procedure.Description.Length > 0 ? $"\n\n{procedure.Description}" : ""));
                    if (App.Answers.TryGetValue(id, out var lines))
                    {
                        Widgets.Dim(lines.Count > 0 ? string.Join("\n", lines) : "Started, the control unit confirmed it.");
                    }
                    ImGui.TableNextColumn();
                    if (App.RunningFor(id) is App.RunningActivation run)
                    {
                        if (Widgets.PrimaryButton(ActivationsPage.StopLabel(run, ImGui.GetContentRegionAvail().X) + "###go", Theme.Bad, new Vector2(-1, 0)))
                        {
                            App.Stop(run);
                        }
                    }
                    else if (Widgets.Button(procedure.IsTest ? "Start###go" : "Start...###go", Ready, App.Connected ? "Wait until this has finished" : "Connect to the car first", new Vector2(-1, 0)))
                    {
                        App.Start(Slot, procedure);
                    }
                    ImGui.PopID();
                }
                ImGui.EndTable();
            });
        }
    }
}
