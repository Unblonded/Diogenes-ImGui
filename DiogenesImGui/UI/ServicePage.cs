using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Diogenes.Translation;
using ImGuiNET;

namespace Diogenes.UI
{
    // When the next service is due, the reset after one, and what has to be taught in after repairs
    public class ServicePage
    {
        const double MilesPerKilometer = 0.621371;
        static AppSettings Settings => AppSettings.Current;

        readonly App App;
        ServiceReset.State State;
        List<(int value, string name)> Oils = new List<(int, string)>();
        int Oil = 0;
        bool WasConnected = false;

        public ServicePage(App app)
        {
            App = app;
        }

        ControlUnit Cluster => App.Units.FirstOrDefault(u => u.Cbf?.Actions?.Contains(ServiceReset.Id) == true && u.Error is null);

        public void Draw()
        {
            Widgets.PageTitle("Service", "When the next service is due, the reset after one, and what has to be taught in after repairs.");
            if (WasConnected != App.Connected)
            {
                WasConnected = App.Connected;
                State = null;       // may be another car
            }
            var cluster = Cluster;
            var teach = QuickActions.All.Where(a => a.Teach && App.UnitWith(a) != null).ToList();
            if (cluster is null && teach.Count == 0)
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
            if (cluster != null)
            {
                if (App.Connected && State is null && !App.BusyAtAll)
                {
                    Read(cluster);
                }
                Widgets.AutoCard("due", () => DrawDue(cluster));
                if (State?.History.Count > 0)
                {
                    Widgets.AutoCard("history", DrawHistory);
                }
            }
            else
            {
                Widgets.AutoCard("nocluster", () =>
                {
                    Widgets.Heading("Service reset");
                    Widgets.Dim("Needs the CBF of the instrument cluster. It is picked up by itself once it is in one of your CBF folders.");
                });
            }
            if (teach.Count > 0)
            {
                Widgets.AutoCard("teach", () => DrawTeach(teach));
            }
        }

        void DrawNothing()
        {
            bool tested = App.Units.Count > 0;
            Widgets.EmptyState(Icons.Tools, "Service reset", tested
                ? "The instrument cluster keeps the service data, and its CBF file says how to reset it. Add the folder with your CBFs in the settings, the right one is picked by itself."
                : "The diagnosis finds the instrument cluster, which keeps the service data.");
            float width = Widgets.S(220);
            Widgets.CenterNext(width);
            if (tested && Widgets.PrimaryButton($"{Icons.Tools}  Open settings", Theme.Accent, new Vector2(width, 0)))
            {
                App.CurrentPage = Page.Settings;
            }
            if (!tested && Widgets.PrimaryButton($"{Icons.Play}  Start diagnosis", Theme.Accent, new Vector2(width, 0), !App.Busy))
            {
                App.StartDiagnosis();
            }
        }

        // ---------------------------------------------------------------- service indicator

        void Read(ControlUnit cluster, Action<EcuSlot, CaesarConnection.Protocol.BaseProtocol> first = null, string label = "Reading the service data", Action then = null)
        {
            // something to show even when it fails, so it isn't tried again on every frame
            var state = new ServiceReset.State();
            var oils = new List<(int, string)>();
            App.RunBackground(label, () =>
            {
                var (slot, channel) = App.Reach(cluster);
                first?.Invoke(slot, channel);
                state = ServiceReset.Read(slot, channel);
                using (Tr.Use(slot.Container))
                {
                    oils = ServiceReset.OilTypes(slot);
                }
                if (then != null)
                {
                    App.OnMainThread(then);
                }
            }, () =>
            {
                State = state;
                if (oils.Count > 0)
                {
                    Oils = oils;
                }
            });
        }

        static string Distance(double? kilometers) => kilometers is double km ? Settings.UsUnits ? $"{km * MilesPerKilometer:N0} mi" : $"{km:N0} km" : "--";

