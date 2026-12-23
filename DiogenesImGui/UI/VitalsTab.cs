using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using Caesar;
using Diogenes.Translation;
using ImGuiNET;
using static Diogenes.VitalCatalog;

namespace Diogenes.UI
{
    // The live data page: the readings that matter for a quick health check (coolant, transmission
    // fluid, battery...) found automatically in the open control units and polled live, plus quick facts
    // (VIN, mileage, stored faults). Only read commands are ever sent from here.
    public class VitalsTab
    {
        // the graph is sampled from the smoothed value 10 times a second, so it scrolls evenly: 30 s on screen
        const int HistoryLength = 300;
        const double HistorySampleSeconds = 0.1;

        class Tile
        {
            public Vital Vital;             // null for values the user added
            public Source Source;
            public List<Source> Choices = new List<Source>();
            public HashSet<string> Unsupported = new HashSet<string>();
            public Reading Last;
            public DateTime Updated;

            public readonly float[] History = new float[HistoryLength];
            public int HistoryCount;
            public int HistoryHead;
            public double NextSample;
            public double? Min, Max;    // of the real readings, not the smoothed ones
            public double? Shown;       // eases toward the last reading every frame, in the CBF's unit

            public void Push(float value)
            {
                Min = Min is null ? value : Math.Min(Min.Value, value);
                Max = Max is null ? value : Math.Max(Max.Value, value);
            }

            public void Sample(float value)
            {
                History[HistoryHead] = value;
                HistoryHead = (HistoryHead + 1) % HistoryLength;
                HistoryCount = Math.Min(HistoryCount + 1, HistoryLength);
            }

            public void ResetHistory()
            {
                HistoryCount = 0;
                HistoryHead = 0;
                Min = Max = null;
                Shown = null;
            }

            // glides toward the newest reading so it arrives about when the next one is due
            public void Ease(double dt, double interval)
            {
                if (Last?.Number is not double target)
                {
                    Shown = null;
                    return;
                }
                if (Shown is not double current)
                {
                    Shown = target;
                    return;
                }
                Shown = current + (target - current) * (1 - Math.Exp(-dt * 4 / Math.Max(0.25, interval)));
            }
        }

        readonly App App;
        static DiogenesSharedContext Ctx => DiogenesSharedContext.Singleton;
        static AppSettings Settings => AppSettings.Current;

        List<Source> Sources = new List<Source>();
        List<Tile> Tiles = new List<Tile>();
        List<Tile> InfoTiles = new List<Tile>();
        List<Vital> Missing = new List<Vital>();
        List<Vital> Hidden = new List<Vital>();
        readonly Dictionary<DiagService, byte[]> RequestCache = new Dictionary<DiagService, byte[]>();

        bool Live = false;
        bool WasConnected = false;
        bool ReadInfoPending = false;
        bool ReadOncePending = false;
        DateTime NextPoll = DateTime.MinValue;
        DateTime LastPoll = DateTime.MinValue;
        int LastPollErrors = 0;

        // writes every reading to a file while it runs
        class Recording
        {
            public string Path;
            public StreamWriter Writer;
            public List<Tile> Tiles;
            public DateTime Started;
            public int Rows;
        }
        Recording Record = null;

        string AddSearch = "";
        bool LastUsUnits;

        public bool IsLive => Live && App.Connected;

        public VitalsTab(App app)
        {
            App = app;
            LastUsUnits = Settings.UsUnits;
        }

        // every ECU the dashboard reads from: the main CBF plus the extra ones
        List<EcuSlot> Slots = new List<EcuSlot>();

        public void NotifyCbfOrVariantChange()
        {
            Sources.Clear();
            Tiles.Clear();
            InfoTiles.Clear();
            Missing.Clear();
            Hidden.Clear();
            RequestCache.Clear();
            Slots = App.EcuSlots.ToList();
            // the cards are made anew, so their columns are gone
            StopRecording();
            if (Slots.Count == 0)
            {
                Live = false;
                return;
            }
            ReadInfoPending = App.Connected;

            foreach (var slot in Slots)
            {
                using (Tr.Use(slot.Container))
                {
                    Sources.AddRange(FindReadableValues(slot.Ecu, slot.Services, slot));
                }
            }

            // The engine's standard OBD-II readings, for what its CBF describes differently than this engine has it
            var standard = new List<Source>();
            foreach (var slot in Slots.Where(s => !s.IsBuiltIn && s.SupportedPids != null))
            {
                var obd = BuiltInEcus.Create(BuiltInEcus.Engine);
                using (Tr.Use(obd))
                {
                    var ecu = obd.CaesarECUs[0];
                    standard.AddRange(FindReadableValues(ecu, ecu.GlobalDiagServices.Where(s => BuiltInEcus.IsSupported(s, slot.SupportedPids)), slot));
                }
            }
            var fromCbfs = Sources.ToList();
            Sources.AddRange(standard);

            foreach (var vital in All)
            {
                // the CBF's best match is the most exact one, but its further ones are less certain than a standard reading
                var matches = Match(vital, fromCbfs);
                matches.InsertRange(Math.Min(1, matches.Count), Match(vital, standard));
                Source chosen = matches.FirstOrDefault();
                if (Settings.VitalSources.TryGetValue(vital.Id, out string key))
                {
                    if (key == "")
                    {
                        Hidden.Add(vital);
                        continue;
                    }
                    var picked = Sources.FirstOrDefault(s => s.Key == key);
                    if (picked != null)
                    {
                        chosen = picked;
                        if (!matches.Contains(picked))
                        {
                            matches.Insert(0, picked);
                        }
                    }
                }
                if (chosen is null)
                {
                    Missing.Add(vital);
                    continue;
                }
                (vital.Info ? InfoTiles : Tiles).Add(new Tile { Vital = vital, Source = chosen, Choices = matches });
            }

            foreach (string key in Settings.PinnedValues)
            {
                var source = Sources.FirstOrDefault(s => s.Key == key);
                if (source != null)
                {
                    Tiles.Add(new Tile { Source = source, Choices = new List<Source> { source } });
                }
            }
        }

