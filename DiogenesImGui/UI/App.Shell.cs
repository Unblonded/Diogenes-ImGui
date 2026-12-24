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
    // Everything around the pages: connection bar, page list, message log, dialogs and the search box
    public partial class App
    {
        public Page CurrentPage = Page.QuickTest;

        // simple modal message box
        string MessageTitle = null;
        string MessageBody = null;
        bool OpenMessagePopup = false;

        // confirmation dialog
        string ConfirmTitle = null;
        string ConfirmBody = null;
        Action ConfirmAction = null;
        bool OpenConfirmPopup = false;
        string ConfirmYesLabel = "Yes, continue";
        bool ConfirmFinalStep = false;
        string ConfirmWord = null;      // has to be typed first, null when a click is enough
        string ConfirmTyped = "";

        bool PopupOpenDummy = true;
        float LogHeight = -1;
        int LastLogVersion = -1;
        int LastTraceVersion = -1;
        string ConsoleInput = "";
        bool? AppliedLightTheme = null;

        bool OpenPalettePopup = false;
        string PaletteText = "";
        int PaletteIndex = 0;

        class PaletteEntry
        {
            public string Icon, Title, Detail;
            public Action Run;
        }
        List<PaletteEntry> PaletteEntries = new List<PaletteEntry>();

        // ---------------------------------------------------------------- dialogs other code can open

        public void ShowMessage(string title, string body)
        {
            MainThreadQueue.Enqueue(() =>
            {
                MessageTitle = title;
                MessageBody = body;
                OpenMessagePopup = true;
            });
        }

        public void Confirm(string title, string body, Action onYes)
        {
            ConfirmTitle = title;
            ConfirmBody = body;
            ConfirmAction = onYes;
            ConfirmYesLabel = "Yes, continue";
            ConfirmFinalStep = false;
            ConfirmWord = null;
            OpenConfirmPopup = true;
        }

        // for anything that changes the car: asks once, then a second time with the buttons swapped
        // so a quick double-click can't get through both
        public void ConfirmDangerous(string title, string body, Action onYes)
        {
            Confirm(title, body, () => AskAgain(title, null, onYes));
        }

        // for what can ruin a control unit: the second question also wants a word typed
        public void ConfirmTypedWord(string title, string body, string word, Action onYes)
        {
            Confirm(title, body, () => AskAgain(title, word, onYes));
        }

        void AskAgain(string title, string word, Action onYes)
        {
            ConfirmTitle = "Are you absolutely sure?";
            ConfirmBody = $"{title}\n\nThis changes something in the car and may not be reversible. Check that the ignition is on, the battery is charged and you know what this does.";
            ConfirmAction = onYes;
            ConfirmYesLabel = "Yes, send it";
            ConfirmFinalStep = true;
            ConfirmWord = word;
            ConfirmTyped = "";
            OpenConfirmPopup = true;
        }

        // ---------------------------------------------------------------- frame

        public void Draw()
        {
            while (MainThreadQueue.TryDequeue(out var action))
            {
                action();
            }
            // disconnect pressed while live values were being read, close once that read is done
            if (PendingDisconnect && !busy)
            {
                PendingDisconnect = false;
                CloseConnection();
            }
            if (AfterDisconnect != null && !PendingDisconnect && !busy && Ctx.Connection is null)
            {
                var action = AfterDisconnect;
                AfterDisconnect = null;
                action();
            }
            if (WaitingJob != null && !busy)
            {
                var job = WaitingJob;
                WaitingJob = null;
                job();
            }
            MatchUnitsToCbfs();
            TickActivations();
            if (CurrentPage != Page.Live)
            {
                Vitals.TickWhileHidden();
            }
            if (AppliedLightTheme != Settings.LightTheme)
            {
                AppliedLightTheme = Settings.LightTheme;
                Theme.ApplyColors(Settings.LightTheme);
            }
            ImGui.GetIO().FontGlobalScale = Settings.FontSize / 18f / Fonts.RasterScale;

            var viewport = ImGui.GetMainViewport();
            ImGui.SetNextWindowPos(viewport.WorkPos);
            ImGui.SetNextWindowSize(viewport.WorkSize);
            var flags = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoResize |
                        ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoBringToFrontOnFocus | ImGuiWindowFlags.NoScrollWithMouse;
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
            ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, Vector2.Zero);
            ImGui.Begin("Diogenes", flags);
            ImGui.PopStyleVar(2);

            float sidebar = Widgets.S(216);
            BeginArea("topbar", new Vector2(0, ImGui.GetFrameHeight() + Widgets.S(24)), Theme.Panel, new Vector2(Widgets.S(16), Widgets.S(12)));
            DrawTopBar(sidebar);
            EndArea();
            DrawProgressLine();

            BeginArea("sidebar", new Vector2(sidebar, 0), Theme.Panel, new Vector2(Widgets.S(10), Widgets.S(10)));
            DrawSidebar();
            EndArea();
            ImGui.SameLine(0, 0);

            ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, Vector2.Zero);
            ImGui.BeginGroup();
            ImGui.PopStyleVar();
            float strip = ImGui.GetFrameHeight();
            if (LogHeight < 0)
            {
                LogHeight = Widgets.S(170);
            }
            float logHeight = Settings.ShowLog ? LogHeight : 0;
            BeginArea("page", new Vector2(0, ImGui.GetContentRegionAvail().Y - strip - logHeight), Theme.Bg, new Vector2(Widgets.S(24), Widgets.S(18)), ImGuiWindowFlags.None);
            DrawPage();
            EndArea();
            DrawLogStrip(strip, viewport.WorkSize.Y);
            if (Settings.ShowLog)
            {
                BeginArea("log", Vector2.Zero, Theme.Panel, new Vector2(Widgets.S(16), Widgets.S(8)));
                DrawLog();
                EndArea();
            }
            ImGui.EndGroup();
            ImGui.End();

            DrawRunning();
            DrawShortcuts();
            DrawPopups();
            DrawPalette();
        }

        // What is switched on right now, always on top so it can be stopped from anywhere. Floats over the page
        // instead of pushing it down, a button must not move away from under the mouse
        void DrawRunning()
        {
            var running = Running;
            if (running.Count == 0)
            {
                return;
            }
            if (ImGui.IsKeyPressed(ImGuiKey.Escape))
            {
                StopActivations();
                return;
            }
            var viewport = ImGui.GetMainViewport();
            float below = ImGui.GetFrameHeight() + (Settings.ShowLog ? LogHeight : 0) + Widgets.S(14);
            ImGui.SetNextWindowPos(viewport.WorkPos + new Vector2(Widgets.S(216) + (viewport.WorkSize.X - Widgets.S(216)) * 0.5f, viewport.WorkSize.Y - below), ImGuiCond.Always, new Vector2(0.5f, 1f));
            ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, Widgets.S(10));
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(Widgets.S(14), Widgets.S(10)));
            ImGui.PushStyleColor(ImGuiCol.WindowBg, Theme.CardHover);
            ImGui.PushStyleColor(ImGuiCol.Border, Theme.WithAlpha(Theme.Bad, 0.6f));
            ImGui.Begin("##running", ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoNav);
            foreach (var run in running)
            {
                ImGui.PushID(run.Id);
                Widgets.StatusDot(Theme.Bad, pulse: true, framed: true);
                ImGui.AlignTextToFramePadding();
                Widgets.Clipped($"{run.Label} {(run.Group is null ? "is running" : run.Values?.Count > 1 && run.Label.Contains(", ") ? "are on" : "is on")}", Widgets.S(330));
                ImGui.SameLine(Widgets.S(390));
                if (Widgets.PrimaryButton(ActivationsPage.StopLabel(run, Widgets.S(130)) + "###stop", Theme.Bad, new Vector2(Widgets.S(130), 0)))
                {
                    Stop(run);
                }
                ImGui.PopID();
            }
            ImGui.TextDisabled(running.Count > 1 ? "Esc stops all of them" : "Esc stops it too");
            ImGui.End();
            ImGui.PopStyleColor(2);
            ImGui.PopStyleVar(2);
        }

        // a borderless area with its own background and padding
        static void BeginArea(string id, Vector2 size, Vector4 background, Vector2 padding, ImGuiWindowFlags flags = ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse)
        {
            ImGui.PushStyleColor(ImGuiCol.ChildBg, background);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, padding);
            ImGui.PushStyleVar(ImGuiStyleVar.ChildRounding, 0);
            ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(0, 0));
            ImGui.BeginChild(id, size, ImGuiChildFlags.AlwaysUseWindowPadding, flags);
            ImGui.PopStyleVar(3);
            ImGui.PopStyleColor();
            ImGui.PushStyleColor(ImGuiCol.ChildBg, Theme.Card);
        }

        static void EndArea()
        {
            ImGui.PopStyleColor();
            ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, Vector2.Zero);
            ImGui.EndChild();
            ImGui.PopStyleVar();
        }

        void DrawPage()
        {
            // each page keeps its own scroll position
            ImGui.PushID((int)CurrentPage);
            switch (CurrentPage)
            {
                case Page.QuickTest: QuickTest.Draw(); break;
                case Page.Unit: Unit.Draw(); break;
                case Page.Live: Vitals.Draw(); break;
                case Page.Activations: Activations.Draw(); break;
                case Page.Service: Service.Draw(); break;
                case Page.Gearbox: Gearbox.Draw(); break;
                case Page.Faults: Faults.Draw(); break;
                case Page.Commands: DrawUnitPage("Commands", "Every command this control unit understands. Green ones only read.", Commands.Draw); break;
                case Page.AmgMenu: AmgMenu.Draw(); break;
                case Page.Coding: DrawUnitPage("Unit coding", "Which equipment and behavior the control unit is set up for.", Coding.Draw); break;
                case Page.Memory: DrawUnitPage("Memory", "Raw access to the control unit's memory. Most of them have to be unlocked first.", Memory.Draw); break;
                case Page.Flash: DrawUnitPage("Flash", "Replaces the control unit's software.", Flash.Draw); break;
                case Page.CodeLookup: DrawUnitPage("Fault code lookup", "Every fault code this CBF knows, whether the car has it or not.", FaultCodes.Draw); break;
                case Page.Settings: DrawSettings(); break;
            }
            ImGui.PopID();
        }

        // pages about one control unit share a header where it can be switched
        void DrawUnitPage(string title, string subtitle, Action draw)
        {
            Fonts.Push(Fonts.Title);
            ImGui.TextUnformatted(title);
            float height = ImGui.GetItemRectSize().Y;
            Fonts.Pop();
            ImGui.SameLine(0, Widgets.S(16));
            ImGui.SetCursorPosY(ImGui.GetCursorPosY() + (height - ImGui.GetFrameHeight()) * 0.5f);
            ImGui.SetNextItemWidth(Widgets.S(320));
            if (ImGui.BeginCombo("##unit", CbfLoaded ? EcuTitle(PrimarySlot) : "No control unit open"))
            {
                foreach (var slot in EcuSlots.ToList())
                {
                    if (ImGui.Selectable($"{EcuTitle(slot)}##{slot.Path}", slot.IsPrimary) && !slot.IsPrimary)
                    {
                        SwitchMain(slot.Path);
                    }
                    Widgets.Tooltip(EcuDescription(slot));
                }
                foreach (var unit in Units.Where(u => EcuSlots.All(s => s.RequestId != u.RequestId)).ToList())
                {
                    if (ImGui.Selectable($"{unit.Name}   ({unit.Cbf?.FileName ?? "no CBF"})##{unit.RequestId}"))
                    {
                        SwitchMain(BestDefinition(unit));
                    }
                }
                ImGui.Separator();
                if (ImGui.Selectable("Open a CBF file..."))
                {
                    OpenCbfDialog();
                }
                ImGui.EndCombo();
            }
            Widgets.Tooltip("The control unit this page works with");
            Widgets.Dim(subtitle);
            ImGui.Spacing();
            if (!CbfLoaded)
            {
                Widgets.EmptyState(Icons.Chip, "No control unit open", "Pick one above, or run the quick test to see what your car has.");
                return;
            }
            draw();
        }

        // ---------------------------------------------------------------- top bar

        void DrawTopBar(float sidebar)
        {
            ImGui.AlignTextToFramePadding();
            Fonts.Push(Fonts.Semibold);
            ImGui.PushStyleColor(ImGuiCol.Text, Theme.Accent);
            ImGui.TextUnformatted(Icons.Car);
            ImGui.PopStyleColor();
            ImGui.SameLine();
            ImGui.TextUnformatted("Diogenes");
            Fonts.Pop();

            ImGui.SameLine(sidebar + Widgets.S(8));
            int extras = Ctx.ExtraEcus.Count;
            string open = !CbfLoaded ? "No control unit open" : EcuTitle(PrimarySlot) + (extras > 0 ? $"  + {extras}" : "");
            // everything in the bar gives way when the window is narrow: first the adapter, then the texts
            float padding = ImGui.GetStyle().FramePadding.X * 2, spacing = ImGui.GetStyle().ItemSpacing.X;
            bool narrow = ImGui.GetContentRegionAvail().X < Widgets.S(860);
            string search = narrow ? Icons.Search : $"{Icons.Search}  Search";
            float searchWidth = ImGui.CalcTextSize(search).X + padding;
            float buttonWidth = Widgets.S(140);
            float unitsWidth = Math.Min(ImGui.CalcTextSize($"{Icons.Chip}  {open}  {Icons.ChevronDown}").X + padding, Widgets.S(narrow ? 200 : 330));
            float adapterWidth = Math.Clamp(ImGui.GetContentRegionAvail().X - unitsWidth - buttonWidth - searchWidth - spacing * 3 - Widgets.S(narrow ? 30 : 170), Widgets.S(90), Widgets.S(250));
            if (DrawUnitsButton(open, unitsWidth))
            {
                ImGui.OpenPopup("units");
            }
            Widgets.Tooltip("The control units you are working with");
            DrawUnitsPopup();

            ImGui.SameLine();
            ImGui.BeginDisabled(Connected || Busy);
            ImGui.SetNextItemWidth(adapterWidth);
            if (ImGui.BeginCombo("##device", Adapter?.Name ?? "Choose an adapter"))
            {
                for (int i = 0; i < Devices.Length; i++)
                {
                    if (ImGui.Selectable($"{Devices[i].Name}##{i}", i == SelectedDevice))
                    {
                        SelectDevice(i);
                    }
                }
                ImGui.Separator();
                if (ImGui.Selectable($"{Icons.Refresh}  Look again"))
                {
                    RefreshDevices();
                }
                if (!OperatingSystem.IsWindows() && ImGui.Selectable($"{Icons.Add}  Add a driver file..."))
                {
                    AddDriverFile();
                }
                ImGui.EndCombo();
            }
            ImGui.EndDisabled();
            Widgets.Tooltip(Connected ? "Disconnect to use another adapter" : "The cable between this computer and the car's OBD port, e.g. an OpenPort 2.0");

            ImGui.SameLine();
            var size = new Vector2(buttonWidth, 0);
            if (Connected)
            {
                if (Widgets.Button($"{Icons.Close}  Disconnect", !Busy && !PendingDisconnect, "Wait until this has finished", size))
                {
                    Disconnect();
                }
            }
            else if (Widgets.PrimaryButton($"{Icons.Plug}  Connect", Theme.Accent, size, !Busy))
            {
                Connect();
            }

            // status, cut to what fits before the search button
            ImGui.SameLine(0, Widgets.S(14));
            bool canStop = Busy && CancelSource != null && !CancelSource.IsCancellationRequested;
            float stopWidth = canStop ? ImGui.CalcTextSize("Stop").X + ImGui.GetStyle().FramePadding.X * 2 + Widgets.S(10) : 0;
            float room = ImGui.GetContentRegionAvail().X - searchWidth - stopWidth - ImGui.GetTextLineHeight() - Widgets.S(30);
            ImGui.AlignTextToFramePadding();
            if (room > Widgets.S(40))
            {
                Widgets.StatusDot(Busy ? Theme.Warn : Connected ? Theme.Good : Theme.Dim, pulse: Busy || Vitals.IsLive, framed: true);
                ImGui.AlignTextToFramePadding();
                Widgets.Clipped(StatusText(), room);
                ImGui.SameLine();
            }
            if (canStop)
            {
                if (ImGui.Button("Stop"))
                {
                    CancelSource.Cancel();
                }
                ImGui.SameLine();
            }
            ImGui.SetCursorPosX(ImGui.GetWindowWidth() - searchWidth - ImGui.GetStyle().WindowPadding.X);
            if (ImGui.Button(search))
            {
                OpenPalette();
            }
            Widgets.Tooltip(OperatingSystem.IsMacOS() ? "Find a page, action or command (Cmd+K)" : "Find a page, action or command (Ctrl+K)");
        }

        // icon, name cut to the width, arrow
        static bool DrawUnitsButton(string text, float width)
        {
            var pos = ImGui.GetCursorScreenPos();
            var padding = ImGui.GetStyle().FramePadding;
            bool clicked = ImGui.Button("##units", new Vector2(width, 0));
            var draw = ImGui.GetWindowDrawList();
            uint color = Theme.U32(Theme.Text);
            float arrow = ImGui.CalcTextSize(Icons.ChevronDown).X, icon = ImGui.CalcTextSize(Icons.Chip + "  ").X;
            draw.AddText(pos + padding, color, Icons.Chip);
            draw.AddText(new Vector2(pos.X + width - padding.X - arrow, pos.Y + padding.Y), color, Icons.ChevronDown);
            var min = pos + new Vector2(padding.X + icon, 0);
            draw.PushClipRect(min, new Vector2(pos.X + width - padding.X - arrow - Widgets.S(6), pos.Y + ImGui.GetFrameHeight()), true);
            draw.AddText(min + new Vector2(0, padding.Y), color, text);
            draw.PopClipRect();
            return clicked;
        }

        string StatusText()
        {
            if (Busy)
            {
                return ProgressText.Length > 0 && !busyQuiet ? ProgressText : $"{BusyLabel}...";
            }
            if (!Connected)
            {
                return "Not connected";
            }
            int missing = Ctx.ExtraEcus.Count(e => e.Error != null);
            return (IsDemoCar ? "Demo car connected" : "Connected") + (missing > 0 ? $", {missing} not answering" : "");
        }

        // thin line under the top bar that fills up while something runs
        void DrawProgressLine()
        {
            float height = Math.Max(1, Widgets.S(2));
            var pos = ImGui.GetCursorScreenPos();
            float width = ImGui.GetContentRegionAvail().X;
            var draw = ImGui.GetWindowDrawList();
            draw.AddRectFilled(pos, pos + new Vector2(width, height), Theme.U32(Theme.Border));
            if (Busy)
            {
                float progress = Progress;
                float from = 0, to = progress;
                if (progress < 0)
                {
                    // no idea how far along: a piece that moves across
                    from = (float)(ImGui.GetTime() * 0.6 % 1.3) - 0.3f;
                    to = from + 0.3f;
                }
                draw.AddRectFilled(pos + new Vector2(width * Math.Clamp(from, 0, 1), 0), pos + new Vector2(width * Math.Clamp(to, 0, 1), height), Theme.U32(Theme.Accent));
            }
            ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, Vector2.Zero);
            ImGui.Dummy(new Vector2(width, height));
            ImGui.PopStyleVar();
        }

        void DrawUnitsPopup()
        {
            ImGui.SetNextWindowSizeConstraints(new Vector2(Widgets.S(460), 0), new Vector2(Widgets.S(640), Widgets.S(640)));
            if (!ImGui.BeginPopup("units"))
            {
                return;
            }
            Widgets.Heading("Open now");
            foreach (var slot in EcuSlots.ToList())
            {
                ImGui.PushID(slot.Path);
                ImGui.AlignTextToFramePadding();
                Widgets.StatusDot(slot.Connected ? Theme.Good : slot.Error != null ? Theme.Bad : Theme.Dim);
                ImGui.TextUnformatted(EcuTitle(slot));
                Widgets.Tooltip($"{EcuDescription(slot)}\n{(slot.IsBuiltIn ? "Built in" : slot.Path)}" + (slot.Error != null ? $"\n\nCouldn't connect: {slot.Error}" : ""));
                if (slot.IsPrimary)
                {
                    ImGui.SameLine();
                    ImGui.TextDisabled("main");
                }
                else
                {
                    ImGui.SameLine();
                    if (ImGui.SmallButton("Make main"))
                    {
                        SwitchMain(slot.Path);
                        ImGui.CloseCurrentPopup();
                    }
                    Widgets.Tooltip("Commands, coding and memory work with the main control unit");
                    ImGui.SameLine();
                    if (ImGui.SmallButton(Icons.Close))
                    {
                        RemoveExtra(slot);
                    }
                    Widgets.Tooltip("Close");
                }
                ImGui.PopID();
            }
            ImGui.Separator();
            var others = Units.Where(u => EcuSlots.All(s => s.RequestId != u.RequestId)).ToList();
            if (ImGui.BeginMenu("Add one found in the car", others.Count > 0))
            {
                foreach (var unit in others)
                {
                    if (ImGui.MenuItem($"{unit.Name}##{unit.RequestId}", unit.Cbf?.FileName ?? "no CBF"))
                    {
                        AddExtra(BestDefinition(unit));
                    }
                }
                ImGui.EndMenu();
            }
            if (ImGui.MenuItem("Add another CBF file..."))
            {
                AddExtraDialog();
            }
            ImGui.Separator();
            if (ImGui.MenuItem("Open a CBF file as main...", OperatingSystem.IsMacOS() ? "Cmd+O" : "Ctrl+O"))
            {
                OpenCbfDialog();
            }
            if (ImGui.BeginMenu("Open recent", Settings.RecentCbfFiles.Count > 0))
            {
                foreach (string recent in Settings.RecentCbfFiles.ToList())
                {
                    if (ImGui.MenuItem($"{Path.GetFileName(recent)}##{recent}"))
                    {
                        OpenEcu(recent);
                    }
                    Widgets.Tooltip(recent);
                }
                ImGui.Separator();
                if (ImGui.MenuItem("Clear this list"))
                {
                    Settings.RecentCbfFiles.Clear();
                    Settings.Save();
                }
                ImGui.EndMenu();
            }
            if (ImGui.MenuItem("Engine and gearbox without any files"))
            {
                OpenWithoutFiles();
            }
            ImGui.EndPopup();
        }

        // Makes a control unit the main one, which the command, coding and memory pages work with.
        // One that was open before stays open next to it if it has readings for the live page
        public void SwitchMain(string path, Page? then = null)
        {
            var previous = PrimarySlot;
            if (previous?.Path == path)
            {
                CurrentPage = then ?? CurrentPage;
                return;
            }
            bool reconnect = Connected;
            // asked now, the slot is empty once something else is open
            bool keep = previous != null && (previous.IsBuiltIn || File.Exists(previous.Path)) && (Ctx.ExtraEcus.Any(x => x.Path == path) || previous.RequestId is 0x7E0 or 0x7E1);
            RunBackground("Switching control unit", CloseConnection, () =>
            {
                var extra = Ctx.ExtraEcus.FirstOrDefault(x => x.Path == path);
                if (extra != null)
                {
                    RemoveExtra(extra);
                }
                OpenEcu(path);
                if (keep)
                {
                    AddExtra(previous.Path);
                }
                if (then is Page page)
                {
                    CurrentPage = page;
                }
                if (reconnect)
                {
                    ConnectNow();
                }
            });
        }

        // ---------------------------------------------------------------- page list

        void DrawSidebar()
        {
            // settings stay at the bottom, the list above scrolls when the window is too low for it
            float row = ImGui.GetFrameHeight() + Widgets.S(2) + ImGui.GetStyle().ItemSpacing.Y;
            ImGui.PushStyleColor(ImGuiCol.ChildBg, Vector4.Zero);
            ImGui.BeginChild("pages", new Vector2(0, -row));
            DrawPageList();
            ImGui.EndChild();
            ImGui.PopStyleColor();
            Nav(Page.Settings, Icons.Tools, "Settings");
        }

        void DrawPageList()
        {
            NavGroup("Whole car");
            Nav(Page.QuickTest, Icons.CheckList, "Quick test");
            Nav(Page.Faults, Icons.Warning, "Faults", TotalFaults);
            Nav(Page.Live, Icons.Pulse, "Live data");
            Nav(Page.Activations, Icons.Play, "Activations");
            Nav(Page.Service, Icons.CheckCircle, "Service");
            Nav(Page.Gearbox, Icons.Cog, "7G-Tronic");
            ImGui.Dummy(new Vector2(0, Widgets.S(8)));
            NavGroup("Codings");
            if (AmgMenuApp.Supported)
            {
                Nav(Page.AmgMenu, Icons.Speedometer, "AMG menu");
            }
            Nav(Page.Coding, Icons.Tune, "Unit coding");
            ImGui.Dummy(new Vector2(0, Widgets.S(8)));
            NavGroup("One control unit");
            Nav(Page.Unit, Icons.Car, "Control unit");
            Nav(Page.Commands, Icons.Terminal, "Commands");
            Nav(Page.Memory, Icons.Chip, "Memory");
            if (Settings.AdvancedMode)
            {
                Nav(Page.Flash, Icons.Download, "Flash");
                Nav(Page.CodeLookup, Icons.Book, "Fault code lookup");
            }
        }

        static void NavGroup(string text)
        {
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + Widgets.S(8));
            ImGui.TextDisabled(text);
        }

        void Nav(Page page, string icon, string label, int badge = 0)
        {
            bool selected = CurrentPage == page;
            var pos = ImGui.GetCursorScreenPos();
            var size = new Vector2(ImGui.GetContentRegionAvail().X, ImGui.GetFrameHeight() + Widgets.S(2));
            if (ImGui.InvisibleButton(label, size))
            {
                CurrentPage = page;
            }
            bool hovered = ImGui.IsItemHovered();
            var draw = ImGui.GetWindowDrawList();
            if (selected || hovered)
            {
                draw.AddRectFilled(pos, pos + size, Theme.U32(Theme.WithAlpha(Theme.Accent, selected ? 0.16f : 0.07f)), ImGui.GetStyle().FrameRounding);
            }
            float textY = pos.Y + (size.Y - ImGui.GetTextLineHeight()) * 0.5f;
            draw.AddText(new Vector2(pos.X + Widgets.S(10), textY), Theme.U32(selected ? Theme.Accent : Theme.Dim), icon);
            if (selected)
            {
                Fonts.Push(Fonts.Semibold);
            }
            draw.AddText(new Vector2(pos.X + Widgets.S(40), textY), Theme.U32(Theme.Text), label);
            if (selected)
            {
                Fonts.Pop();
            }
            if (badge > 0)
            {
                string text = badge.ToString();
                var textSize = ImGui.CalcTextSize(text);
                float width = Math.Max(textSize.X + Widgets.S(12), textSize.Y);
                var min = new Vector2(pos.X + size.X - width - Widgets.S(8), textY);
                var color = Units.Any(u => u.HasActiveFault) ? Theme.Bad : Theme.Warn;
                draw.AddRectFilled(min, min + new Vector2(width, textSize.Y), Theme.U32(Theme.WithAlpha(color, 0.18f)), textSize.Y * 0.5f);
                draw.AddText(new Vector2(min.X + (width - textSize.X) * 0.5f, textY), Theme.U32(color), text);
            }
        }

        // ---------------------------------------------------------------- log

        // the last message, always visible. Click to open the whole log, drag to resize it
        void DrawLogStrip(float height, float windowHeight)
        {
            var pos = ImGui.GetCursorScreenPos();
            float width = ImGui.GetContentRegionAvail().X;
            ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, Vector2.Zero);
            ImGui.InvisibleButton("logstrip", new Vector2(width, height));
            ImGui.PopStyleVar();
            bool hovered = ImGui.IsItemHovered();
            if (Settings.ShowLog && hovered)
            {
                ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeNS);
            }
            if (ImGui.IsItemActive() && Settings.ShowLog)
            {
                LogHeight = Math.Clamp(LogHeight - ImGui.GetIO().MouseDelta.Y, Widgets.S(80), Math.Max(Widgets.S(80), windowHeight - Widgets.S(330)));
            }
            if (ImGui.IsItemDeactivated() && ImGui.GetMouseDragDelta(ImGuiMouseButton.Left, 0).Length() < Widgets.S(4))
            {
                Settings.ShowLog = !Settings.ShowLog;
                Settings.Save();
            }

            var draw = ImGui.GetWindowDrawList();
            draw.AddRectFilled(pos, pos + new Vector2(width, height), Theme.U32(hovered ? Theme.CardHover : Theme.Panel));
            draw.AddLine(pos, pos + new Vector2(width, 0), Theme.U32(Theme.Border));
            float textY = pos.Y + (height - ImGui.GetTextLineHeight()) * 0.5f;
            draw.AddText(new Vector2(pos.X + Widgets.S(16), textY), Theme.U32(Theme.Dim), $"{(Settings.ShowLog ? Icons.ChevronDown : Icons.ChevronRight)}  Messages");
            if (!Settings.ShowLog)
            {
                string last = Log.LastLine();
                draw.PushClipRect(pos, pos + new Vector2(width - Widgets.S(16), height), true);
                draw.AddText(new Vector2(pos.X + Widgets.S(140), textY), Theme.U32(Theme.Dim), GermanText.LooksGerman(last) ? Tr.Text(last) : last);
                draw.PopClipRect();
            }
        }

        void DrawLog()
        {
            if (!Settings.AdvancedMode)
            {
                DrawLogLines(Log, ref LastLogVersion, translate: true);
                return;
            }
            if (ImGui.BeginTabBar("logtabs"))
            {
                if (ImGui.BeginTabItem("Messages"))
                {
                    DrawLogLines(Log, ref LastLogVersion, translate: true);
                    ImGui.EndTabItem();
                }
                if (ImGui.BeginTabItem("Bus trace"))
                {
                    DrawLogLines(Trace, ref LastTraceVersion, translate: false);
                    ImGui.EndTabItem();
                }
                ImGui.EndTabBar();
            }
        }

        void DrawLogLines(LogBuffer buffer, ref int lastVersion, bool translate)
        {
            bool showConsole = Settings.AdvancedMode && buffer == Log;
            float footer = showConsole ? ImGui.GetFrameHeightWithSpacing() : 0;

            ImGui.PushStyleColor(ImGuiCol.ChildBg, Vector4.Zero);
            ImGui.BeginChild("lines", new Vector2(0, -footer), ImGuiChildFlags.None, ImGuiWindowFlags.HorizontalScrollbar);
            ImGui.PopStyleColor();
            Fonts.Push(Fonts.Mono);
            var lines = buffer.Snapshot();
            unsafe
            {
                var clipper = new ImGuiListClipperPtr(ImGuiNative.ImGuiListClipper_ImGuiListClipper());
                clipper.Begin(lines.Count);
                while (clipper.Step())
                {
                    for (int i = clipper.DisplayStart; i < clipper.DisplayEnd; i++)
                    {
                        string line = lines[i];
                        if (translate && Settings.TranslateToEnglish && GermanText.LooksGerman(line))
                        {
                            ImGui.TextUnformatted(Tr.Text(line));
                            Widgets.Tooltip($"Original: {line}");
                        }
                        else
                        {
                            ImGui.TextUnformatted(line);
                        }
                    }
                }
                clipper.End();
                clipper.Destroy();
            }
            if (buffer.Version != lastVersion)
            {
                lastVersion = buffer.Version;
                ImGui.SetScrollHereY(1.0f);
            }
            Fonts.Pop();
            if (ImGui.BeginPopupContextWindow("logmenu"))
            {
                if (ImGui.MenuItem($"{Icons.Copy}  Copy all"))
                {
                    ImGui.SetClipboardText(string.Join(Environment.NewLine, buffer.Snapshot()));
                }
                if (ImGui.MenuItem($"{Icons.Delete}  Clear"))
                {
                    buffer.Clear();
                }
                ImGui.EndPopup();
            }
            ImGui.EndChild();

            if (showConsole)
            {
                DrawConsole();
            }
        }

        void DrawConsole()
        {
            ImGui.SetNextItemWidth(-1);
            string hint = Connected ? $"Send raw bytes to {EcuTitle(PrimarySlot)}: type hex like 22 F1 90 and press Enter" : "Raw command console (connect first)";
            bool enterPressed = ImGui.InputTextWithHint("##console", hint, ref ConsoleInput, 512, ImGuiInputTextFlags.EnterReturnsTrue);
            if (!enterPressed || !Connected)
            {
                return;
            }
            string text = ConsoleInput;
            ConsoleInput = "";
            ImGui.SetKeyboardFocusHere(-1);
            if (!BitUtility.TryParseHex(text, out byte[] request))
            {
                Console.WriteLine($"Could not understand '{text}' as hex bytes");
                return;
            }
            void Send() => RunBackground("Sending", () =>
            {
                Console.WriteLine($"REQ: {BitUtility.BytesToHex(request, true)}");
                byte[] response = Ctx.Channel.Send(request, true);
                Console.WriteLine($"ECU: {BitUtility.BytesToHex(response, true)}");
            });
            if (IsReadOnlyRequest(request))
            {
                Send();
            }
            else
            {
                ConfirmDangerous($"Send {BitUtility.BytesToHex(request, true)}?", "This raw request is not a plain read. It may write, reset or reprogram the control unit.", Send);
            }
        }

        // ---------------------------------------------------------------- popups

        void DrawPopups()
        {
            ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, Widgets.S(10));
            ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 1);
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(Widgets.S(22), Widgets.S(20)));
            DrawMessage();
            DrawConfirm();
            ImGui.PopStyleVar(3);
        }

        void DrawMessage()
        {
            var center = ImGui.GetMainViewport().GetCenter();
            if (OpenMessagePopup)
            {
                ImGui.OpenPopup("##message");
                OpenMessagePopup = false;
            }
            // ImGui clears this every frame the popup is closed, and a false here closes the popup right as it opens
            PopupOpenDummy = true;
            ImGui.SetNextWindowSize(new Vector2(Widgets.S(520), 0));
            ImGui.SetNextWindowPos(center, ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));
            if (ImGui.BeginPopupModal("##message", ref PopupOpenDummy, ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoTitleBar))
            {
                Widgets.BigText(MessageTitle ?? "", 1.2f);
                ImGui.Spacing();
                // long lists get a scrollbar instead of growing past the window
                float textHeight = ImGui.CalcTextSize(MessageBody ?? "", false, ImGui.GetContentRegionAvail().X).Y;
                float limit = ImGui.GetMainViewport().WorkSize.Y * 0.6f;
                ImGui.PushStyleColor(ImGuiCol.ChildBg, Vector4.Zero);
                ImGui.BeginChild("text", new Vector2(0, Math.Min(textHeight + Widgets.S(4), limit)));
                ImGui.PopStyleColor();
                ImGui.TextWrapped(MessageBody ?? "");
                ImGui.EndChild();
                ImGui.Spacing();
                if (Widgets.PrimaryButton("OK", Theme.Accent, new Vector2(Widgets.S(120), 0)) || ImGui.IsKeyPressed(ImGuiKey.Enter) || ImGui.IsKeyPressed(ImGuiKey.Escape))
                {
                    ImGui.CloseCurrentPopup();
                }
                ImGui.EndPopup();
            }

        }

        void DrawConfirm()
        {
            var center = ImGui.GetMainViewport().GetCenter();
            if (OpenConfirmPopup)
            {
                ImGui.OpenPopup("##confirm");
                OpenConfirmPopup = false;
            }
            PopupOpenDummy = true;
            ImGui.SetNextWindowSize(new Vector2(Widgets.S(560), 0));
            ImGui.SetNextWindowPos(center, ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));
            if (!ImGui.BeginPopupModal("##confirm", ref PopupOpenDummy, ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoTitleBar))
            {
                return;
            }
            if (ConfirmFinalStep)
            {
                Widgets.Pill($"{Icons.Warning}  Step 2 of 2", Theme.Bad);
            }
            Widgets.BigText(ConfirmTitle ?? "", 1.2f);
            ImGui.Spacing();
            ImGui.TextWrapped(ConfirmBody ?? "");
            ImGui.Spacing();
            bool allowed = true;
            if (ConfirmWord != null)
            {
                ImGui.TextWrapped($"Type {ConfirmWord} to continue:");
                ImGui.SetNextItemWidth(Widgets.S(260));
                ImGui.InputText("##word", ref ConfirmTyped, 64);
                allowed = ConfirmTyped.Trim() == ConfirmWord;
                ImGui.Spacing();
            }

            bool yes, cancel;
            if (ConfirmFinalStep)
            {
                // cancel where "yes" was on the first dialog
                cancel = ImGui.Button("Cancel", new Vector2(Widgets.S(160), 0));
                ImGui.SameLine();
                yes = Widgets.PrimaryButton($"{ConfirmYesLabel}##yes", Theme.Bad, new Vector2(Widgets.S(200), 0), allowed);
            }
            else
            {
                yes = Widgets.ColoredButton(ConfirmYesLabel, Theme.Warn, new Vector2(Widgets.S(160), 0));
                ImGui.SameLine();
                cancel = ImGui.Button("Cancel", new Vector2(Widgets.S(120), 0));
            }
            if (yes)
            {
                ImGui.CloseCurrentPopup();
                var action = ConfirmAction;
                ConfirmAction = null;
                action?.Invoke();
            }
            else if (cancel || ImGui.IsKeyPressed(ImGuiKey.Escape))
            {
                ConfirmAction = null;
                ImGui.CloseCurrentPopup();
            }
            ImGui.EndPopup();
        }

        // ---------------------------------------------------------------- shortcuts and search box

        static bool Shortcut(ImGuiKey key) => ImGui.IsKeyChordPressed(ImGuiKey.ModCtrl | key) || ImGui.IsKeyChordPressed(ImGuiKey.ModSuper | key);

        void DrawShortcuts()
        {
            if (ImGui.IsPopupOpen("", ImGuiPopupFlags.AnyPopupId | ImGuiPopupFlags.AnyPopupLevel))
            {
                return;
            }
            if (Shortcut(ImGuiKey.O))
            {
                OpenCbfDialog();
            }
            if (Shortcut(ImGuiKey.K))
            {
                OpenPalette();
            }
        }

        public void OpenPalette()
        {
            PaletteText = "";
            PaletteIndex = 0;
            PaletteEntries = FindPaletteEntries("");
            OpenPalettePopup = true;
        }

        List<PaletteEntry> FindPaletteEntries(string text)
        {
            var all = new List<PaletteEntry>();
            void Add(string icon, string title, string detail, Action run) => all.Add(new PaletteEntry { Icon = icon, Title = title, Detail = detail, Run = run });
            void AddPage(Page page, string icon, string title, string detail) => Add(icon, title, detail, () => CurrentPage = page);

            AddPage(Page.QuickTest, Icons.CheckList, "Quick test", "Which control units the car has and what they report");
            AddPage(Page.Faults, Icons.Warning, "Faults", "Every stored fault with its meaning");
            AddPage(Page.Live, Icons.Pulse, "Live data", "Temperatures, speeds, voltages");
            AddPage(Page.Activations, Icons.Play, "Activations", "Open the trunk, lower the suspension, lights, horn, gauges");
            AddPage(Page.Service, Icons.CheckCircle, "Service", "Reset the service indicator, see the service history, teach in parts");
            AddPage(Page.Gearbox, Icons.Cog, "7G-Tronic", "Fluid temperature and level, gears, pressures, adaptation");
            if (AmgMenuApp.Supported)
            {
                AddPage(Page.AmgMenu, Icons.Speedometer, "AMG menu", "Pick the AMG display's config and open amg-menu");
            }
            AddPage(Page.Unit, Icons.Car, "Control unit", "Everything one control unit can do, on tabs");
            AddPage(Page.Commands, Icons.Terminal, "Commands", "Everything one control unit understands");
            AddPage(Page.Coding, Icons.Tune, "Unit coding", "Equipment and settings of one control unit");
            AddPage(Page.Memory, Icons.Chip, "Memory", "Raw memory of one control unit");
            AddPage(Page.Settings, Icons.Tools, "Settings", "Appearance, units, CBF folders, adapter");
            if (!Busy)
            {
                if (Connected)
                {
                    Add(Icons.Close, "Disconnect", "Let go of the car", Disconnect);
                }
                else
                {
                    Add(Icons.Plug, "Connect", Adapter?.Name ?? "Choose an adapter first", Connect);
                }
                Add(Icons.Play, "Start diagnosis", "Find the control units, read their faults and connect", StartDiagnosis);
                Add(Icons.Search, "Search for control units again", "After something was fitted or swapped", () => { CurrentPage = Page.QuickTest; RunQuickTest(true); });
                foreach (var action in Connected ? QuickActions.All.Where(a => UnitWith(a) != null) : Array.Empty<QuickAction>())
                {
                    Add(Icons.Play, action.Label, $"{(action.Teach ? "Service" : "Activation")}: {action.Section.ToLowerInvariant()}", () => { CurrentPage = action.Teach ? Page.Service : Page.Activations; Start(action); });
                }
                if (TotalFaults > 0)
                {
                    Add(Icons.Delete, "Erase all faults", $"{TotalFaults} stored", () => AskEraseFaults(Units.Where(u => u.FaultCount > 0).ToList()));
                }
            }
            if (Units.Any(u => u.Tested != null))
            {
                Add(Icons.Save, "Save a report", "The quick test as a web page", SaveReport);
            }
            Add(Icons.Open, "Open a CBF file", "One file per control unit", OpenCbfDialog);
            Add(Icons.Sun, Settings.LightTheme ? "Dark colors" : "Light colors", "Easier to read outdoors when light", () => { Settings.LightTheme = !Settings.LightTheme; Settings.Save(); });
            Add(Icons.Thermometer, Settings.UsUnits ? "Show °C, km/h and bar" : "Show °F, mph and psi", "Units of the readings", () => { Settings.UsUnits = !Settings.UsUnits; Settings.Save(); });
            Add(Icons.Code, Settings.AdvancedMode ? "Leave advanced mode" : "Advanced mode", "Raw bytes, console, flashing", () => { Settings.AdvancedMode = !Settings.AdvancedMode; Settings.Save(); });

            string[] terms = text.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var result = all.Where(e => terms.All(t => $"{e.Title} {e.Detail}".ToLowerInvariant().Contains(t))).ToList();
            if (terms.Length > 0 && CbfLoaded)
            {
                foreach (var (name, detail, show) in Commands.Find(terms, 40))
                {
                    result.Add(new PaletteEntry { Icon = Icons.Terminal, Title = name, Detail = detail, Run = () => { CurrentPage = Page.Commands; show(); } });
                }
            }
            return result;
        }

        void DrawPalette()
        {
            if (OpenPalettePopup)
            {
                ImGui.OpenPopup("##palette");
                OpenPalettePopup = false;
            }
            var viewport = ImGui.GetMainViewport();
            ImGui.SetNextWindowSize(new Vector2(Math.Min(Widgets.S(640), viewport.WorkSize.X * 0.8f), Math.Min(Widgets.S(440), viewport.WorkSize.Y * 0.7f)));
            ImGui.SetNextWindowPos(viewport.WorkPos + new Vector2(viewport.WorkSize.X * 0.5f, viewport.WorkSize.Y * 0.14f), ImGuiCond.Always, new Vector2(0.5f, 0));
            if (!ImGui.BeginPopup("##palette", ImGuiWindowFlags.NoMove))
            {
                return;
            }
            if (ImGui.IsWindowAppearing())
            {
                ImGui.SetKeyboardFocusHere();
            }
            ImGui.SetNextItemWidth(-1);
            if (ImGui.InputTextWithHint("##find", "Find a page, an action or a command", ref PaletteText, 128))
            {
                PaletteEntries = FindPaletteEntries(PaletteText);
                PaletteIndex = 0;
            }
            bool moved = false;
            if (ImGui.IsKeyPressed(ImGuiKey.DownArrow))
            {
                PaletteIndex++;
                moved = true;
            }
            if (ImGui.IsKeyPressed(ImGuiKey.UpArrow))
            {
                PaletteIndex--;
                moved = true;
            }
            PaletteIndex = Math.Clamp(PaletteIndex, 0, Math.Max(0, PaletteEntries.Count - 1));
            PaletteEntry chosen = ImGui.IsKeyPressed(ImGuiKey.Enter) || ImGui.IsKeyPressed(ImGuiKey.KeypadEnter) ? PaletteEntries.ElementAtOrDefault(PaletteIndex) : null;

            ImGui.PushStyleColor(ImGuiCol.ChildBg, Vector4.Zero);
            ImGui.BeginChild("found", Vector2.Zero, ImGuiChildFlags.None, ImGuiWindowFlags.NoNav);
            ImGui.PopStyleColor();
            for (int i = 0; i < PaletteEntries.Count; i++)
            {
                var entry = PaletteEntries[i];
                ImGui.PushID(i);
                if (ImGui.Selectable("##row", i == PaletteIndex, ImGuiSelectableFlags.AllowOverlap | ImGuiSelectableFlags.DontClosePopups))
                {
                    chosen = entry;
                }
                if (moved && i == PaletteIndex)
                {
                    ImGui.SetScrollHereY();
                }
                ImGui.SameLine(Widgets.S(8));
                ImGui.TextDisabled(entry.Icon);
                ImGui.SameLine(Widgets.S(40));
                ImGui.TextUnformatted(entry.Title);
                ImGui.SameLine();
                ImGui.TextDisabled(entry.Detail);
                ImGui.PopID();
            }
            if (PaletteEntries.Count == 0)
            {
                ImGui.TextDisabled("Nothing found. Commands are searched in the main control unit only.");
            }
            ImGui.EndChild();
            if (chosen != null || ImGui.IsKeyPressed(ImGuiKey.Escape))
            {
                ImGui.CloseCurrentPopup();
            }
            ImGui.EndPopup();
            // after the popup is gone, so the action can open a dialog of its own
            if (chosen != null)
            {
                OnMainThread(chosen.Run);
            }
        }
    }
}
