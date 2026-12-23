using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Diogenes.Translation;
using ImGuiNET;

namespace Diogenes.UI
{
    // The common activations of the whole car, one click each. The control unit behind each is opened by itself
    public class ActivationsPage
    {
        static AppSettings Settings => AppSettings.Current;

        static readonly (string section, string icon, string needs)[] Sections =
        {
            ("Trunk", Icons.Car, "the trunk lid control unit or the rear SAM"),
            ("Air suspension", Icons.Tune, "the air suspension control unit"),
            ("Lights", Icons.Sun, "the front and rear SAM"),
            ("Body", Icons.Tools, "the front and rear SAM"),
            ("Instrument cluster", Icons.Speedometer, "the instrument cluster"),
            ("Engine", Icons.Pulse, "the engine control unit"),
        };

        static readonly (string name, string code)[] Corners = { ("front left", "VL"), ("front right", "VR"), ("rear left", "HL"), ("rear right", "HR") };
        const string LevelPrefix = "DT_Niveau_und_Drucksensoren_";

        readonly App App;
        // live level of the suspension, by the end of the command's name
        Dictionary<string, VitalCatalog.Reading> Levels = new Dictionary<string, VitalCatalog.Reading>();
        Dictionary<string, string> LevelUnits = new Dictionary<string, string>();
        bool ShowLevels = false;
        DateTime NextLevels = DateTime.MinValue;

        public ActivationsPage(App app)
        {
            App = app;
        }

        public void Draw()
        {
            Widgets.PageTitle("Activations", "Switches parts on to see whether they work. Everything goes off again by itself, or with Stop or the Esc key.");
            var available = QuickActions.All.Where(a => !a.Teach && App.UnitWith(a) != null).ToList();
            if (available.Count == 0)
            {
                DrawNothing();
                return;
            }
            if (!App.Connected)
            {
                Widgets.Pill("Not connected", Theme.Dim);
                ImGui.SameLine();
                if (Widgets.ColoredButton($"{Icons.Plug}  Connect", Theme.Accent, default, !App.Busy))
                {
                    App.Connect();
                }
                ImGui.Spacing();
            }

            var shown = Sections.Where(s => available.Any(a => a.Section == s.section)).ToList();
            bool wide = ImGui.GetContentRegionAvail().X > Widgets.S(820);
            if (ImGui.BeginTable("sections", wide ? 2 : 1, ImGuiTableFlags.SizingStretchSame))
            {
                foreach (var (section, icon, _) in shown)
                {
                    ImGui.TableNextColumn();
                    Widgets.AutoCard(section, () =>
                    {
                        Widgets.SectionTitle(icon, section);
                        var actions = available.Where(a => a.Section == section).ToList();
                        if (section == "Air suspension")
                        {
                            DrawSuspension(actions);
                        }
                        else
                        {
                            DrawButtons(App, actions);
                        }
                    });
                }
                ImGui.EndTable();
            }
            var missing = Sections.Where(s => !shown.Contains(s)).ToList();
            if (missing.Count > 0)
            {
                ImGui.Spacing();
                Widgets.Dim("Not available here: " + string.Join(", ", missing.Select(m => $"{m.section.ToLowerInvariant()} (needs the CBF of {m.needs})")) + ". It is picked up by itself once it is in one of your CBF folders and the car has that control unit.");
            }
            ImGui.Spacing();
            Widgets.Dim("Every other part a control unit can switch is on its own page: open the control unit from the quick test and choose Activations.");
            LeaveRoomForStopBar(App);
        }

        void DrawNothing()
        {
            bool tested = App.Units.Count > 0;
            Widgets.EmptyState(Icons.Play, tested ? "Nothing to activate yet" : "Find out what your car has first",
                tested ? "How to switch a part on is described in the CBF file of its control unit. Add the folder with your CBFs in the settings, the right ones are picked by themselves."
                    : "The diagnosis finds every control unit. The parts they can switch then appear here.");
            float width = Widgets.S(220);
            Widgets.CenterNext(width);
            if (tested)
            {
                if (Widgets.PrimaryButton($"{Icons.Tools}  Open settings", Theme.Accent, new Vector2(width, 0)))
                {
                    App.CurrentPage = Page.Settings;
                }
            }
            else if (Widgets.PrimaryButton($"{Icons.Play}  Start diagnosis", Theme.Accent, new Vector2(width, 0), !App.Busy))
            {
                App.StartDiagnosis();
            }
        }

        // buttons that turn into Stop while their part is on. As many per row as fit
        public static void DrawButtons(App app, List<QuickAction> actions)
        {
            float spacing = ImGui.GetStyle().ItemSpacing.X, room = ImGui.GetContentRegionAvail().X;
            int columns = Math.Max(1, (int)((room + spacing) / (Widgets.S(205) + spacing)));
            var size = new Vector2((room - spacing * (columns - 1)) / columns, 0);
            for (int i = 0; i < actions.Count; i++)
            {
                if (i % columns > 0)
                {
                    ImGui.SameLine();
                }
                DrawButton(app, actions[i], actions[i].Label, size);
            }
            foreach (var action in actions)
            {
                DrawAnswer(app, action.Id, action.Label);
            }
        }

