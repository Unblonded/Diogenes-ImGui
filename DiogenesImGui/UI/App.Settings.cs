using System;
using System.IO;
using System.Linq;
using System.Numerics;
using Diogenes.Translation;
using ImGuiNET;

namespace Diogenes.UI
{
    public partial class App
    {
        void DrawSettings()
        {
            Widgets.PageTitle("Settings", null);
            float width = Math.Min(ImGui.GetContentRegionAvail().X, Widgets.S(760));

            Section("Appearance", width, () =>
            {
                Option("Light colors", null, Settings.LightTheme, v => Settings.LightTheme = v);
                Option("Show °F, mph and psi", null, Settings.UsUnits, v => Settings.UsUnits = v);
                float size = Settings.FontSize;
                ImGui.SetNextItemWidth(Widgets.S(220));
                // applied when let go, otherwise the slider would move away from under the mouse
                if (ImGui.SliderFloat("Text size", ref TextSize, 13f, 28f, "%.0f"))
                {
                    TextSizeEditing = true;
                }
                if (ImGui.IsItemDeactivatedAfterEdit())
                {
                    Settings.FontSize = TextSize;
                    Settings.Save();
                    TextSizeEditing = false;
                }
                if (!TextSizeEditing)
                {
                    TextSize = size;
                }
            });

            Section("Your CBF files", width, () =>
            {
                Widgets.Dim("Not required. When a file here matches a control unit in your car, it is used automatically and you get all of its commands, readings and fault texts.");
                Option("Use matching files automatically when connecting", null, Settings.UseMatchingCbf, v => Settings.UseMatchingCbf = v);
                foreach (string folder in CbfLibrary.Folders())
                {
                    ImGui.PushID(folder);
                    ImGui.TextDisabled(Icons.Open);
                    ImGui.SameLine();
                    Widgets.Clipped(folder, ImGui.GetContentRegionAvail().X - Widgets.S(60));
                    if (Settings.CbfFolders.Contains(folder))
                    {
                        ImGui.SameLine();
                        if (ImGui.SmallButton(Icons.Close))
                        {
                            Settings.CbfFolders.Remove(folder);
                            Settings.Save();
                            CbfLibrary.Refresh(OnMainThread);
                        }
                        Widgets.Tooltip("Stop looking in this folder. The files stay where they are.");
                    }
                    ImGui.PopID();
                }
                if (ImGui.Button($"{Icons.Add}  Add a folder..."))
                {
                    string folder = FileDialogs.PickFolder("Select the folder with your CBF files");
                    if (folder != null && !Settings.CbfFolders.Contains(folder))
                    {
                        Settings.CbfFolders.Add(folder);
                        Settings.Save();
                        CbfLibrary.Refresh(OnMainThread);
                    }
                }
                ImGui.SameLine();
                ImGui.AlignTextToFramePadding();
                ImGui.TextDisabled(CbfLibrary.Pending > 0 ? $"Reading {CbfLibrary.Pending} more files..." : $"{CbfLibrary.Entries.Count} files found");
            });

            Section("Translation", width, () =>
            {
                Option("Translate German to English", null, Settings.TranslateToEnglish, v => { Settings.TranslateToEnglish = v; NotifyCbfOrVariantChange(); });
                ImGui.BeginDisabled(!Settings.TranslateToEnglish);
                Option("Use online translation", "Better wording. Sends the German texts from your CBFs to a translation service.", Settings.UseOnlineTranslation, v => { Settings.UseOnlineTranslation = v; NotifyCbfOrVariantChange(); });
                Option("Show the original German names too", null, Settings.ShowOriginalNames, v => Settings.ShowOriginalNames = v);
                ImGui.EndDisabled();
                if (Settings.TranslateToEnglish && Settings.UseOnlineTranslation)
                {
                    Widgets.Dim(OnlineTranslator.Unavailable ? "The translation service can't be reached, the built-in dictionary is used."
                        : OnlineTranslator.PendingCount > 0 ? $"{OnlineTranslator.PendingCount} texts left to translate" : "Everything shown so far is translated.");
                }
            });

            Section("Expert", width, () =>
            {
                Option("Advanced mode", "Shows raw bytes, the bus trace, a command console and the flash page.", Settings.AdvancedMode, v => Settings.AdvancedMode = v);
                Option("Detect the software version when connecting", null, Settings.AutoIdentifyVariant, v => Settings.AutoIdentifyVariant = v);
                if (Settings.AdvancedMode && CbfLoaded)
                {
                    DrawConnectionDetails();
                }
            });

            ImGui.TextDisabled($"Settings, coding backups and logs are kept in {AppSettings.SettingsFolder}");
            if (ImGui.Button($"{Icons.Open}  Show folder"))
            {
                Directory.CreateDirectory(AppSettings.SettingsFolder);
                var start = new System.Diagnostics.ProcessStartInfo(OperatingSystem.IsWindows() ? "explorer.exe" : OperatingSystem.IsMacOS() ? "open" : "xdg-open");
                start.ArgumentList.Add(AppSettings.SettingsFolder);
                System.Diagnostics.Process.Start(start);
            }
        }

