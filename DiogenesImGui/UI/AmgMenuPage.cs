using System;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using ImGuiNET;

namespace Diogenes.UI
{
    // Picks the config amg-menu starts with, frees the cable and opens it
    public class AmgMenuPage
    {
        static AppSettings Settings => AppSettings.Current;

        readonly App App;
        AmgMenuApp.State State;
        Task<AmgMenuApp.State> Looking;
        readonly Stopwatch SinceLook = new Stopwatch();
        bool Opening = false;

        public AmgMenuPage(App app)
        {
            App = app;
        }

        public void Draw()
        {
            Widgets.PageTitle("AMG menu", "The AMG display in the instrument cluster. Pick a config here, the amg-menu app writes it to the car.");
            Refresh();
            if (State is null)
            {
                Widgets.Dim("Looking for amg-menu...");
                return;
            }
            Widgets.AutoCard("app", DrawApp);
            Widgets.AutoCard("configs", DrawConfigs);
        }

        // the config, the log and whether it is open can change at any time, amg-menu writes them too
        void Refresh()
        {
            if (Looking?.IsCompleted == true)
            {
                if (Looking.IsCompletedSuccessfully)
                {
                    State = Looking.Result;
                }
                else
                {
                    Console.WriteLine($"Could not look for amg-menu: {Looking.Exception.GetBaseException().Message}");
                    State ??= new AmgMenuApp.State { Config = AmgMenuApp.Configs[0] };
                }
                Looking = null;
                SinceLook.Restart();
            }
            if (Looking is null && (State is null || SinceLook.ElapsedMilliseconds > 1500))
            {
                string chosen = Settings.AmgMenuApp;
                Looking = Task.Run(() => AmgMenuApp.Look(chosen));
            }
        }

        void DrawApp()
        {
            Widgets.Heading("Write it to the car");
            if (State.AppPath is null)
            {
                Widgets.Dim("The amg-menu app wasn't found on this Mac. Build it from github.com/Unblonded/amg-menu, or show where it is.");
                ImGui.Spacing();
                if (Widgets.PrimaryButton($"{Icons.Open}  Find amg-menu...", Theme.Accent))
                {
                    Choose();
                }
                return;
            }

            ImGui.TextDisabled("Config");
            ImGui.SameLine();
            ImGui.TextUnformatted(State.Config.Name);
            if (State.LastWrite is DateTime time)
            {
                ImGui.TextDisabled("Last written");
                ImGui.SameLine();
                ImGui.TextUnformatted($"{(State.LastWasOff ? "AMG menu off" : $"AMG menu on ({ShortCoding(State.LastCoding)})")}, {time:yyyy-MM-dd HH:mm}");
                Widgets.Help("From amg-menu's own log on this Mac, it isn't read from the car.");
            }
            ImGui.Spacing();
            if (Widgets.PrimaryButton($"{Icons.Play}  {(State.Running ? "Show amg-menu" : "Open amg-menu")}", Theme.Accent, default, !App.Busy && !Opening))
            {
                Open();
            }
            if (App.Busy)
            {
                Widgets.Tooltip("Wait until this has finished");
            }
            Widgets.SameLineFor("Another copy...     ");
            if (ImGui.Button($"{Icons.Open}  Another copy..."))
            {
                Choose();
            }
            Widgets.Tooltip(State.AppPath);
            ImGui.Spacing();
            Widgets.Dim(State.Running
                ? "amg-menu is open. Quit it before you connect here again, only one program at a time can use the cable."
                : $"Connect a battery charger first, amg-menu doesn't write while the voltage is too low.{(App.Connected ? " Diogenes disconnects from the car when it opens, only one program at a time can use the cable." : "")}");
        }

        static string ShortCoding(string coding)
        {
            var bytes = coding.Split(' ').ToList();
            while (bytes.Count > 1 && bytes[^1] == "FF")
            {
                bytes.RemoveAt(bytes.Count - 1);
            }
            return string.Join(" ", bytes);
        }

        void DrawConfigs()
        {
            Widgets.Heading("Configs");
            Widgets.Dim(State.Running
                ? "amg-menu reads the config when it starts. Quit it to pick another one here."
                : "Picking one only sets what amg-menu starts with. Nothing changes in the car until you press Check and Write there.");
            foreach (var group in AmgMenuApp.Configs.GroupBy(c => c.Group))
            {
                ImGui.Spacing();
                ImGui.TextDisabled(group.Key);
                foreach (var config in group)
                {
                    ImGui.BeginDisabled(State.Running);
                    if (Widgets.Radio($"{config.Name}##{config.Id}", config.Id == State.Config.Id) && config.Id != State.Config.Id)
                    {
                        Pick(config);
                    }
                    ImGui.EndDisabled();
                    if (config.Note != null)
                    {
                        ImGui.SameLine();
                        ImGui.TextDisabled(config.Note);
                    }
                }
            }
            ImGui.Spacing();
            Widgets.Dim("How many dials there are is up to the cluster itself, no config changes that.");
        }

        void Pick(AmgMenuApp.Config config)
        {
            try
            {
                AmgMenuApp.SaveConfig(config);
                State.Config = config;
                Looking = null;         // what is being read right now may still be the old one
                SinceLook.Restart();
            }
            catch (Exception ex)
            {
                App.ShowMessage("The config was not saved", ex.Message);
            }
        }

        void Choose()
        {
            string path = FileDialogs.OpenFile("Where is amg-menu?", "amg-menu|*.app");
            if (string.IsNullOrEmpty(path))
            {
                return;
            }
            path = path.TrimEnd('/');
            if (!AmgMenuApp.IsApp(path))
            {
                App.ShowMessage("That isn't amg-menu", $"{path} is a different program.");
                return;
            }
            Settings.AmgMenuApp = path;
            Settings.Save();
            State.AppPath = path;
        }

        void Open()
        {
            string path = State.AppPath;
            Opening = true;
            App.WhenDisconnected(() => Task.Run(() =>
            {
                string error = null;
                try
                {
                    AmgMenuApp.Open(path);
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                }
                App.OnMainThread(() =>
                {
                    Opening = false;
                    if (error != null)
                    {
                        App.ShowMessage("amg-menu didn't open", error);
                    }
                });
            }));
        }
    }
}