        // ------------------------------------------------------------ polling

        // live updates pause while another page is open, unless they are being recorded
        public void TickWhileHidden()
        {
            if (Record != null)
            {
                Tick();
            }
        }

        void Tick()
        {
            bool connected = App.Connected;
            if (connected && !WasConnected)
            {
                // just connected: go live and grab the quick facts once
                Live = Tiles.Count > 0;
                ReadInfoPending = true;
            }
            else if (!connected && WasConnected)
            {
                Live = false;
            }
            WasConnected = connected;

            if (Settings.UsUnits != LastUsUnits)
            {
                LastUsUnits = Settings.UsUnits;
                foreach (var t in Tiles)
                {
                    t.ResetHistory();
                }
            }

            if (!connected || App.BusyAtAll)
            {
                return;
            }
            // button presses wait for the current live read to finish instead of being refused
            if (ReadInfoPending || ReadOncePending || (Live && DateTime.Now >= NextPoll))
            {
                Poll(ReadInfoPending || ReadOncePending);
            }
        }

        byte[] RequestFor(DiagService ds)
        {
            if (!RequestCache.TryGetValue(ds, out byte[] request))
            {
                var runner = new DiagServiceRunner(ds);
                runner.GenerateRequestBitArray();
                request = BitArrayExtension.ToBytes(runner.DiagBits);
                RequestCache[ds] = request;
            }
            return request;
        }

        void Poll(bool includeInfo)
        {
            ReadInfoPending = false;
            ReadOncePending = false;
            var tiles = includeInfo ? Tiles.Concat(InfoTiles).ToList() : Tiles.ToList();
            // one request per command per ECU, even when several cards show values from the same answer
            var requests = tiles.Select(t => (t.Source.Slot, t.Source.Service)).Distinct()
                .Select(x => (x.Slot, x.Service, request: RequestFor(x.Service))).Where(x => x.request.Length > 0).ToList();
            var responses = new Dictionary<(EcuSlot, DiagService), byte[]>();
            var errors = new Dictionary<(EcuSlot, DiagService), string>();

            App.RunBackground("Reading vitals", () =>
            {
                foreach (var (slot, ds, request) in requests)
                {
                    var channel = slot.Channel;
                    if (channel is null)
                    {
                        errors[(slot, ds)] = slot.Error ?? $"{slot.Name} is not connected";
                        continue;
                    }
                    try
                    {
                        responses[(slot, ds)] = channel.Send(request, true);
                    }
                    catch (Exception ex)
                    {
                        errors[(slot, ds)] = ex.Message;
                    }
                }
            }, () =>
            {
                LastPoll = DateTime.Now;
                NextPoll = LastPoll.AddSeconds(Math.Max(0.25f, Settings.VitalsInterval));
                LastPollErrors = 0;
                foreach (var tile in tiles)
                {
                    var key = (tile.Source.Slot, tile.Source.Service);
                    if (responses.TryGetValue(key, out byte[] response))
                    {
                        Apply(tile, Decode(tile.Source, response));
                    }
                    else if (errors.TryGetValue(key, out string error))
                    {
                        Apply(tile, new Reading { Error = error });
                    }
                }
                WriteRecording();
            }, quiet: true);
        }

        void Apply(Tile tile, Reading reading)
        {
            // the best guess isn't supported by this ECU version, quietly move on to the next candidate
            if (reading.Unsupported && tile.Vital != null)
            {
                tile.Unsupported.Add(tile.Source.Key);
                var next = tile.Choices.FirstOrDefault(c => !tile.Unsupported.Contains(c.Key));
                if (next != null)
                {
                    Console.WriteLine($"{tile.Vital.Label}: {tile.Source.Service.Qualifier} is not supported by this ECU, trying {next.Service.Qualifier}");
                    tile.Source = next;
                    tile.Last = null;
                    tile.ResetHistory();
                    // no need to wait for the next round
                    NextPoll = DateTime.MinValue;
                    ReadInfoPending |= tile.Vital.Info;
                    return;
                }
            }
            tile.Last = reading;
            tile.Updated = DateTime.Now;
            if (reading.Error != null)
            {
                LastPollErrors++;
                return;
            }
            if (reading.Number is double n)
            {
                var (shown, _) = ToDisplay(n, tile.Source.UnitText, Settings.UsUnits);
                tile.Push((float)shown);
            }
        }

        // ------------------------------------------------------------ recording and export

        // the readings on screen right now, for the test report
        public List<(string name, string value)> Snapshot()
        {
            return Tiles.Concat(InfoTiles).Where(t => t.Last != null && t.Last.Error is null && t.Vital?.Id != "vin")
                .Select(t => (TileName(t), $"{Display(t, out _, out _)} {(t.Last.Number is null ? "" : UnitLabel(t))}".Trim())).ToList();
        }

        void StartRecording()
        {
            string path = FileDialogs.SaveFile("Record the live readings to", "Spreadsheet (*.csv)|*.csv|All files (*.*)|*.*", $"Diogenes {DateTime.Now:yyyy-MM-dd HH.mm}.csv");
            if (path is null)
            {
                return;
            }
            var tiles = Tiles.ToList();
            StreamWriter writer = null;
            try
            {
                // the mark at the start makes Excel read it as UTF-8, otherwise it garbles the degree signs
                writer = new StreamWriter(path, false, new System.Text.UTF8Encoding(true));
                writer.WriteLine(string.Join(",", new[] { "Time", "Seconds" }.Concat(tiles.Select(t => TileName(t) + (UnitLabel(t).Length > 0 ? $" [{UnitLabel(t)}]" : ""))).Select(Quoted)));
            }
            catch (Exception ex)
            {
                writer?.Dispose();
                App.ShowMessage("Could not start recording", ex.Message);
                return;
            }
            Record = new Recording { Path = path, Writer = writer, Tiles = tiles, Started = DateTime.Now };
            Live = true;
            Console.WriteLine($"Recording to {path}");
        }

