using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using ImGuiNET;

namespace Diogenes.UI
{
    // Every stored fault of every control unit in one list
    public class FaultsPage
    {
        readonly App App;
        string Search = "";
        bool ActiveOnly = false;

        public FaultsPage(App app)
        {
            App = app;
        }

        public static void StatePill(FaultMemoryReader.Fault fault)
        {
            Widgets.Pill(fault.State, fault.Active ? Theme.Bad : fault.Pending ? Theme.Warn : Theme.Dim);
            Widgets.Tooltip((fault.Active ? "The problem is there right now."
                : fault.Pending ? "Seen once, not confirmed yet. It disappears by itself if it doesn't happen again."
                : "It happened before but isn't there at the moment.") + $"\n\nStatus byte 0x{fault.Status:X2}");
        }

        public void Draw()
        {
            Widgets.PageTitle("Faults", "What the control units have stored, with the active ones first.");
            var units = App.Units.Where(u => u.Tested != null).ToList();
            if (units.Count == 0)
            {
                Widgets.EmptyState(Icons.Warning, "No faults read yet", "The diagnosis reads the fault memory of every control unit. Connecting reads the ones you have open.");
                float width = Widgets.S(220);
                Widgets.CenterNext(width);
                if (Widgets.PrimaryButton($"{Icons.Play}  Start diagnosis", Theme.Accent, new Vector2(width, 0), !App.Busy))
                {
                    App.StartDiagnosis();
                }
                return;
            }
            if (Widgets.PrimaryButton($"{Icons.Refresh}  Read again", Theme.Accent, default, !App.Busy))
            {
                App.RunQuickTest(search: false);
            }
            ImGui.SameLine();
            if (Widgets.Button($"{Icons.Save}  Save report...", !App.Busy))
            {
                App.SaveReport();
            }
            ImGui.SameLine();
            if (Widgets.ColoredButton($"{Icons.Delete}  Erase all...", Theme.Bad, default, !App.Busy && App.TotalFaults > 0))
            {
                App.AskEraseFaults(units.Where(u => u.FaultCount > 0).ToList());
            }
            if (App.TotalFaults == 0)
            {
                int silent = units.Count(u => u.Error != null);
                Widgets.EmptyState(Icons.CheckCircle, "No faults stored", $"{units.Count - silent} control unit{(units.Count - silent == 1 ? "" : "s")} answered and none has anything stored." + (silent > 0 ? $" {silent} gave no result." : ""));
                return;
            }
            Widgets.SameLineFor("a search box this wide..............");
            ImGui.SetNextItemWidth(Widgets.S(260));
            ImGui.InputTextWithHint("##search", "Search code or meaning", ref Search, 128);
            Widgets.SameLineFor("[ ]  Active only");
            Widgets.Checkbox("Active only", ref ActiveOnly);
            ImGui.Spacing();
            DrawTable(units);
        }

        void DrawTable(List<ControlUnit> units)
        {
            string filter = Search.Trim().ToLowerInvariant();
            var rows = units.Where(u => u.Faults != null).SelectMany(u => u.Faults.Select(f => (unit: u, fault: f)))
                .Where(x => (!ActiveOnly || x.fault.Active) && $"{x.fault.Code} {x.fault.Meaning} {x.unit.Name}".ToLowerInvariant().Contains(filter))
                .OrderBy(x => x.fault.Active ? 0 : x.fault.Pending ? 1 : 2).ToList();
            if (rows.Count == 0)
            {
                Widgets.Dim("Nothing matches.");
                return;
            }
            if (!ImGui.BeginTable("faults", 5, ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.ScrollY | ImGuiTableFlags.PadOuterX, ImGui.GetContentRegionAvail()))
            {
                return;
            }
            ImGui.TableSetupScrollFreeze(0, 1);
            ImGui.TableSetupColumn("Code", ImGuiTableColumnFlags.WidthFixed, Widgets.S(110));
            ImGui.TableSetupColumn("State", ImGuiTableColumnFlags.WidthFixed, Widgets.S(130));
            ImGui.TableSetupColumn("Meaning", ImGuiTableColumnFlags.WidthStretch, 1.6f);
            ImGui.TableSetupColumn("Control unit", ImGuiTableColumnFlags.WidthStretch, 0.8f);
            ImGui.TableSetupColumn("##menu", ImGuiTableColumnFlags.WidthFixed, Widgets.S(44));
            ImGui.TableHeadersRow();
            for (int i = 0; i < rows.Count; i++)
            {
                var (unit, fault) = rows[i];
                ImGui.PushID(i);
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                Widgets.Mono(fault.Code);
                ImGui.TableNextColumn();
                StatePill(fault);
                ImGui.TableNextColumn();
                if (fault.Meaning is string meaning)
                {
                    ImGui.TextWrapped(meaning);
                    if (!string.IsNullOrEmpty(fault.Original) && fault.Original != meaning)
                    {
                        Widgets.Tooltip($"Original: {fault.Original}");
                    }
                }
                else
                {
                    Widgets.Dim(unit.Cbf is null ? "Specific to this control unit, its CBF would explain it." : "Not listed in this control unit's CBF.");
                }
                ImGui.TableNextColumn();
                ImGui.TextWrapped(unit.Name);
                ImGui.TableNextColumn();
                if (ImGui.SmallButton(Icons.More))
                {
                    ImGui.OpenPopup("menu");
                }
                if (ImGui.BeginPopup("menu"))
                {
                    if (ImGui.MenuItem("Copy"))
                    {
                        ImGui.SetClipboardText($"{fault.Code} {fault.Meaning} ({fault.State}, {unit.Name})");
                    }
                    if (ImGui.MenuItem($"Erase the faults in {unit.Name}...", null, false, !App.Busy))
                    {
                        App.AskEraseFaults(new List<ControlUnit> { unit });
                    }
                    ImGui.EndPopup();
                }
                ImGui.PopID();
            }
            ImGui.EndTable();
        }
    }
}
