using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Caesar;
using Diogenes.Translation;
using ImGuiNET;

namespace Diogenes.UI
{
    // Shows the settings a control unit is coded to in plain English, and changes them where the CBF describes the
    // write completely. The old coding is saved before every write.
    public class CodingPage
    {
        class SavedCoding
        {
            public string Path;
            public CodingBlock.Backup Data;
        }

        readonly App App;
        static DiogenesSharedContext Ctx => DiogenesSharedContext.Singleton;
        static AppSettings Settings => AppSettings.Current;

        List<CodingBlock> Blocks = new List<CodingBlock>();
        CodingBlock Selected = null;
        string BlockSearch = "";
        string Search = "";
        List<SavedCoding> Backups = new List<SavedCoding>();

        public CodingPage(App app)
        {
            App = app;
        }

        public void NotifyCbfOrVariantChange()
        {
            string keep = Selected?.Domain.Qualifier;
            Blocks.Clear();
            Selected = null;
            if (!App.CbfLoaded)
            {
                return;
            }
            // the version knows exactly which blocks apply; without one, show the whole catalog
            var variant = Ctx.PrimaryVariant;
            var domains = variant != null && variant.VCDomains.Count > 0 ? variant.VCDomains : Ctx.PrimaryEcu.GlobalVCDs;
            Blocks = domains.Where(d => d != null).GroupBy(d => d.Qualifier).Select(g => new CodingBlock(g.First(), Ctx.PrimaryEcu, variant)).ToList();
            Selected = Blocks.FirstOrDefault(b => b.Domain.Qualifier == keep) ?? Blocks.FirstOrDefault(b => b.WhyReadOnly is null) ?? Blocks.FirstOrDefault();
        }

        static string BlockName(CodingBlock b)
        {
            string original = Tr.Original(b.Domain.Name_CTF);
            return string.IsNullOrWhiteSpace(original) ? Tr.Qualifier(b.Domain.Qualifier) : Tr.Ctf(b.Domain.Name_CTF, Tr.Kind.Title);
        }

        static string SettingName(VCFragment f, out string original)
        {
            original = Tr.Original(f.Name_CTF);
            if (string.IsNullOrWhiteSpace(original))
            {
                original = f.Qualifier ?? "";
                return Tr.Qualifier(f.Qualifier);
            }
            return Tr.Ctf(f.Name_CTF, Tr.Kind.Title);
        }

        static string OptionName(VCSubfragment s, out string original)
        {
            int id = string.IsNullOrWhiteSpace(Tr.Original(s.Description_CTF)) ? s.Name_CTF : s.Description_CTF;
            original = Tr.Original(id);
            if (string.IsNullOrWhiteSpace(original))
            {
                original = s.QualifierUsuallyDisabled ?? BitUtility.BytesToHex(s.Dump, true);
                return original;
            }
            return Tr.Ctf(id, Tr.Kind.Sentence);
        }

        // ---------------------------------------------------------------- drawing

        public void Draw()
        {
            if (Blocks.Count == 0)
            {
                Widgets.EmptyState(Icons.Tune, "Nothing to code here", App.PrimarySlot.IsBuiltIn
                    ? "Coding is described in the control unit's CBF file, and this one is open without a CBF."
                    : "This CBF has no coding blocks" + (Ctx.PrimaryVariant is null ? ", or lists them per version. Connect so the version can be detected." : "."));
                return;
            }
            float left = Widgets.S(290);
            DrawBlockList(left);
            ImGui.SameLine();
            ImGui.PushStyleColor(ImGuiCol.ChildBg, Vector4.Zero);
            ImGui.BeginChild("block", Vector2.Zero);
            ImGui.PopStyleColor();
            DrawBlock(Selected);
            ImGui.EndChild();
        }