        static string Quoted(string text) => $"\"{(text ?? "").Replace("\"", "\"\"")}\"";

        void WriteRecording()
        {
            if (Record is null)
            {
                return;
            }
            var cells = new List<string> { DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"), (DateTime.Now - Record.Started).TotalSeconds.ToString("0.00", CultureInfo.InvariantCulture) };
            foreach (var tile in Record.Tiles)
            {
                cells.Add(tile.Last?.Number is double n ? ToDisplay(n, tile.Source.UnitText, Settings.UsUnits).value.ToString("0.###", CultureInfo.InvariantCulture)
                    : tile.Last?.Error is null && tile.Last?.Text != null ? Quoted(tile.Last.Text) : "");
            }
            try
            {
                Record.Writer.WriteLine(string.Join(",", cells));
                Record.Rows++;
            }
            catch (Exception ex)
            {
                App.ShowMessage("Recording stopped", ex.Message);
                StopRecording();
            }
        }

        public void StopRecording()
        {
            if (Record is null)
            {
                return;
            }
            var record = Record;
            Record = null;
            try
            {
                record.Writer.Dispose();
                Console.WriteLine($"Recorded {record.Rows} rows to {record.Path}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"The end of the recording could not be saved: {ex.Message}");
            }
        }

        // ------------------------------------------------------------ evaluation

        // number = the value to show (the smoothed one on the gauges), colors always come from the real reading
        static string Display(Tile tile, out Vector4 color, out string note, double? number = null)
        {
            color = Theme.Accent;
            note = null;
            var r = tile.Last;
            if (r is null)
            {
                color = Theme.Dim;
                return "--";
            }
            if (r.Error != null)
            {
                color = Theme.Dim;
                note = r.Error;
                return "--";
            }
            if (r.Number is double n)
            {
                Evaluate(tile, n, out color, out note);
                var (shown, _) = ToDisplay(number ?? n, tile.Source.UnitText, Settings.UsUnits);
                return FormatNumber(shown);
            }
            return string.IsNullOrWhiteSpace(r.Text) ? "--" : r.Text;
        }

        static string UnitLabel(Tile tile)
        {
            string unit = ToDisplay(0, tile.Source.UnitText, Settings.UsUnits).unit;
            return unit == "l" ? "L" : unit;
        }

        // limits are written in °C and V, the CBF's own units
        static void Evaluate(Tile tile, double raw, out Vector4 color, out string note)
        {
            color = Theme.Accent;
            note = null;
            var v = tile.Vital;
            if (v is null)
            {
                return;
            }
            var (n, unit) = ToDisplay(raw, tile.Source.UnitText, false);
            if (v.Unit == UnitKind.Temperature && !IsCelsius(unit))
            {
                return;
            }
            if (v.BadHigh is double bh && n >= bh) { color = Theme.Bad; note = "Too high"; return; }
            if (v.BadLow is double bl && n <= bl) { color = Theme.Bad; note = "Too low"; return; }
            if (v.WarnHigh is double wh && n >= wh) { color = Theme.Warn; note = "High"; return; }
            if (v.WarnLow is double wl && n <= wl) { color = Theme.Warn; note = "Low"; return; }
            if (v.ColdBelow is double cold && n < cold) { color = Theme.Accent; note = "Warming up"; return; }
            if (v.BadHigh != null || v.BadLow != null || v.WarnHigh != null || v.WarnLow != null)
            {
                color = Theme.Good;
                note = "OK";
            }
        }

        static bool IsCelsius(string unit)
        {
            string u = unit.Trim().ToLowerInvariant().Replace(" ", "");
            return u is "°c" or "gradc" or "degc" or "grad" or "c" or "";
        }

        static double? GaugeFraction(Tile tile)
        {
            var v = tile.Vital;
            if (v?.GaugeMin is not double lo || v.GaugeMax is not double hi || (tile.Shown ?? tile.Last?.Number) is not double raw || hi <= lo)
            {
                return null;
            }
            var (n, unit) = ToDisplay(raw, tile.Source.UnitText, false);
            if (v.Unit == UnitKind.Temperature && !IsCelsius(unit))
            {
                return null;
            }
            return Math.Clamp((n - lo) / (hi - lo), 0, 1);
        }

        string TileName(Tile tile)
        {
            if (tile.Vital != null)
            {
                return tile.Vital.Label;
            }
            var s = tile.Source;
            return s.OfficialName ?? (string.IsNullOrWhiteSpace(s.PresOriginal) ? s.Name : Tr.Text(s.PresOriginal, Tr.Kind.Title));
        }

        // ------------------------------------------------------------ settings changes

        void ChooseSource(Tile tile, Source source)
        {
            tile.Source = source;
            tile.Last = null;
            tile.ResetHistory();
            Settings.VitalSources[tile.Vital.Id] = source.Key;
            Settings.Save();
        }

        void Remove(Tile tile)
        {
            if (tile.Vital != null)
            {
                Settings.VitalSources[tile.Vital.Id] = "";
                Hidden.Add(tile.Vital);
            }
            else
            {
                Settings.PinnedValues.Remove(tile.Source.Key);
            }
            Settings.Save();
            Tiles.Remove(tile);
        }

        void Pin(Source source)
        {
            if (!Settings.PinnedValues.Contains(source.Key))
            {
                Settings.PinnedValues.Add(source.Key);
                Settings.Save();
                Tiles.Add(new Tile { Source = source, Choices = new List<Source> { source } });
            }
        }

        void Unhide(Vital vital)
        {
            Settings.VitalSources.Remove(vital.Id);
            Settings.Save();
            NotifyCbfOrVariantChange();
        }

        // ------------------------------------------------------------ drawing

        static string IconFor(Tile tile) => tile.Vital?.Id switch
        {
            "coolant" or "trans" or "oiltemp" or "intake" => Icons.Thermometer,
            "battery" => Icons.Battery,
            "rpm" => Icons.Speedometer,
            "speed" => Icons.Road,
            "gear" => Icons.Cog,
            "outside" => Icons.Sun,
            "oilpressure" or "oillevel" => Icons.Drop,
            "boost" => Icons.Pulse,
            "load" or "pedal" => Icons.Gauge,
            "fuel" => Icons.Flame,
            "vin" => Icons.Key,
            "odometer" => Icons.Road,
            _ => Icons.Chart,
        };

        // the green / yellow / red bands around a gauge, from the vital's limits
        static (float, float, Vector4)[] Zones(Vital v)
        {
            if (v?.GaugeMin is not double lo || v.GaugeMax is not double hi || hi <= lo)
            {
                return null;
            }
            if (v.WarnHigh is null && v.BadHigh is null && v.WarnLow is null && v.BadLow is null)
            {
                return null;
            }
            float F(double x) => (float)Math.Clamp((x - lo) / (hi - lo), 0, 1);
            var zones = new List<(float, float, Vector4)>();
            float okFrom = 0, okTo = 1;
            if (v.BadLow is double bl)
            {
                zones.Add((0, F(bl), Theme.Bad));
                okFrom = F(bl);
            }
            if (v.WarnLow is double wl)
            {
                zones.Add((okFrom, F(wl), Theme.Warn));
                okFrom = F(wl);
            }
            if (v.ColdBelow is double cold)
            {
                zones.Add((okFrom, F(cold), Theme.Accent));
                okFrom = F(cold);
            }
            if (v.BadHigh is double bh)
            {
                zones.Add((F(bh), 1, Theme.Bad));
                okTo = F(bh);
            }
            if (v.WarnHigh is double wh)
            {
                zones.Add((F(wh), okTo, Theme.Warn));
                okTo = F(wh);
            }
            zones.Add((okFrom, okTo, Theme.Good));
            return zones.ToArray();
        }

        // text centered on centerX with its top at y, in the given font
        static void Centered(ImFontPtr font, string text, Vector4 color, float centerX, float y)
        {
            Fonts.Push(font);
            var size = ImGui.CalcTextSize(text);
            ImGui.SetCursorScreenPos(new Vector2(centerX - size.X * 0.5f, y));
            ImGui.PushStyleColor(ImGuiCol.Text, color);
            ImGui.TextUnformatted(text);
            ImGui.PopStyleColor();
            Fonts.Pop();
        }

        static float FontHeight(ImFontPtr font)
        {
            Fonts.Push(font);
            float h = ImGui.GetTextLineHeight();
            Fonts.Pop();
            return h;
        }

        public void Draw()
        {
            Tick();
            DrawHeader();
            ImGui.Spacing();
            DrawQuickFacts();
            ImGui.Spacing();
            DrawTiles();
            ImGui.Spacing();
            DrawCoverage();
            ImGui.Spacing();
            DrawHidden();
        }

        void DrawHeader()
        {
            bool connected = App.Connected;

            Fonts.Push(Fonts.Title);
            ImGui.TextUnformatted("Live data");
            Fonts.Pop();
            ImGui.SameLine();
            ImGui.SetCursorPosY(ImGui.GetCursorPosY() + (FontHeight(Fonts.Title) - ImGui.GetTextLineHeight()) * 0.5f);
            DrawOverallStatus(ImGui.GetCursorPosY());

            // controls
            if (Live)
            {
                if (Widgets.ColoredButton($"{Icons.Stop}  Stop live", Theme.Bad, new Vector2(Widgets.S(150), 0)))
                {
                    Live = false;
                }
            }
            else
            {
                if (Widgets.PrimaryButton($"{Icons.Play}  Go live", Theme.Accent, new Vector2(Widgets.S(150), 0), connected && Tiles.Count > 0))
                {
                    Live = true;
                    NextPoll = DateTime.MinValue;
                }
                if (!connected)
                {
                    Widgets.Tooltip("Connect to the car first");
                }
            }
            ImGui.SameLine();
            if (Widgets.Button($"{Icons.Refresh}  Read once", connected && !Live && !ReadOncePending, Live ? "Already reading live" : "Connect to the car first"))
            {
                ReadOncePending = true;
            }
            ImGui.SameLine();
            ImGui.SetNextItemWidth(Widgets.S(170));
            float interval = Settings.VitalsInterval;
            if (ImGui.SliderFloat("##interval", ref interval, 0.25f, 5f, "every %.2f s"))
            {
                Settings.VitalsInterval = interval;
            }
            if (ImGui.IsItemDeactivatedAfterEdit())
            {
                Settings.Save();
            }
            Widgets.Tooltip("How often live values are read. Faster is smoother but keeps the bus busier.");
            Widgets.SameLineFor("Stop recording  00:00    ");
            if (Record != null)
            {
                if (Widgets.ColoredButton($"{Icons.Stop}  Stop recording  {(DateTime.Now - Record.Started):mm\\:ss}", Theme.Bad))
                {
                    string path = Record.Path;
                    int rows = Record.Rows;
                    StopRecording();
                    App.ShowMessage("Recording saved", $"{rows} rows in {path}\n\nIt opens in Excel, Numbers or any other spreadsheet.");
                }
            }
            else if (Widgets.Button($"{Icons.Record}  Record...", connected && Tiles.Count > 0 && !App.Busy, "Connect to the car first"))
            {
                StartRecording();
            }
            Widgets.Tooltip(Record is null ? "Writes every reading to a spreadsheet file, for example during a test drive" : "Keeps going while you are on other pages");

            Widgets.SameLineFor("Live  -  updated 0.0 s ago    ");
            if (IsLive)
            {
                Widgets.StatusDot(LastPollErrors > 0 ? Theme.Warn : Theme.Good, pulse: true, framed: true);
                ImGui.AlignTextToFramePadding();
                ImGui.TextDisabled(LastPoll == DateTime.MinValue ? "Live" : $"Live  -  updated {(DateTime.Now - LastPoll).TotalSeconds:0.0} s ago");
                Widgets.Tooltip("Live reading pauses while you are on another page, unless you are recording.");
            }
            else if (!connected)
            {
                ImGui.AlignTextToFramePadding();
                ImGui.TextDisabled("Not connected, showing what can be read");
            }
        }

        // y = where the labels go to be level with the title, SameLine alone would put them at the top of the line
        void DrawOverallStatus(float y)
        {
            if (App.IsDemoCar)
            {
                Widgets.Pill("Demo car, not real data", Theme.Accent2);
                ImGui.SameLine();
                ImGui.SetCursorPosY(y);
            }
            if (!App.Connected)
            {
                Widgets.Pill("Not connected", Theme.Dim);
                return;
            }
            int bad = 0, warn = 0, read = 0;
            foreach (var tile in Tiles)
            {
                if (tile.Last?.Number is double n)
                {
                    read++;
                    Evaluate(tile, n, out Vector4 color, out _);
                    if (color == Theme.Bad)
                    {
                        bad++;
                    }
                    else if (color == Theme.Warn)
                    {
                        warn++;
                    }
                }
            }
            if (bad > 0)
            {
                Widgets.Pill($"{Icons.Error}  {bad} reading{(bad == 1 ? "" : "s")} need attention", Theme.Bad);
            }
            else if (warn > 0)
            {
                Widgets.Pill($"{Icons.Warning}  {warn} reading{(warn == 1 ? "" : "s")} to watch", Theme.Warn);
            }
            else if (read == 0)
            {
                Widgets.Pill("Waiting for data", Theme.Accent);
            }
            else
            {
                Widgets.Pill($"{Icons.Check}  Readings look good", Theme.Good);
            }
        }

        void DrawQuickFacts()
        {
            float height = ImGui.GetTextLineHeightWithSpacing() * 1.2f + FontHeight(Fonts.DisplaySmall) + ImGui.GetStyle().WindowPadding.Y * 2 + Widgets.S(6);
            float badge = Widgets.S(46);
            if (!ImGui.BeginTable("facts", ImGui.GetContentRegionAvail().X > Widgets.S(860) ? 4 : 2, ImGuiTableFlags.SizingStretchSame))
            {
                return;
            }

            void Fact(string id, string icon, Vector4 color, string label, Action value, Action onClick = null)
            {
                ImGui.TableNextColumn();
                Widgets.BeginCard($"fact_{id}", new Vector2(0, height));
                ImGui.SetCursorPosY(ImGui.GetCursorPosY() + (height - ImGui.GetStyle().WindowPadding.Y * 2 - badge) * 0.5f - Widgets.S(2));
                Widgets.IconBadge(icon, color, badge);
                ImGui.SameLine();
                ImGui.BeginGroup();
                ImGui.TextDisabled(label);
                value();
                ImGui.EndGroup();
                if (onClick != null && ImGui.IsWindowHovered())
                {
                    ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
                    if (ImGui.IsMouseClicked(ImGuiMouseButton.Left))
                    {
                        onClick();
                    }
                }
                Widgets.EndCard(color);
            }

            Fact("ecu", Icons.Chip, Theme.Accent2, Slots.Count > 1 ? $"{Slots.Count} control units" : "Control unit", () =>
            {
                FactValue(Slots.Count > 1 ? $"{ShortName(Slots[0])} +{Slots.Count - 1}" : ShortName(Slots[0]));
                Widgets.Tooltip(string.Join("\n", Slots.Select(s => $"{App.EcuTitle(s)}{(s.IsPrimary ? " (main)" : "")}{(s.Error is null ? "" : $": {s.Error}")}")));
            });

            foreach (string id in new[] { "vin", "odometer" })
            {
                var vital = All.First(v => v.Id == id);
                var tile = InfoTiles.FirstOrDefault(t => t.Vital == vital);
                Fact(id, id == "vin" ? Icons.Key : Icons.Road, Theme.Accent, vital.Label, () =>
                {
                    if (id == "vin" && App.Vin != null && tile?.Last?.Text?.Length != 17)
                    {
                        // known from the quick test
                        FactValue(App.Vin);
                        return;
                    }
                    if (tile is null)
                    {
                        ImGui.TextDisabled("not available here");
                        return;
                    }
                    string value = Display(tile, out _, out string note);
                    string unit = tile.Last?.Number != null ? UnitLabel(tile) : "";
                    FactValue($"{value} {unit}".Trim());
                    if (ImGui.BeginPopupContextItem($"copy_{id}"))
                    {
                        if (ImGui.MenuItem($"{Icons.Copy}  Copy"))
                        {
                            ImGui.SetClipboardText(value);
                        }
                        ImGui.EndPopup();
                    }
                    Widgets.Tooltip(note ?? (tile.Last is null ? (App.Connected ? "Press Read once" : "Connect to read") : "Right-click to copy"));
                });
            }

            bool tested = App.Units.Any(u => u.Tested != null && u.Error is null);
            int faults = App.TotalFaults;
            int active = App.Units.Sum(u => u.Faults?.Count(f => f.Active) ?? 0);
            Vector4 faultColor = !tested ? Theme.Dim : faults == 0 ? Theme.Good : active > 0 ? Theme.Bad : Theme.Warn;
            Fact("faults", tested && faults == 0 ? Icons.CheckCircle : Icons.Warning, faultColor, "Stored faults", () =>
            {
                Fonts.Push(Fonts.DisplaySmall);
                ImGui.PushStyleColor(ImGuiCol.Text, !tested ? Theme.Text : faultColor);
                ImGui.TextUnformatted(!tested ? "--" : faults == 0 ? "None" : active > 0 ? $"{faults}, {active} active" : $"{faults}");
                ImGui.PopStyleColor();
                Fonts.Pop();
                Widgets.Tooltip(tested ? "From every control unit read so far, click to see them. The quick test reads all of them." : "Read when connecting");
            }, () => App.CurrentPage = Page.Faults);

            ImGui.EndTable();
        }

        // in the big digits when they fit on the card, a VIN often doesn't
        static void FactValue(string text)
        {
            float width = ImGui.GetContentRegionAvail().X;
            Fonts.Push(Fonts.DisplaySmall);
            bool fits = ImGui.CalcTextSize(text).X <= width;
            Fonts.Pop();
            Fonts.Push(fits ? Fonts.DisplaySmall : Fonts.Semibold);
            Widgets.Clipped(text, width);
            Fonts.Pop();
        }

        // fits on a small card, "Engine" instead of "Engine (built in, OBD-II)"
        static string ShortName(EcuSlot slot) => App.EcuTitle(slot).Split(" (")[0];

        void DrawTiles()
        {
            Widgets.SectionTitle(Icons.Pulse, "Live readings");
            Widgets.Help("Found automatically in the open control units. Use the ... button on a card to pick a different source value or hide it. Colors: green OK, yellow worth watching, red act now. Limits are general guidance, check your car's specifications.");

            float cardWidth = Widgets.S(300);
            int columns = Math.Max(1, (int)(ImGui.GetContentRegionAvail().X / cardWidth));
            float line = ImGui.GetTextLineHeightWithSpacing();
            float radius = Widgets.S(72);
            float cardHeight = line * 2.4f + radius * 2.15f + Widgets.S(44) + ImGui.GetStyle().WindowPadding.Y * 2;

            if (ImGui.BeginTable("tiles", columns, ImGuiTableFlags.SizingStretchSame))
            {
                for (int i = 0; i < Tiles.Count; i++)
                {
                    ImGui.TableNextColumn();
                    ImGui.PushID(i);
                    bool changed = DrawTile(Tiles[i], cardHeight, radius);
                    ImGui.PopID();
                    if (changed)
                    {
                        break;  // list changed
                    }
                }
                ImGui.TableNextColumn();
                DrawAddCard(cardHeight);
                ImGui.EndTable();
            }
            if (Tiles.Count == 0)
            {
                Widgets.Dim("None of the usual live readings were found here. Use \"Add a value\" to put any readable value on the dashboard.");
            }
        }

        // returns true when the tile list changed
        bool DrawTile(Tile tile, float height, float radius)
        {
            bool changed = false;
            tile.Ease(ImGui.GetIO().DeltaTime, Settings.VitalsInterval);
            if (tile.Shown is double shownNow && IsLive && ImGui.GetTime() >= tile.NextSample)
            {
                tile.NextSample = ImGui.GetTime() + HistorySampleSeconds;
                tile.Sample((float)ToDisplay(shownNow, tile.Source.UnitText, Settings.UsUnits).value);
            }
            string value = Display(tile, out Vector4 color, out string note, tile.Shown);
            bool hasNumber = tile.Last?.Number != null;
            bool error = tile.Last?.Error != null;

            Widgets.BeginCard("card", new Vector2(0, height));
            var style = ImGui.GetStyle();
            var winPos = ImGui.GetWindowPos();
            float width = ImGui.GetWindowWidth();
            float centerX = winPos.X + width * 0.5f;

            // title row
            string name = TileName(tile);
            ImGui.PushStyleColor(ImGuiCol.Text, tile.Last == null || error ? Theme.Dim : color);
            ImGui.TextUnformatted(IconFor(tile));
            ImGui.PopStyleColor();
            ImGui.SameLine();
            Fonts.Push(Fonts.Semibold);
            ImGui.TextUnformatted(name);
            Fonts.Pop();
            Widgets.Tooltip($"{tile.Source.Name}\n{tile.Source.Original}\nFrom {tile.Source.EcuName}: {tile.Source.Service.Qualifier}" + (tile.Vital?.Advice is null ? "" : $"\n\n{tile.Vital.Advice}"));

            float menuWidth = ImGui.CalcTextSize(Icons.More).X + style.FramePadding.X * 2;
            ImGui.SameLine(width - menuWidth - style.WindowPadding.X);
            ImGui.PushStyleColor(ImGuiCol.Button, Vector4.Zero);
            if (ImGui.SmallButton(Icons.More))
            {
                ImGui.OpenPopup("cardmenu");
            }
            ImGui.PopStyleColor();

            // gauge
            float top = ImGui.GetCursorScreenPos().Y + Widgets.S(4);
            var center = new Vector2(centerX, top + radius + Widgets.S(10));
            double? fraction = GaugeFraction(tile);
            bool drawArc = tile.Vital?.GaugeMin != null;
            if (drawArc)
            {
                Widgets.RadialGauge(center, radius, fraction, color, Zones(tile.Vital));
            }

            if (hasNumber || tile.Last == null || error)
            {
                float displayHeight = FontHeight(Fonts.Display);
                Centered(Fonts.Display, value, tile.Last == null || error ? Theme.Dim : (drawArc ? Theme.Text : color), centerX, center.Y - displayHeight * 0.62f);
                string unit = hasNumber ? UnitLabel(tile) : "";
                if (unit.Length > 0)
                {
                    Centered(ImGui.GetFont(), unit, Theme.Dim, centerX, center.Y + displayHeight * 0.38f);
                }
            }
            else
            {
                // text reading (gear, oil level switch...): short ones as big as numbers
                var font = value.Length <= 5 ? Fonts.Display : Fonts.DisplaySmall;
                float h = FontHeight(font);
                Fonts.Push(font);
                string shown = value;
                while (shown.Length > 4 && ImGui.CalcTextSize(shown).X > width - style.WindowPadding.X * 2)
                {
                    shown = shown.Substring(0, shown.Length - 2);
                }
                Fonts.Pop();
                Centered(font, shown == value ? value : shown + "...", Theme.Text, centerX, center.Y - h * 0.5f);
                if (shown != value)
                {
                    Widgets.Tooltip(value);
                }
            }

            // status pill in the open bottom of the gauge
            string pill = note;
            Vector4 pillColor = error ? Theme.Dim : color;
            if (pill is null && tile.Last == null)
            {
                pill = App.Connected ? (Live ? "reading..." : "press Go live") : "not connected";
                pillColor = Theme.Dim;
            }
            if (pill != null)
            {
                if (pill.Length > 28)
                {
                    pill = pill.Substring(0, 26) + "...";
                }
                var pillSize = ImGui.CalcTextSize(pill) + new Vector2(Widgets.S(16), Widgets.S(4));
                ImGui.SetCursorScreenPos(new Vector2(centerX - pillSize.X * 0.5f, center.Y + radius * 0.62f));
                Widgets.Pill(pill, pillColor);
                if (error)
                {
                    Widgets.Tooltip(tile.Last.Error);
                }
            }

            // history
            float sparkTop = center.Y + radius + Widgets.S(22);
            ImGui.SetCursorScreenPos(new Vector2(winPos.X + style.WindowPadding.X, sparkTop));
            var sparkColor = tile.Last == null || error ? Theme.Accent : color;
            // after "Reset min / max" the graph restarts before the next reading brings a new min and max
            if (tile.HistoryCount > 1 && tile.Min is double lowest && tile.Max is double highest)
            {
                float lo = (float)lowest, hi = (float)highest;
                float pad = Math.Max((hi - lo) * 0.15f, 0.5f);
                int offset = tile.HistoryCount < HistoryLength ? 0 : tile.HistoryHead;
                Widgets.Sparkline("##history", tile.History, tile.HistoryCount, offset, lo - pad, hi + pad, sparkColor, new Vector2(width - style.WindowPadding.X * 2, Widgets.S(34)));
                ImGui.TextDisabled($"min {FormatNumber(lowest)}   max {FormatNumber(highest)}");
                DrawEcuTag(tile, width);
            }
            else
            {
                // flat placeholder line so empty cards keep their shape
                var p = ImGui.GetCursorScreenPos();
                float w = width - style.WindowPadding.X * 2;
                ImGui.GetWindowDrawList().AddLine(p + new Vector2(0, Widgets.S(24)), p + new Vector2(w, Widgets.S(24)), Theme.U32(Theme.Track), Widgets.S(2));
                ImGui.Dummy(new Vector2(w, Widgets.S(34)));
                ImGui.TextDisabled(" ");
                DrawEcuTag(tile, width);
            }

            if (ImGui.BeginPopup("cardmenu"))
            {
                if (tile.Choices.Count > 1)
                {
                    ImGui.TextDisabled("Read this from:");
                    foreach (var choice in tile.Choices.Take(40))
                    {
                        string label = $"{choice.Name}" + (choice.UnitText.Length > 0 ? $"  [{choice.UnitText}]" : "") + $"   ({choice.EcuName}: {choice.Service.Qualifier})";
                        if (ImGui.Selectable(label, choice == tile.Source))
                        {
                            ChooseSource(tile, choice);
                        }
                        Widgets.Tooltip(choice.Original);
                    }
                    ImGui.Separator();
                }
                if (ImGui.MenuItem($"{Icons.Copy}  Copy value"))
                {
                    ImGui.SetClipboardText($"{name}: {value} {(hasNumber ? UnitLabel(tile) : "")}".Trim());
                }
                if (ImGui.MenuItem($"{Icons.Refresh}  Reset min / max"))
                {
                    tile.ResetHistory();
                }
                if (ImGui.MenuItem($"{Icons.Close}  " + (tile.Vital != null ? "Hide from dashboard" : "Remove from dashboard")))
                {
                    Remove(tile);
                    changed = true;
                }
                if (Settings.AdvancedMode)
                {
                    ImGui.Separator();
                    ImGui.TextDisabled($"{tile.Source.Service.Qualifier} / {tile.Source.Prep.Qualifier}, bit {tile.Source.Prep.BitPosition}, {tile.Source.Prep.SizeInBits} bits");
                    ImGui.TextDisabled($"Request: {BitUtility.BytesToHex(RequestFor(tile.Source.Service), true)}");
                }
                ImGui.EndPopup();
            }

            Widgets.EndCard(tile.Last == null || error ? Theme.Accent : color);
            return changed;
        }

        void DrawAddCard(float height)
        {
            ImGui.PushStyleColor(ImGuiCol.Border, Theme.WithAlpha(Theme.Accent, 0.25f));
            Widgets.BeginCard("addcard", new Vector2(0, height));
            ImGui.PopStyleColor();
            ImGui.PushStyleColor(ImGuiCol.ChildBg, Theme.Panel);
            var winPos = ImGui.GetWindowPos();
            var size = ImGui.GetWindowSize();
            float centerX = winPos.X + size.X * 0.5f;
            float centerY = winPos.Y + size.Y * 0.5f;

            ImGui.SetCursorScreenPos(winPos);
            bool clicked = ImGui.InvisibleButton("add", size);
            bool hovered = ImGui.IsItemHovered();
            var color = hovered ? Theme.Accent : Theme.Dim;
            float plusHeight = FontHeight(Fonts.Display);
            Centered(Fonts.Display, "+", color, centerX, centerY - plusHeight * 0.9f);
            Centered(Fonts.Semibold, "Add a value", hovered ? Theme.Text : Theme.Dim, centerX, centerY + Widgets.S(4));
            Centered(ImGui.GetFont(), $"{Sources.Count} readable values", Theme.Dim, centerX, centerY + Widgets.S(4) + ImGui.GetTextLineHeightWithSpacing() * 1.1f);
            if (clicked)
            {
                AddSearch = "";
                ImGui.OpenPopup("addvalue");
            }

            ImGui.SetNextWindowSize(new Vector2(Widgets.S(700), Widgets.S(520)));
            if (ImGui.BeginPopup("addvalue"))
            {
                Widgets.SectionTitle(Icons.Add, "Add a value to the dashboard");
                ImGui.SetNextItemWidth(-1);
                if (ImGui.IsWindowAppearing())
                {
                    ImGui.SetKeyboardFocusHere();
                }
                ImGui.InputTextWithHint("##addsearch", $"{Icons.Search}  Search, e.g. pressure, Drehzahl, lambda...", ref AddSearch, 128);
                string[] terms = Normalize(AddSearch).Split(' ', StringSplitOptions.RemoveEmptyEntries).Distinct().ToArray();
                var matches = Sources.Where(s => terms.All(t => s.SearchText.Contains(t))).Take(400).ToList();
                ImGui.BeginChild("addlist");
                for (int i = 0; i < matches.Count; i++)
                {
                    var s = matches[i];
                    string label = s.Name + (s.UnitText.Length > 0 ? $"  [{s.UnitText}]" : "");
                    if (Settings.ShowOriginalNames && Tr.IsTranslated(s.Original, s.Name))
                    {
                        label += $"   [{s.Original}]";
                    }
                    if (ImGui.Selectable($"{label}##add{i}"))
                    {
                        Pin(s);
                        ImGui.CloseCurrentPopup();
                    }
                    Widgets.Tooltip($"{s.Original}\n{s.Service.Qualifier}");
                }
                if (matches.Count == 0)
                {
                    ImGui.TextDisabled("Nothing matches.");
                }
                ImGui.EndChild();
                ImGui.EndPopup();
            }
            ImGui.PopStyleColor();
            Widgets.EndCard(Theme.Accent);
        }

        // small "from VGSNAG2" on the right of a card's footer, only when several ECUs are loaded
        void DrawEcuTag(Tile tile, float width)
        {
            if (Slots.Count < 2)
            {
                return;
            }
            string tag = tile.Source.Slot is null ? tile.Source.EcuName : ShortName(tile.Source.Slot);
            ImGui.SameLine(width - ImGui.CalcTextSize(tag).X - ImGui.GetStyle().WindowPadding.X);
            ImGui.TextDisabled(tag);
        }

        // ------------------------------------------------------------ what else could be shown

        void DrawCoverage()
        {
            var keyVitals = All.Where(v => !v.Info).ToList();
            var missing = Missing.Where(v => !v.Info).ToList();
            if (missing.Count == 0)
            {
                return;
            }
            // the user's CBFs that add something still missing, ones for control units in this car first
            var missingIds = new HashSet<string>(missing.Select(v => v.Id));
            var open = new HashSet<string>(Slots.Select(s => s.Name));
            var inCar = new HashSet<string>(App.Units.Where(u => u.Cbf != null).Select(u => u.Cbf.EcuName));
            var suggestions = CbfLibrary.Entries.Where(e => !open.Contains(e.EcuName) && e.Provides.Any(missingIds.Contains))
                .GroupBy(e => e.EcuName).Select(g => g.First())
                .OrderByDescending(e => inCar.Contains(e.EcuName)).ThenByDescending(e => e.Provides.Count(missingIds.Contains)).ToList();

            ImGui.PushStyleColor(ImGuiCol.ChildBg, Theme.Card);
            ImGui.BeginChild("coverage", Vector2.Zero, ImGuiChildFlags.Border | ImGuiChildFlags.AutoResizeY, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse);
            Widgets.Heading($"More readings  ({keyVitals.Count - missing.Count} of {keyVitals.Count} shown)");
            foreach (var s in suggestions.Take(6))
            {
                ImGui.PushID(s.Path);
                if (Widgets.ColoredButton($"{Icons.Add}  Add {s.EcuName}", Theme.Accent, new Vector2(Widgets.S(170), 0), !App.Busy))
                {
                    App.AddExtra(s.Path);
                }
                Widgets.Tooltip($"{s.EnglishDescription}\n{s.Path}");
                ImGui.SameLine();
                ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted(string.Join(", ", All.Where(v => s.Provides.Contains(v.Id) && missingIds.Contains(v.Id)).Select(v => v.Label)));
                if (inCar.Contains(s.EcuName))
                {
                    ImGui.SameLine();
                    ImGui.TextDisabled("in this car");
                }
                ImGui.PopID();
            }
            var covered = new HashSet<string>(suggestions.SelectMany(s => s.Provides));
            var rest = missing.Where(v => !covered.Contains(v.Id)).ToList();
            if (rest.Count > 0)
            {
                Widgets.Dim("Needs another control unit's CBF: " + string.Join("; ", rest.GroupBy(v => v.Home).OrderBy(g => g.Key).Select(g => $"{string.Join(", ", g.Select(v => v.Label))} ({HomeLabel(g.Key)})")));
                if (ImGui.Button($"{Icons.Add}  Add another CBF file..."))
                {
                    App.AddExtraDialog();
                }
            }
            if (CbfLibrary.Pending > 0)
            {
                Widgets.StatusDot(Theme.Accent, pulse: true);
                ImGui.TextDisabled($"Checking {CbfLibrary.Pending} more CBF files in your folders...");
            }
            ImGui.EndChild();
            ImGui.PopStyleColor();
        }

        void DrawHidden()
        {
            if (Hidden.Count > 0 && ImGui.CollapsingHeader($"{Icons.Close}  Hidden ({Hidden.Count})"))
            {
                foreach (var v in Hidden.ToList())
                {
                    ImGui.PushID(v.Id);
                    if (ImGui.SmallButton("Show"))
                    {
                        Unhide(v);
                    }
                    ImGui.SameLine();
                    ImGui.TextUnformatted(v.Label);
                    ImGui.PopID();
                }
            }
        }
    }
}
