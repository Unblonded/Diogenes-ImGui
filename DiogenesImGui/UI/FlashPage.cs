using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using CaesarConnection.ComParam;
using CaesarConnection.Protocol;
using CaesarConnection.Target;
using ImGuiNET;

namespace Diogenes.UI
{
    // Replaces Forms/FlashView: writes new software (CFF files) into a UDS control unit
    public class FlashPage
    {
        readonly App App;
        static DiogenesSharedContext Ctx => DiogenesSharedContext.Singleton;

        readonly List<FlashItem> Files = new List<FlashItem>();
        List<SoftwareBlock> Installed = new List<SoftwareBlock>();

        public FlashPage(App app)
        {
            App = app;
        }

        public void Draw()
        {
            Widgets.Colored(Theme.Bad, $"{Icons.Warning}  If this is interrupted, the control unit can stop working and the car may not start. Flashing is experimental here and untested on most control units.");
            ImGui.Spacing();

            Widgets.Heading("New software");
            if (ImGui.Button($"{Icons.Add}  Add CFF files..."))
            {
                AddFiles();
            }
            if (Files.Count > 0 && ImGui.BeginTable("files", 4, ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingStretchProp))
            {
                ImGui.TableSetupColumn("File", ImGuiTableColumnFlags.WidthStretch, 2);
                ImGui.TableSetupColumn("Meant for", ImGuiTableColumnFlags.WidthStretch, 1);
                ImGui.TableSetupColumn("Size", ImGuiTableColumnFlags.WidthStretch, 1);
                ImGui.TableSetupColumn("##remove", ImGuiTableColumnFlags.WidthFixed, Widgets.S(44));
                ImGui.TableHeadersRow();
                foreach (var item in Files.ToList())
                {
                    ImGui.PushID(item.GetHashCode());
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    ImGui.TextWrapped(item.Name);
                    ImGui.TableNextColumn();
                    Widgets.Colored(Fits(item) ? Theme.Good : Theme.Bad, Fits(item) ? item.AllowedECU : $"{item.AllowedECU}, not this one");
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted($"{item.Blocks} blocks, {item.Segments} segments");
                    ImGui.TableNextColumn();
                    if (ImGui.SmallButton(Icons.Close) && !App.Busy)
                    {
                        Files.Remove(item);
                    }
                    ImGui.PopID();
                }
                ImGui.EndTable();
            }

            ImGui.Spacing();
            Widgets.Heading("Installed now");
            if (Widgets.Button("Ask the control unit", App.Connected && !App.Busy, "Connect to the car first"))
            {
                App.RunBackground("Reading installed software", () =>
                {
                    var blocks = Ctx.Channel.GetSoftwareBlocks().ToList();
                    App.OnMainThread(() => Installed = blocks);
                });
            }
            if (Installed.Count > 0 && ImGui.BeginTable("installed", 4, ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingStretchProp))
            {
                ImGui.TableSetupColumn("Part number");
                ImGui.TableSetupColumn("Version");
                ImGui.TableSetupColumn("Valid");
                ImGui.TableSetupColumn("Flashed on");
                ImGui.TableHeadersRow();
                foreach (var block in Installed)
                {
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(block.PartNumber ?? "");
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(block.VersionString ?? "");
                    ImGui.TableNextColumn();
                    Widgets.Colored(block.Valid ? Theme.Good : Theme.Bad, block.Valid ? "yes" : "no");
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted($"20{block.FlashYear:D2}-{block.FlashMonth:D2}-{block.FlashDay:D2}");
                }
                ImGui.EndTable();
            }

            ImGui.Spacing();
            string why = WhyNot();
            if (Widgets.ColoredButton("Start flashing...", Theme.Bad, new Vector2(Widgets.S(200), 0), why is null))
            {
                Ask();
            }
            if (why != null)
            {
                ImGui.SameLine();
                ImGui.AlignTextToFramePadding();
                ImGui.TextDisabled(why);
            }
        }

        static bool Fits(FlashItem item) => item.AllowedECU == Ctx.PrimaryEcu?.Qualifier;