        void DrawBlockList(float width)
        {
            ImGui.BeginChild("blocks", new Vector2(width, 0), ImGuiChildFlags.Border);
            ImGui.SetNextItemWidth(-1);
            ImGui.InputTextWithHint("##blocksearch", "Search blocks", ref BlockSearch, 64);
            string filter = BlockSearch.Trim().ToLowerInvariant();
            for (int i = 0; i < Blocks.Count; i++)
            {
                var block = Blocks[i];
                string name = BlockName(block);
                if (!$"{name} {block.Domain.Qualifier}".ToLowerInvariant().Contains(filter))
                {
                    continue;
                }
                ImGui.PushID(i);
                if (ImGui.Selectable("##pick", block == Selected, ImGuiSelectableFlags.AllowOverlap))
                {
                    Selected = block;
                }
                Widgets.Tooltip($"{name}\n{block.Domain.Qualifier}" + (block.WhyReadOnly is null ? "" : $"\n\nCan't be changed: {block.WhyReadOnly}"));
                ImGui.SameLine(Widgets.S(8));
                bool changed = block.Changes.Any();
                ImGui.PushStyleColor(ImGuiCol.Text, changed ? Theme.Modified : block.Coding != null ? Theme.Good : Theme.Dim);
                ImGui.TextUnformatted(block.WhyReadOnly != null ? Icons.Lock : changed ? Icons.Tune : block.Coding != null ? Icons.Check : " ");
                ImGui.PopStyleColor();
                ImGui.SameLine(Widgets.S(36));
                ImGui.TextUnformatted(name);
                ImGui.PopID();
            }
            ImGui.EndChild();
        }

        void DrawBlock(CodingBlock block)
        {
            if (block is null)
            {
                return;
            }
            bool idle = App.Connected && !App.Busy;
            string reason = !App.Connected ? "Connect to the car first" : "Wait until this has finished";
            if (Widgets.PrimaryButton($"{Icons.Refresh}  Read from car", Theme.Accent, default, idle && block.WhyNotReadable is null))
            {
                Read(new List<CodingBlock> { block });
            }
            Widgets.Tooltip(block.WhyNotReadable ?? (idle ? null : reason));
            ImGui.SameLine();
            var readable = Blocks.Where(b => b.WhyNotReadable is null).ToList();
            if (Widgets.Button("Read all", idle && readable.Count > 0, reason))
            {
                Read(readable);
            }
            Widgets.Tooltip($"Reads all {readable.Count} readable blocks, changes that weren't written are lost");
            ImGui.SameLine();
            var read = Blocks.Where(b => b.Coding != null).ToList();
            if (Widgets.Button($"{Icons.Save}  Back up", read.Count > 0, "Read the coding first"))
            {
                SaveBackups(read);
            }
            Widgets.Tooltip($"Saves what was read ({read.Count} blocks) so it can be put back later");
            Widgets.SameLineFor("Backups    ");
            if (ImGui.Button($"{Icons.History}  Backups"))
            {
                LoadBackupList();
                ImGui.OpenPopup("backups");
            }
            DrawBackups();

            var changes = block.Changes.ToList();
            if (changes.Count > 0)
            {
                Widgets.SameLineFor("Write 10 changes...");
                if (Widgets.ColoredButton($"Write {changes.Count} change{(changes.Count == 1 ? "" : "s")}...", Theme.Modified, default, idle))
                {
                    AskWrite(block, block.WithChanges(), changes.Select(c => $"{SettingName(c.Fragment, out _)}: {(c.Current is null ? "unknown" : OptionName(c.Current, out _))}  ->  {OptionName(c.Chosen, out _)}").ToList());
                }
                Widgets.Tooltip(idle ? null : reason);
                Widgets.SameLineFor("Undo");
                if (ImGui.Button("Undo"))
                {
                    block.Load(block.Coding);
                }
            }

            Fonts.Push(Fonts.Semibold);
            ImGui.TextWrapped(BlockName(block));
            Fonts.Pop();
            if (block.WhyReadOnly != null)
            {
                Widgets.Dim($"{Icons.Lock}  Can only be looked at. {block.WhyReadOnly}");
            }
            else if (Ctx.PrimaryVariant is null && App.Connected)
            {
                Widgets.Colored(Theme.Warn, "The version of this control unit isn't known, so writing is off. Its coding may be laid out differently from this CBF.");
            }
            else if (block.Coding is null)
            {
                Widgets.Dim("Read it from the car to see what is set and to change it.");
            }
            if (Settings.AdvancedMode)
            {
                Widgets.Dim($"{block.Domain.Qualifier}, {block.Domain.DumpSize} bytes, read with {block.Domain.ReadServiceName}, written with {block.Domain.WriteServiceName}");
                if (block.Coding != null)
                {
                    Fonts.Push(Fonts.Mono);
                    ImGui.TextWrapped(BitUtility.BytesToHex(block.Changes.Any() ? block.WithChanges() : block.Coding, true));
                    Fonts.Pop();
                }
            }
            ImGui.SetNextItemWidth(Widgets.S(320));
            ImGui.InputTextWithHint("##search", "Search settings (English or German)", ref Search, 128);
            DrawSettings(block);
        }