        float TextSize = 18;
        bool TextSizeEditing = false;

        static void Section(string title, float width, Action content)
        {
            Widgets.Heading(title);
            ImGui.PushStyleColor(ImGuiCol.ChildBg, Theme.Card);
            ImGui.BeginChild(title, new Vector2(width, 0), ImGuiChildFlags.Border | ImGuiChildFlags.AutoResizeY, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
            content();
            ImGui.EndChild();
            ImGui.PopStyleColor();
            ImGui.Dummy(new Vector2(0, Widgets.S(8)));
        }

        static void Option(string label, string explanation, bool value, Action<bool> set)
        {
            if (Widgets.Checkbox(label, ref value))
            {
                set(value);
                Settings.Save();
            }
            if (explanation != null)
            {
                ImGui.Indent(ImGui.GetFrameHeight() + ImGui.GetStyle().ItemInnerSpacing.X);
                Widgets.Dim(explanation);
                ImGui.Unindent(ImGui.GetFrameHeight() + ImGui.GetStyle().ItemInnerSpacing.X);
            }
        }

        // version and connection values of the main control unit
        void DrawConnectionDetails()
        {
            ImGui.Separator();
            Widgets.Heading(EcuTitle(PrimarySlot));
            ImGui.BeginDisabled(Connected);
            ImGui.SetNextItemWidth(Widgets.S(420));
            if (ImGui.BeginCombo("Connection", SelectedInterface >= 0 ? Interfaces[SelectedInterface] : "none"))
            {
                for (int i = 0; i < Interfaces.Count; i++)
                {
                    if (ImGui.Selectable(Interfaces[i], i == SelectedInterface))
                    {
                        SelectInterface(i);
                    }
                }
                ImGui.EndCombo();
            }
            ImGui.EndDisabled();
            Widgets.Tooltip("Bus and protocol from the CBF file. The one with 500 kbit/s is right for the OBD port and already chosen.");
            if (Ctx.PrimaryEcu.ECUVariants.Count > 0)
            {
                ImGui.SetNextItemWidth(Widgets.S(420));
                if (ImGui.BeginCombo("Version", Ctx.PrimaryVariant is null ? "not known" : VariantName(Ctx.PrimaryVariant)))
                {
                    if (ImGui.Selectable("not known", Ctx.PrimaryVariant is null))
                    {
                        SetVariant(null);
                    }
                    foreach (var variant in Ctx.PrimaryEcu.ECUVariants)
                    {
                        if (ImGui.Selectable($"{VariantName(variant)}##{variant.Qualifier}", variant == Ctx.PrimaryVariant))
                        {
                            SetVariant(variant);
                        }
                    }
                    ImGui.EndCombo();
                }
                Widgets.Tooltip("Found automatically when connecting. Picking the wrong one shows commands this control unit doesn't have.");
            }
            if (!ImGui.TreeNode("Timing and addresses"))
            {
                return;
            }
            Widgets.Dim(Connected ? "Disconnect to change these." : "Used for the next connection. Only change these if you know why.");
            ImGui.BeginDisabled(Connected);
            if (ImGui.BeginTable("comparams", 2, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.ScrollY, new Vector2(0, Widgets.S(300))))
            {
                ImGui.TableSetupColumn("Parameter", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("Value", ImGuiTableColumnFlags.WidthFixed, Widgets.S(160));
                for (int i = 0; i < Ctx.PreConnectParameters.Count; i++)
                {
                    var p = Ctx.PreConnectParameters[i];
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(p.Name);
                    ImGui.TableNextColumn();
                    int value = p.Value;
                    ImGui.SetNextItemWidth(-1);
                    if (ImGui.InputInt($"##cp{i}", ref value, 0))
                    {
                        p.Value = value;
                    }
                }
                ImGui.EndTable();
            }
            ImGui.EndDisabled();
            ImGui.TreePop();
        }
    }
}