        void DrawDue(ControlUnit cluster)
        {
            Widgets.Heading("Next service");
            double? km = State?.Kilometers, days = State?.Days;
            bool due = km <= 0 || days <= 0, soon = km < 1500 || days < 30;
            if (ImGui.BeginTable("due", 3, ImGuiTableFlags.SizingStretchSame))
            {
                Fact("Distance left", km < 0 ? $"{Distance(-km)} over" : Distance(km), km <= 0 ? Theme.Bad : km < 1500 ? Theme.Warn : Theme.Text);
                Fact("Time left", days is null ? "--" : days < 0 ? $"{-days:0} days over" : $"{days:0} days", days <= 0 ? Theme.Bad : days < 30 ? Theme.Warn : Theme.Text);
                Fact("Service code", string.IsNullOrWhiteSpace(State?.Code) ? "--" : State.Code, Theme.Text);
                ImGui.EndTable();
            }
            Widgets.Dim(km is null && days is null ? (App.Connected ? "The instrument cluster hasn't returned any service data." : "Shown once connected.")
                : due ? "The service is due." : soon ? "Due soon." : "Nothing due yet.");
            ImGui.Spacing();

            if (Oils.Count > 0)
            {
                ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted("Oil used");
                ImGui.SameLine();
                ImGui.SetNextItemWidth(Widgets.S(180));
                if (ImGui.BeginCombo("##oil", Oils.FirstOrDefault(o => o.value == Oil).name ?? "Not specified"))
                {
                    foreach (var (value, name) in Oils)
                    {
                        if (ImGui.Selectable(name, value == Oil))
                        {
                            Oil = value;
                        }
                    }
                    ImGui.EndCombo();
                }
                Widgets.Tooltip("The MB approval printed on the oil container, like MB 229.5. The car can use it for the length of the next interval.");
                Widgets.SameLineFor("Reset the service     ");
            }
            bool ready = App.Connected && !App.Busy;
            if (Widgets.PrimaryButton($"{Icons.Check}  Reset the service...", Theme.Accent, default, ready && km != null))
            {
                int oil = Oil;
                App.ConfirmDangerous("Reset the service?", $"This tells the car that the whole service that is due has been done, and the intervals start again. Only do it after the work is finished.\n\nIt is stored in the car's service history with the current mileage. Oil: {Oils.FirstOrDefault(o => o.value == oil).name ?? "not specified"}.",
                    () => Read(cluster, (slot, channel) => ServiceReset.Reset(slot, channel, oil), "Resetting the service", () => App.ShowMessage("Service reset", "The instrument cluster confirmed it. The new intervals are shown on the page.")));
            }
            Widgets.SameLineFor("Undo the last reset     ");
            if (Widgets.Button($"{Icons.History}  Undo the last reset...", ready && State?.CanUndo == true, "The instrument cluster doesn't allow it at the moment. It only does shortly after a reset."))
            {
                App.ConfirmDangerous("Undo the last service reset?", "The entry is removed from the service history again and the old intervals come back.",
                    () => Read(cluster, ServiceReset.Undo, "Undoing the reset", () => App.ShowMessage("Reset undone", "The instrument cluster confirmed it.")));
            }
            Widgets.SameLineFor("Read again     ");
            if (Widgets.Button($"{Icons.Refresh}  Read again", ready, "Connect to the car first"))
            {
                State = null;
            }
        }

        static void Fact(string label, string value, Vector4 color)
        {
            ImGui.TableNextColumn();
            ImGui.TextDisabled(label);
            Fonts.Push(Fonts.DisplaySmall);
            ImGui.PushStyleColor(ImGuiCol.Text, color);
            ImGui.TextUnformatted(value);
            ImGui.PopStyleColor();
            Fonts.Pop();
        }

        void DrawHistory()
        {
            Widgets.Heading("Service history");
            if (!ImGui.BeginTable("history", 4, ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingStretchSame))
            {
                return;
            }
            ImGui.TableSetupColumn("Service");
            ImGui.TableSetupColumn("Mileage");
            ImGui.TableSetupColumn("Driven since the one before");
            ImGui.TableSetupColumn("Time since the one before");
            ImGui.TableHeadersRow();
            for (int i = State.History.Count - 1; i >= 0; i--)
            {
                var record = State.History[i];
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextUnformatted($"{i + 1}");
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(Distance(record.Mileage));
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(Distance(record.Distance));
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(record.Days is double days ? $"{days:0} days" : "--");
            }
            ImGui.EndTable();
        }

        // ---------------------------------------------------------------- after repairs

        void DrawTeach(List<QuickAction> actions)
        {
            Widgets.Heading("After repairs");
            Widgets.Dim("What a control unit has to learn again or check after work on its parts.");
            foreach (var action in actions)
            {
                ImGui.Spacing();
                ImGui.PushID(action.Id);
                ActivationsPage.DrawButton(App, action, "Start...", new Vector2(Widgets.S(130), 0));
                ImGui.PopID();
                ImGui.SameLine(0, Widgets.S(14));
                ImGui.BeginGroup();
                Widgets.Heading(action.Label);
                Widgets.Dim(action.Note);
                ActivationsPage.DrawAnswer(App, action.Id, "Result");
                ImGui.EndGroup();
            }
            ImGui.Spacing();
            Widgets.Dim("The gearbox's adaptation reset is on the 7G-Tronic page. Each control unit's own page lists everything else it can do.");
        }
    }
}