        void DrawSettings(CodingBlock block)
        {
            if (!ImGui.BeginTable("settings", 2, ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.ScrollY | ImGuiTableFlags.PadOuterX, ImGui.GetContentRegionAvail()))
            {
                return;
            }
            ImGui.TableSetupScrollFreeze(0, 1);
            ImGui.TableSetupColumn("Setting", ImGuiTableColumnFlags.WidthStretch, 1.2f);
            ImGui.TableSetupColumn(block.Coding is null ? "Can be" : "Set to", ImGuiTableColumnFlags.WidthStretch, 1f);
            ImGui.TableHeadersRow();
            string filter = Search.Trim().ToLowerInvariant();
            for (int i = 0; i < block.Settings.Count; i++)
            {
                var setting = block.Settings[i];
                string name = SettingName(setting.Fragment, out string original);
                if (filter.Length > 0 && !$"{name} {original}".ToLowerInvariant().Contains(filter))
                {
                    continue;
                }
                ImGui.PushID(i);
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.AlignTextToFramePadding();
                if (setting.Changed)
                {
                    ImGui.PushStyleColor(ImGuiCol.Text, Theme.Modified);
                }
                ImGui.TextWrapped(name);
                if (setting.Changed)
                {
                    ImGui.PopStyleColor();
                }
                Widgets.Tooltip($"{original}\n{setting.Fragment.Qualifier}" + (Settings.AdvancedMode ? $"\nbit {setting.Fragment.ByteBitPos}, {setting.Fragment.BitLength} bits" : ""));
                if (Settings.ShowOriginalNames && Tr.IsTranslated(original, name))
                {
                    Widgets.Dim(original);
                }
                ImGui.TableNextColumn();
                DrawValue(block, setting);
                ImGui.PopID();
            }
            ImGui.EndTable();
        }

        void DrawValue(CodingBlock block, CodingBlock.Setting setting)
        {
            var options = setting.Fragment.Subfragments;
            if (block.Coding is null || !setting.Editable || Ctx.PrimaryVariant is null)
            {
                ImGui.AlignTextToFramePadding();
                if (block.Coding is null)
                {
                    string list = string.Join(", ", options.Take(4).Select(o => OptionName(o, out _))) + (options.Count > 4 ? $" and {options.Count - 4} more" : "");
                    Widgets.Dim(options.Count == 0 ? "a free value" : list);
                    if (options.Count > 4)
                    {
                        Widgets.Tooltip(string.Join("\n", options.Take(60).Select(o => OptionName(o, out _))));
                    }
                }
                else if (setting.Current is null)
                {
                    Widgets.Dim(options.Count == 0 ? "a free value, not shown" : "A value this CBF doesn't list, left alone");
                }
                else
                {
                    ImGui.TextWrapped(OptionName(setting.Current, out _));
                }
                return;
            }
            ImGui.SetNextItemWidth(-1);
            if (!ImGui.BeginCombo("##value", OptionName(setting.Chosen, out _)))
            {
                return;
            }
            for (int i = 0; i < options.Count; i++)
            {
                string label = OptionName(options[i], out string original);
                if (ImGui.Selectable($"{label}{(options[i] == setting.Current ? "   (now)" : "")}##{i}", options[i] == setting.Chosen))
                {
                    setting.Chosen = options[i];
                }
                if (Tr.IsTranslated(original, label))
                {
                    Widgets.Tooltip($"Original: {original}");
                }
            }
            ImGui.EndCombo();
        }

        // ---------------------------------------------------------------- reading and writing

