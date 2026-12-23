using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using ImGuiNET;

namespace Diogenes.UI
{
    // The starting point: every control unit in the car, whether it answers, and what it has stored
    public class QuickTestPage
    {
        public static string NoMeaning(ControlUnit unit) => unit.Cbf is null ? "Not described. Needs this control unit's CBF." : $"Not described in {unit.Cbf.FileName}.";

        readonly App App;
        ControlUnit Renaming = null;
        string RenameText = "";

        public QuickTestPage(App app)
        {
            App = app;
        }

        public void Draw()
        {
            var units = App.Units;
            Widgets.PageTitle("Quick test", App.Vin is string vin ? $"VIN {vin}" : "Asks every control unit in the car what it has stored. Nothing is changed.");
            if (units.Count == 0)
            {
                DrawEmpty();
                return;
            }

            if (Widgets.PrimaryButton($"{Icons.Play}  Start diagnosis", Theme.Accent, default, !App.Busy))
            {
                App.StartDiagnosis();
            }
            Widgets.Tooltip("Asks every control unit for its faults, picks your matching CBF files and connects.");
            Widgets.SameLineFor("Search again    ");
            if (Widgets.Button($"{Icons.Search}  Search again", !App.Busy, "Wait until this has finished"))
            {
                App.RunQuickTest(search: true, thenConnect: true);
            }
            Widgets.Tooltip("Looks for control units at every address. Takes a little longer, only needed after something was fitted or swapped.");
            Widgets.SameLineFor("Save report...    ");
            if (Widgets.Button($"{Icons.Save}  Save report...", units.Any(u => u.Tested != null) && !App.Busy, "Run the quick test first"))
            {
                App.SaveReport();
            }
            if (App.TotalFaults > 0)
            {
                Widgets.SameLineFor("Erase all faults...    ");
                if (Widgets.ColoredButton($"{Icons.Delete}  Erase all faults...", Theme.Bad, default, !App.Busy))
                {
                    App.AskEraseFaults(units.Where(u => u.FaultCount > 0).ToList());
                }
            }
            ImGui.Spacing();
            DrawSummary(units);
            ImGui.Spacing();
            DrawTable(units);
        }

        void DrawEmpty()
        {
            Widgets.EmptyState(Icons.CheckList, App.Busy ? "Looking for control units" : "See what your car has to say",
                App.Busy ? "Every possible address is asked once. This takes under a minute." : "Plug in the adapter, switch the ignition on and press start. It finds every control unit, reads the stored faults and connects. No CBF files needed.");
            if (App.Busy)
            {
                return;
            }
            float width = Widgets.S(220);
            Widgets.CenterNext(width);
            if (Widgets.PrimaryButton($"{Icons.Play}  Start diagnosis", Theme.Accent, new Vector2(width, Widgets.S(44))))
            {
                App.StartDiagnosis();
            }
        }

        void DrawSummary(List<ControlUnit> units)
        {
            if (units.All(u => u.Tested is null))
            {
                Widgets.Dim($"{units.Count} control units from last time, not tested yet today.");
                return;
            }
            int withFaults = units.Count(u => u.FaultCount > 0);
            int silent = units.Count(u => u.Tested != null && u.Error != null);
            int active = units.Sum(u => u.Faults?.Count(f => f.Active) ?? 0);
            if (App.TotalFaults == 0)
            {
                Widgets.Pill($"{Icons.Check}  No faults stored", Theme.Good);
            }
            else
            {
                Widgets.Pill($"{App.TotalFaults} fault{(App.TotalFaults == 1 ? "" : "s")} in {withFaults} control unit{(withFaults == 1 ? "" : "s")}", active > 0 ? Theme.Bad : Theme.Warn);
                if (active > 0)
                {
                    ImGui.SameLine();
                    Widgets.Pill($"{active} active right now", Theme.Bad);
                }
            }
            if (silent > 0)
            {
                ImGui.SameLine();
                Widgets.Pill($"{silent} without a result", Theme.Dim);
            }
            ImGui.SameLine();
            ImGui.TextDisabled($"Tested {App.LastTest:HH:mm}");
        }