        public static void DrawButton(App app, QuickAction action, string label, Vector2 size)
        {
            ImGui.PushID(action.Id);
            if (app.RunningFor(action.Id) is App.RunningActivation run)
            {
                if (Widgets.PrimaryButton(StopLabel(run, size.X) + "###button", Theme.Bad, size))
                {
                    app.Stop(run);
                }
            }
            else if (Widgets.Button(label + "###button", app.Connected && !app.Busy, app.Connected ? "Wait until this has finished" : "Connect to the car first", size))
            {
                app.Start(action);
            }
            Widgets.Tooltip(string.Join("\n\n", new[] { action.Note, action.Seconds > 0 ? $"Goes off by itself after {action.Seconds} s." : null, action.Risk == ActivationRisk.Crush ? "Asks first, because it can trap someone." : null }.Where(x => x != null)));
            ImGui.PopID();
        }

        // shorter when the button is too narrow for all of it
        public static string StopLabel(App.RunningActivation run, float width)
        {
            if (run.SecondsLeft < 0)
            {
                return $"{Icons.Stop}  Stop";
            }
            string seconds = $"{Math.Ceiling(run.SecondsLeft):0} s", full = $"{Icons.Stop}  Stop ({seconds})";
            return ImGui.CalcTextSize(full).X + ImGui.GetStyle().FramePadding.X * 2 <= width ? full : $"{Icons.Stop}  {seconds}";
        }

        // so the last rows can be scrolled out from behind the stop bar
        public static void LeaveRoomForStopBar(App app)
        {
            if (app.Running.Count > 0)
            {
                ImGui.Dummy(new Vector2(1, Widgets.S(60 + 40 * app.Running.Count)));
            }
        }

        public static void DrawAnswer(App app, string id, string label)
        {
            if (app.Answers.TryGetValue(id, out var lines) && lines.Count > 0)
            {
                Widgets.Dim($"{label}: {string.Join(", ", lines.Select(l => l.Substring(l.IndexOf(": ") + 2)))}");
            }
        }

        // ---------------------------------------------------------------- suspension

        void DrawSuspension(List<QuickAction> actions)
        {
            var unit = App.UnitWith(actions[0]);
            // once something moves you want to see how far
            ShowLevels |= App.Running.Any(r => actions.Any(a => a.Id == r.Id));
            if (!App.Connected)
            {
                ShowLevels = false;
                Levels.Clear();
            }
            if (ShowLevels)
            {
                ReadLevels(unit);
            }
            if (ImGui.BeginTable("corners", 2, ImGuiTableFlags.SizingStretchSame))
            {
                foreach (var (name, code) in Corners)
                {
                    ImGui.TableNextColumn();
                    ImGui.AlignTextToFramePadding();        // the columns don't line up otherwise
                    ImGui.TextDisabled(char.ToUpperInvariant(name[0]) + name.Substring(1));
                    ImGui.SameLine();
                    Fonts.Push(Fonts.Semibold);
                    ImGui.TextUnformatted(LevelText($"Niveauwert_{code}"));
                    Fonts.Pop();
                    var half = new Vector2((ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ItemSpacing.X) * 0.5f, 0);
                    var lower = actions.FirstOrDefault(a => a.Id == $"Lower {name}");
                    var raise = actions.FirstOrDefault(a => a.Id == $"Raise {name}");
                    if (lower != null && raise != null)
                    {
                        DrawButton(App, lower, "Lower", half);
                        ImGui.SameLine();
                        DrawButton(App, raise, "Raise", half);
                    }
                }
                ImGui.EndTable();
            }
            ImGui.Spacing();
            DrawButtons(App, actions.Where(a => !Corners.Any(c => a.Id.EndsWith(c.name))).ToList());
            if (ShowLevels)
            {
                Widgets.Dim($"System pressure {LevelText("Druck_am_Drucksensor")}. Levels are relative to normal height.");
            }
            else if (Widgets.Button($"{Icons.Pulse}  Show live levels", App.Connected && !App.Busy, "Connect to the car first"))
            {
                ShowLevels = true;
            }
        }

        string LevelText(string name)
        {
            if (!Levels.TryGetValue(name, out var reading))
            {
                return ShowLevels ? "..." : "";
            }
            if (reading.Number is not double n)
            {
                return "--";
            }
            var (value, unit) = VitalCatalog.ToDisplay(n, LevelUnits[name], Settings.UsUnits);
            return $"{value:0.#} {unit}".Trim();
        }

        void ReadLevels(ControlUnit unit)
        {
            if (unit is null || App.BusyAtAll || DateTime.Now < NextLevels)
            {
                return;
            }
            NextLevels = DateTime.Now.AddSeconds(0.4);
            var levels = new Dictionary<string, VitalCatalog.Reading>();
            var units = new Dictionary<string, string>();
            App.RunBackground("Reading the levels", () =>
            {
                try
                {
                    var (slot, channel) = App.Reach(unit);
                    using (Tr.Use(slot.Container))
                    {
                        var sources = VitalCatalog.FindReadableValues(slot.Ecu, slot.Services.Where(s => s != null && s.Qualifier.StartsWith(LevelPrefix)), slot, translate: false);
                        foreach (var group in sources.GroupBy(s => Convert.ToHexString(s.Service.RequestBytes)))
                        {
                            byte[] answer = channel.Send(group.First().Service.RequestBytes);
                            foreach (var source in group)
                            {
                                string name = source.Service.Qualifier.Substring(LevelPrefix.Length);
                                levels[name] = VitalCatalog.Decode(source, answer);
                                units[name] = source.UnitText;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    // the activation itself reports what is wrong, a level that can't be read isn't worth a dialog
                    Console.WriteLine($"The levels could not be read: {ex.Message}");
                    App.OnMainThread(() => ShowLevels = false);
                }
            }, () =>
            {
                Levels = levels;
                LevelUnits = units;
                NextLevels = DateTime.Now.AddSeconds(0.3);
            }, quiet: true);
        }
    }
}