        void Read(List<CodingBlock> blocks)
        {
            var results = new List<(CodingBlock block, byte[] coding)>();
            var errors = new List<string>();
            var names = blocks.ToDictionary(b => b, BlockName);
            App.RunBackground("Reading coding", () =>
            {
                var cancel = App.AllowCancel();
                for (int i = 0; i < blocks.Count && !cancel.IsCancellationRequested; i++)
                {
                    App.Progress = (float)i / blocks.Count;
                    App.ProgressText = $"Reading coding {i + 1} of {blocks.Count}";
                    try
                    {
                        results.Add((blocks[i], blocks[i].ReadFrom(Ctx.Channel)));
                    }
                    catch (Exception ex)
                    {
                        errors.Add($"{names[blocks[i]]}: {ex.Message}");
                    }
                }
            }, () =>
            {
                foreach (var (block, coding) in results)
                {
                    block.Load(coding);
                }
                Console.WriteLine($"Read {results.Count} coding block(s)" + (errors.Count > 0 ? $", {errors.Count} could not be read" : ""));
                if (errors.Count > 0)
                {
                    App.ShowMessage(results.Count > 0 ? "Some blocks could not be read" : "Could not read the coding", string.Join("\n\n", errors));
                }
            });
        }

        CodingBlock.Backup NewBackup(CodingBlock block) => new CodingBlock.Backup
        {
            Ecu = Ctx.PrimaryEcu.Qualifier,
            Version = Ctx.PrimaryVariant?.Qualifier,
            Vin = App.IsDemoCar ? "demo" : App.Vin,
            Block = block.Domain.Qualifier,
            Time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
        };

        void AskWrite(CodingBlock block, byte[] coding, List<string> lines)
        {
            string list = string.Join("\n", lines.Take(15)) + (lines.Count > 15 ? $"\nand {lines.Count - 15} more" : "");
            App.ConfirmDangerous($"Change the coding of {App.PrimarySlot.Name}?", $"{BlockName(block)}\n\n{list}\n\nThe current coding is saved first, so you can put it back under Backups. Keep the ignition on until it has finished.", () => Write(block, coding));
        }

        void Write(CodingBlock block, byte[] coding)
        {
            byte[] expected = block.Coding;
            var backup = NewBackup(block);
            string path = CodingBlock.Backup.NewPath(backup.Ecu, backup.Block);
            string name = BlockName(block);
            bool worked = false;
            byte[] now = null;
            App.RunBackground("Writing coding", () =>
            {
                App.CriticalJob = "Writing coding";
                try
                {
                    block.WriteTo(Ctx.Channel, expected, coding, path, backup);
                    worked = true;
                }
                finally
                {
                    App.CriticalJob = null;
                    if (!worked)
                    {
                        try
                        {
                            now = block.ReadFrom(Ctx.Channel);
                        }
                        catch (Exception)
                        {
                            // the error that stopped the write is the one worth showing
                        }
                    }
                }
            }, () =>
            {
                block.Load(worked ? coding : now ?? block.Coding);
                if (worked)
                {
                    Console.WriteLine($"Coding written: {name}. Old coding saved in {path}");
                    App.ShowMessage("Coding changed", $"{name} was written and read back correctly.\n\nSome control units only use it after the ignition has been off for a minute. The old coding is under Backups.");
                }
            });
        }

        // ---------------------------------------------------------------- backups

        void SaveBackups(List<CodingBlock> blocks)
        {
            try
            {
                foreach (var block in blocks)
                {
                    var backup = NewBackup(block);
                    backup.Coding = Convert.ToHexString(block.Coding);
                    backup.Save(CodingBlock.Backup.NewPath(backup.Ecu, backup.Block));
                }
                App.ShowMessage("Backup saved", $"{blocks.Count} block{(blocks.Count == 1 ? "" : "s")} of {Ctx.PrimaryEcu.Qualifier} saved. Backups lists them, one at a time can be put back.");
            }
            catch (Exception ex)
            {
                App.ShowMessage("Could not save the backup", ex.Message);
            }
        }

        void LoadBackupList()
        {
            Backups.Clear();
            if (!Directory.Exists(CodingBlock.Backup.Folder))
            {
                return;
            }
            foreach (string path in Directory.EnumerateFiles(CodingBlock.Backup.Folder, "*.json"))
            {
                try
                {
                    Backups.Add(new SavedCoding { Path = path, Data = CodingBlock.Backup.Open(path) });
                }
                catch (Exception)
                {
                    // not one of ours
                }
            }
            Backups = Backups.Where(b => b.Data?.Ecu == Ctx.PrimaryEcu.Qualifier).OrderByDescending(b => b.Data.Time).ToList();
        }