        void DrawTable(List<ControlUnit> units)
        {
            if (!ImGui.BeginTable("units", 5, ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.ScrollY | ImGuiTableFlags.PadOuterX, ImGui.GetContentRegionAvail()))
            {
                return;
            }
            // the part numbers go first when there is little room, they are in the tooltip too
            Narrow = ImGui.GetContentRegionAvail().X < Widgets.S(780);
            ImGui.TableSetupScrollFreeze(0, 1);
            ImGui.TableSetupColumn("Control unit", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("Address", ImGuiTableColumnFlags.WidthFixed, Widgets.S(110));
            ImGui.TableSetupColumn("Hardware / software", ImGuiTableColumnFlags.WidthFixed | (Narrow ? ImGuiTableColumnFlags.Disabled : 0), Widgets.S(230));
            ImGui.TableSetupColumn("Result", ImGuiTableColumnFlags.WidthFixed, Widgets.S(Narrow ? 140 : 190));
            ImGui.TableSetupColumn("##actions", ImGuiTableColumnFlags.WidthFixed, Widgets.S(Narrow ? 70 : 100));
            ImGui.TableHeadersRow();
            foreach (var unit in units.ToList())
            {
                ImGui.PushID(unit.RequestId);
                DrawUnit(unit);
                ImGui.PopID();
            }
            ImGui.EndTable();
        }

        bool Narrow;

        static string Numbers(ControlUnit unit)
        {
            string numbers = string.Join(" / ", new[] { unit.HardwareNumber, unit.SoftwareNumber }.Where(x => !string.IsNullOrEmpty(x)));
            return numbers.Length > 0 ? numbers : unit.VariantId >= 0 ? $"version {unit.VariantId:X4}" : "";
        }

        void DrawUnit(ControlUnit unit)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            bool expandable = unit.FaultCount > 0;
            ImGui.AlignTextToFramePadding();
            if (ImGui.Selectable("##row", false, ImGuiSelectableFlags.SpanAllColumns | ImGuiSelectableFlags.AllowOverlap, new Vector2(0, ImGui.GetFrameHeight())) && expandable)
            {
                unit.ShowFaults = !unit.ShowFaults;
            }
            DrawMenu(unit);
            ImGui.SameLine(0, 0);
            ImGui.AlignTextToFramePadding();
            ImGui.TextDisabled(expandable ? (unit.ShowFaults ? Icons.ChevronDown : Icons.ChevronRight) : " ");
            ImGui.SameLine(Widgets.S(34));
            if (Renaming == unit)
            {
                DrawRename(unit);
            }
            else
            {
                Fonts.Push(Fonts.Semibold);
                Widgets.Clipped(unit.Name, ImGui.GetContentRegionAvail().X - Widgets.S(Narrow ? 0 : 90));
                Fonts.Pop();
                if (Narrow)
                {
                    Widgets.Tooltip(string.Join("\n", new[] { unit.Cbf?.EcuName, Numbers(unit) }.Where(x => !string.IsNullOrEmpty(x))));
                }
                else if (unit.Cbf != null)
                {
                    ImGui.SameLine();
                    ImGui.TextDisabled(unit.Cbf.EcuName);
                    Widgets.Tooltip($"Your {unit.Cbf.FileName} describes this control unit" + (CbfLibrary.KnowsVersion(unit.Cbf, unit) ? ", including its exact version." : ", but not this exact version."));
                }
            }

            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            Widgets.Mono(unit.Ids, dim: true);
            Widgets.Tooltip($"Requests go to {unit.RequestId:X3}, answers come from {unit.ResponseId:X3} ({(unit.Kwp ? "KWP2000" : "UDS")})");

            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            Widgets.Clipped(Numbers(unit), Widgets.S(226));

            ImGui.TableNextColumn();
            ImGui.SetCursorPosY(ImGui.GetCursorPosY() + (ImGui.GetFrameHeight() - ImGui.GetTextLineHeight()) * 0.5f - Widgets.S(2));
            if (unit.Tested is null)
            {
                Widgets.Pill("Not tested", Theme.Dim);
            }
            else if (unit.Error != null)
            {
                Widgets.Pill("No result", Theme.Dim);
                Widgets.Tooltip(unit.Error);
            }
            else if (unit.FaultCount == 0)
            {
                Widgets.Pill($"{Icons.Check}  No faults", Theme.Good);
            }
            else
            {
                Widgets.Pill($"{unit.FaultCount} fault{(unit.FaultCount == 1 ? "" : "s")}{(unit.HasActiveFault ? ", active" : "")}", unit.HasActiveFault ? Theme.Bad : Theme.Warn);
            }

            ImGui.TableNextColumn();
            if (Widgets.Button("Open", !App.Busy, "Wait until this has finished", new Vector2(-1, 0)))
            {
                App.OpenUnit(unit);
            }
            Widgets.Tooltip(unit.Cbf != null ? $"Open it with {unit.Cbf.FileName}: values, activations, procedures and coding" : "Open it without a CBF: identification, faults and raw commands");

            if (expandable && unit.ShowFaults)
            {
                foreach (var fault in unit.Faults)
                {
                    ImGui.TableNextRow();
                    ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg0, Theme.U32(Theme.WithAlpha(Theme.Card, 1f)));
                    ImGui.TableNextColumn();
                    ImGui.SetCursorPosX(ImGui.GetCursorPosX() + Widgets.S(34));
                    ImGui.TextWrapped(fault.Meaning ?? NoMeaning(unit));
                    ImGui.TableNextColumn();
                    Widgets.Mono(fault.Code);
                    ImGui.TableNextColumn();
                    ImGui.TableNextColumn();
                    FaultsPage.StatePill(fault);
                    ImGui.TableNextColumn();
                }
            }
        }

        void DrawMenu(ControlUnit unit)
        {
            if (!ImGui.BeginPopupContextItem("menu"))
            {
                return;
            }
            if (ImGui.MenuItem("Rename..."))
            {
                Renaming = unit;
                RenameText = unit.Name;
            }
            if (ImGui.MenuItem("Erase its faults...", null, false, unit.FaultCount > 0 && !App.Busy))
            {
                App.AskEraseFaults(new List<ControlUnit> { unit });
            }
            if (ImGui.MenuItem("Read next to the main one", null, false, !App.Busy))
            {
                App.AddExtra(App.BestDefinition(unit));
            }
            if (ImGui.MenuItem("Remove from this list"))
            {
                App.Units.Remove(unit);
                AppSettings.Current.Save();
            }
            ImGui.EndPopup();
        }

        void DrawRename(ControlUnit unit)
        {
            ImGui.SetNextItemWidth(Widgets.S(260));
            ImGui.SetKeyboardFocusHere();
            bool done = ImGui.InputText("##name", ref RenameText, 60, ImGuiInputTextFlags.EnterReturnsTrue | ImGuiInputTextFlags.AutoSelectAll);
            if (done)
            {
                unit.CustomName = RenameText.Trim();
                AppSettings.Current.Save();
            }
            if (done || ImGui.IsKeyPressed(ImGuiKey.Escape) || (ImGui.IsMouseClicked(ImGuiMouseButton.Left) && !ImGui.IsItemHovered()))
            {
                Renaming = null;
            }
        }
    }
}