        string WhyNot()
        {
            return !App.Connected ? "Connect to the car first"
                : App.Busy ? "Wait until this has finished"
                : Ctx.Channel is KW2C3PE || !(Ctx.Channel is UDS) ? "Only works with newer (UDS) control units"
                : Ctx.PrimaryVariant is null ? "The control unit's version has to be known first"
                : Files.Count == 0 ? "Add at least one CFF file"
                : Files.Any(f => !Fits(f)) ? "Remove the files that are for another control unit"
                : null;
        }

        void AddFiles()
        {
            foreach (string file in FileDialogs.OpenFiles("Select CFF flash files", "CFF files (*.cff)|*.cff|All files (*.*)|*.*"))
            {
                try
                {
                    var container = new Caesar.CaesarFlashContainer(File.ReadAllBytes(file));
                    if (Files.Any(x => x.Container.ProvidedChecksum == container.ProvidedChecksum))
                    {
                        Console.WriteLine($"{Path.GetFileName(file)} is already in the list");
                        continue;
                    }
                    Files.Add(new FlashItem(container));
                }
                catch (Exception ex)
                {
                    App.ShowMessage("Could not add the file", $"{Path.GetFileName(file)}: {ex.Message}");
                }
            }
            Files.Sort((a, b) => a.Priority.CompareTo(b.Priority));
        }

        void Ask()
        {
            var items = Files.ToList();
            string ecu = Ctx.PrimaryEcu.Qualifier;
            App.ConfirmTypedWord($"Replace the software of {ecu}?",
                $"{string.Join("\n", items.Select(i => i.Name))}\n\nBefore you start:\n- Connect a battery charger, the ignition stays on the whole time\n- Plug this computer in and keep it from going to sleep\n- Back up the coding, some control units forget it\n- Have another tool at hand that can recover a failed flash",
                ecu, () => App.RunBackground("Flashing", () => Flash(items)));
        }

        // port of FlashView.Flash
        void Flash(List<FlashItem> items)
        {
            var channel = Ctx.Channel;
            // everything has to be there before the first byte is sent
            var jobs = items.OrderBy(x => x.Priority).Select(item => (item, service: Ctx.PrimaryVariant.DiagServices.FirstOrDefault(x => x?.Qualifier == item.Job)
                ?? throw new Exception($"The flash command {item.Job} is not in this CBF. Nothing was sent."))).ToList();
            if (!Ctx.StartUserInitiatedRequest())
            {
                throw new Exception("Another request is still running. Nothing was sent.");
            }
            int total = Math.Max(1, items.Sum(x => x.Segments));
            int completed = 0;
            App.CriticalJob = "Flashing";

            // speed up the transfer, the flash scripts don't do this themselves
            decimal before = channel.ComParameters.GetParameter(CP.StMinOverride);
            try
            {
                channel.ComParameters.SetParameter(CP.StMinOverride, 65535);
                channel.Channel.ReloadIsoTpTimings();
                foreach (var (item, service) in jobs)
                {
                    Console.WriteLine($"Running {service.Qualifier}");
                    var runner = new DiagServiceRunner(service);
                    runner.AttachFlashHost(item);
                    runner.FlashProgressChanged = () =>
                    {
                        var host = runner.FlashHost;
                        App.Progress = (float)(completed + host.SegmentsDownloaded) / total;
                        App.ProgressText = $"Flashing {(int)(App.Progress * 100)}%, leave everything on";
                    };
                    runner.DoDiagService();
                    if (runner.FlashHost.SegmentsTotal == 0 || runner.FlashHost.SegmentsDownloaded < runner.FlashHost.SegmentsTotal)
                    {
                        throw new Exception($"{item.Name} was not transferred completely. Leave the ignition on and try again, a control unit in this state usually still accepts new software.");
                    }
                    completed += runner.FlashHost.SegmentsTotal;
                }
                App.ShowMessage("Transfer finished", "All files were sent. Switch the ignition off for a minute, then run the quick test and check the software version. The Messages panel shows what the control unit answered.");
            }
            finally
            {
                channel.ComParameters.SetParameter(CP.StMinOverride, before);
                channel.Channel.ReloadIsoTpTimings();
                Ctx.EndUserInitiatedRequest();
                App.CriticalJob = null;
            }
        }
    }
}