        void DrawBackups()
        {
            ImGui.SetNextWindowSize(new Vector2(Widgets.S(640), Widgets.S(420)));
            if (!ImGui.BeginPopup("backups"))
            {
                return;
            }
            Widgets.Heading($"Saved coding of {Ctx.PrimaryEcu.Qualifier}");
            if (Backups.Count == 0)
            {
                Widgets.Dim("Nothing saved yet. The old coding is saved here before every change.");
            }
            if (Backups.Count > 0 && ImGui.BeginTable("list", 3, ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.ScrollY))
            {
                ImGui.TableSetupColumn("when", ImGuiTableColumnFlags.WidthFixed, Widgets.S(170));
                ImGui.TableSetupColumn("what", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("restore", ImGuiTableColumnFlags.WidthFixed, Widgets.S(110));
                foreach (var saved in Backups)
                {
                    ImGui.PushID(saved.Path);
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    ImGui.AlignTextToFramePadding();
                    ImGui.TextDisabled(saved.Data.Time);
                    ImGui.TableNextColumn();
                    var block = Blocks.FirstOrDefault(b => b.Domain.Qualifier == saved.Data.Block);
                    ImGui.AlignTextToFramePadding();
                    Widgets.Clipped(block is null ? saved.Data.Block : BlockName(block), ImGui.GetContentRegionAvail().X);
                    Widgets.Tooltip($"VIN {saved.Data.Vin ?? "unknown"}\n{saved.Data.Coding}");
                    ImGui.TableNextColumn();
                    string why = WhyNotRestorable(saved.Data, block);
                    if (Widgets.Button("Restore...", why is null, why))
                    {
                        AskRestore(saved, block);
                        ImGui.CloseCurrentPopup();
                    }
                    ImGui.PopID();
                }
                ImGui.EndTable();
            }
            ImGui.EndPopup();
        }

        string WhyNotRestorable(CodingBlock.Backup saved, CodingBlock block)
        {
            string vin = App.IsDemoCar ? "demo" : App.Vin;
            return block is null ? "This version has no such block"
                : !App.Connected || App.Busy ? "Connect to the car first"
                : block.WhyReadOnly != null ? block.WhyReadOnly
                : Ctx.PrimaryVariant is null || saved.Version != Ctx.PrimaryVariant.Qualifier ? "Saved from a different software version"
                : saved.Vin != null && vin != null && saved.Vin != vin ? $"Saved from another car ({saved.Vin})"
                : block.Coding is null ? "Read this block first, to see what would change"
                : saved.Coding == Convert.ToHexString(block.Coding) ? "The car already has this coding"
                : null;
        }

        void AskRestore(SavedCoding saved, CodingBlock block)
        {
            byte[] coding;
            try
            {
                coding = Convert.FromHexString(saved.Data.Coding);
            }
            catch (FormatException)
            {
                App.ShowMessage("This backup is damaged", "Its coding isn't readable, nothing was sent.");
                return;
            }
            if (coding.Length != block.Domain.DumpSize)
            {
                App.ShowMessage("This backup doesn't fit", $"It has {coding.Length} bytes, the block has {block.Domain.DumpSize}. Nothing was sent.");
                return;
            }
            var lines = new List<string>();
            foreach (var setting in block.Settings)
            {
                var f = setting.Fragment;
                bool inside = f.BitLength > 0 && f.ByteBitPos >= 0 && f.ByteBitPos + f.BitLength <= coding.Length * 8;
                var old = inside ? f.GetSubfragmentConfiguration(coding) : null;
                if (old != setting.Current)
                {
                    lines.Add($"{SettingName(f, out _)}: {(setting.Current is null ? "unlisted value" : OptionName(setting.Current, out _))}  ->  {(old is null ? "unlisted value" : OptionName(old, out _))}");
                }
            }
            if (lines.Count == 0)
            {
                lines.Add("Only bytes this CBF doesn't describe are different.");
            }
            AskWrite(block, coding, lines);
        }
    }
}
