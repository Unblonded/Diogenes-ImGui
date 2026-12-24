using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Caesar;
using CaesarConnection;
using CaesarConnection.VCI;
using Diogenes.Translation;

namespace Diogenes.UI
{
    public enum Page
    {
        QuickTest,
        Unit,
        Live,
        Activations,
        Service,
        Gearbox,
        Faults,
        Commands,
        AmgMenu,
        Coding,
        Memory,
        Flash,
        CodeLookup,
        Settings,
    }

    // Main window. This half holds the state: which control units are open, the connection and background work.
    // App.Shell.cs draws everything around the pages.
    public partial class App
    {
        static DiogenesSharedContext Ctx => DiogenesSharedContext.Singleton;
        static AppSettings Settings => AppSettings.Current;

        public readonly LogBuffer Log;
        public readonly LogBuffer Trace = new LogBuffer();

        readonly QuickTestPage QuickTest;
        readonly UnitPage Unit;
        readonly ActivationsPage Activations;
        readonly ServicePage Service;
        readonly AmgMenuPage AmgMenu;
        readonly VitalsTab Vitals;
        readonly GearboxPage Gearbox;
        readonly FaultsPage Faults;
        readonly CommandsTab Commands;
        readonly CodingPage Coding;
        readonly MemoryTab Memory;
        readonly FlashPage Flash;
        readonly FaultCodesTab FaultCodes;

        BaseDevice[] Devices = new BaseDevice[] { };
        int SelectedDevice = -1;
        List<string> Interfaces = new List<string>();
        int SelectedInterface = -1;
        public string LoadedCbfPath { get; private set; } = null;

        // the main control unit as an ECU slot (null when none is open), plus the extra ones read next to it
        public EcuSlot PrimarySlot { get; private set; } = null;
        public IEnumerable<EcuSlot> EcuSlots => PrimarySlot is null ? Ctx.ExtraEcus : new[] { PrimarySlot }.Concat(Ctx.ExtraEcus);

        // one background operation at a time (connecting, running a command, reading memory, flashing)
        volatile bool busy = false;
        volatile bool busyQuiet = false;   // routine background reads (live values) that shouldn't show or block buttons
        Action WaitingJob = null;          // started as soon as the live read that's in the way is done
        bool PendingDisconnect = false;
        Action AfterDisconnect = null;
        string BusyLabel = "";
        readonly ConcurrentQueue<Action> MainThreadQueue = new ConcurrentQueue<Action>();

        // of the running operation, when it reports any. Progress below 0 means it doesn't
        public volatile float Progress = -1;
        public volatile string ProgressText = "";
        public CancellationTokenSource CancelSource { get; private set; }

        // set while stopping halfway would do damage, keeps the window from closing
        public volatile string CriticalJob = null;

        public bool Busy => (busy && !busyQuiet) || WaitingJob != null;
        public bool BusyAtAll => busy || WaitingJob != null;       // for things that read in the background themselves
        public bool Connected => Ctx.Channel != null;
        public bool CbfLoaded => Ctx.PrimaryContainer != null;

        public BaseDevice Adapter => SelectedDevice >= 0 && SelectedDevice < Devices.Length ? Devices[SelectedDevice] : null;
        public bool IsDemoCar => Adapter is SimulatedDevice;

        // control units found in the car. The demo car's are kept apart so they never end up in the settings
        readonly List<ControlUnit> DemoUnits = new List<ControlUnit>();
        public List<ControlUnit> Units => IsDemoCar ? DemoUnits : Settings.Units;

        public App(LogBuffer log, StartOptions start)
        {
            Log = log;
            QuickTest = new QuickTestPage(this);
            Vitals = new VitalsTab(this);
            Gearbox = new GearboxPage(this);
            Faults = new FaultsPage(this);
            Commands = new CommandsTab(this);
            Coding = new CodingPage(this);
            Memory = new MemoryTab(this);
            Flash = new FlashPage(this);
            Unit = new UnitPage(this, Coding.Draw, Commands.Draw);
            Activations = new ActivationsPage(this);
            Service = new ServicePage(this);
            AmgMenu = new AmgMenuPage(this);
            FaultCodes = new FaultCodesTab(this);

            Console.WriteLine("Diogenes II (ImGui edition). Pick your adapter and press Start diagnosis, no CBF file needed.");
            RefreshDevices();

            if (start.DemoData)
            {
                LoadContainer(DemoData.Create(), "(demo data)");
            }
            else if (start.File != null)
            {
                OpenEcu(start.File);
            }
            else
            {
                OpenLast();
            }
            foreach (string path in Settings.ExtraCbfFiles.Where(p => !Ctx.ExtraEcus.Any(e => e.Path == p)).ToList())
            {
                AddExtra(path, save: false);
            }
            CbfLibrary.Refresh(OnMainThread);

            if (start.DemoCar)
            {
                SelectedDevice = Array.FindIndex(Devices, d => d is SimulatedDevice);
                Connect();
            }
        }

        public void Shutdown()
        {
            Vitals.StopRecording();
            CloseConnection();
            Settings.Save();
        }

        // false while something that must not be interrupted is running
        public bool MayClose()
        {
            if (CriticalJob is null)
            {
                return true;
            }
            ShowMessage($"{CriticalJob} is still running", "Closing now could leave the control unit without working software. Wait until it has finished.");
            return false;
        }

        // ---------------------------------------------------------------- background work

        public bool RunBackground(string label, Action work, Action onFinishedMainThread = null, bool quiet = false)
        {
            if (busy)
            {
                if (quiet)
                {
                    return false;
                }
                if (busyQuiet && WaitingJob is null)
                {
                    WaitingJob = () => RunBackground(label, work, onFinishedMainThread);
                    return true;
                }
                Console.WriteLine($"Please wait, '{BusyLabel}' is still running.");
                return false;
            }
            busy = true;
            busyQuiet = quiet;
            BusyLabel = label;
            Progress = -1;
            ProgressText = "";
            CancelSource = null;
            Task.Run(() =>
            {
                try
                {
                    work();
                }
                catch (OperationCanceledException)
                {
                    Console.WriteLine($"{label}: stopped");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"{label} failed: {ex.Message}");
                    ShowMessage($"{label} failed", ex.Message);
                }
                finally
                {
                    busy = false;
                    if (onFinishedMainThread != null)
                    {
                        MainThreadQueue.Enqueue(onFinishedMainThread);
                    }
                }
            });
            return true;
        }

        // call first thing inside a job that can be stopped, shows a Stop button until it ends
        public CancellationToken AllowCancel()
        {
            var source = new CancellationTokenSource();
            CancelSource = source;
            return source.Token;
        }

        public void OnMainThread(Action action)
        {
            MainThreadQueue.Enqueue(action);
        }

        // Runs a job that needs the adapter to itself, like the quick test. An open connection is closed for it
        // and opened again afterwards
        public void RunOnOwnConnection(string label, Action<Connection> work, Action onFinishedMainThread = null)
        {
            var device = Adapter;
            if (device is null)
            {
                ShowNoAdapter();
                return;
            }
            bool reconnect = Connected;
            RunBackground(label, () =>
            {
                CloseConnection();
                var connection = OpenAdapter(device);
                try
                {
                    connection.KeepBusOpen = true;
                    work(connection);
                }
                finally
                {
                    connection.KeepBusOpen = false;
                    connection.Dispose();
                }
            }, () =>
            {
                onFinishedMainThread?.Invoke();
                if (reconnect && !Connected && !busy)
                {
                    ConnectNow();
                }
            });
        }

        static Connection OpenAdapter(BaseDevice device)
        {
            try
            {
                return Connection.Create(device);
            }
            catch (Exception ex)
            {
                throw new Exception($"The adapter could not be opened: {ex.Message}\n\nCheck that it is plugged into this computer and that no other program is using it.");
            }
        }

        // services that only read (or keep the session alive) and are safe to send from the raw console
        static bool IsReadOnlyRequest(byte[] request)
        {
            return request.Length > 0 && request[0] is 0x22 or 0x21 or 0x1A or 0x19 or 0x18 or 0x17 or 0x23 or 0x3E;
        }

        // ---------------------------------------------------------------- opening control units

        public void OpenCbfDialog()
        {
            string path = FileDialogs.OpenFile("Select a CBF file (one file per control unit)", "CBF files (*.cbf)|*.cbf|All files (*.*)|*.*");
            if (path != null)
            {
                OpenEcu(path);
            }
        }

        // what was open last time, or the engine and gearbox without any file
        void OpenLast()
        {
            string last = Settings.LastPrimary;
            if (last is null)
            {
                OpenWithoutFiles();
            }
            else if (BuiltInEcus.IsBuiltIn(last) || File.Exists(last))
            {
                OpenEcu(last);
            }
            if (!CbfLoaded)
            {
                OpenEcu(BuiltInEcus.Engine);
            }
        }

        // engine and 7G-Tronic with the built-in definitions, no CBF files involved
        public void OpenWithoutFiles()
        {
            OpenEcu(BuiltInEcus.Engine);
            AddExtra(BuiltInEcus.Gearbox);
        }

        // path is a CBF file or one of the built-in definitions
        public void OpenEcu(string path)
        {
            if (Connected || busy)
            {
                RunBackground("Closing the connection", CloseConnection, () => OpenEcu(path));
                return;
            }
            bool builtIn = BuiltInEcus.IsBuiltIn(path);
            if (!builtIn && !File.Exists(path))
            {
                ShowMessage("File not found", $"{path} isn't there any more. It may have been moved, or is on a drive that isn't plugged in.");
                Settings.RemoveRecentFile(path);
                return;
            }
            // read it before letting go of the one that's open, so a bad file changes nothing
            CaesarContainer container;
            try
            {
                container = ReadContainer(path);
            }
            catch (Exception ex)
            {
                ShowMessage("Could not open file", $"{Path.GetFileName(path)} could not be read as a CBF file:\n{ex.Message}");
                return;
            }
            UnloadCbf();
            LoadContainer(container, path);
            if (!builtIn)
            {
                Settings.AddRecentFile(path);
            }
            Settings.LastPrimary = path;
            Settings.Save();
            if (!builtIn)
            {
                CbfLibrary.Refresh(OnMainThread);
            }
        }

        static CaesarContainer ReadContainer(string path)
        {
            if (BuiltInEcus.IsBuiltIn(path))
            {
                return BuiltInEcus.Create(path);
            }
            byte[] bytes = File.ReadAllBytes(path);
            if (!CaesarContainer.VerifyChecksum(bytes, out _))
            {
                throw new Exception("It failed its checksum test, so it is probably damaged or not a CBF file.");
            }
            var container = new CaesarContainer(bytes);
            if (container.CaesarECUs.Count == 0)
            {
                throw new Exception("It doesn't describe any control unit.");
            }
            return container;
        }

        void LoadContainer(CaesarContainer container, string path)
        {
            Ctx.PrimaryContainer = container;
            LoadedCbfPath = path;
            PrimarySlot = EcuSlot.ForPrimary(path);

            // the same control unit can't be both the main one and an extra
            foreach (var duplicate in Ctx.ExtraEcus.Where(x => SameUnit(x, PrimarySlot)).ToList())
            {
                RemoveExtra(duplicate);
            }
            Tr.SetContainer(Ctx.PrimaryContainer);
            RefreshInterfaces();

            var ecu = Ctx.PrimaryEcu;
            Console.WriteLine($"Opened {EcuTitle(PrimarySlot)}: {ecu.ECUVariants.Count} versions, {ecu.GlobalDiagServices.Count} commands");
            NotifyCbfOrVariantChange();
        }

        // two definitions of one control unit, e.g. the built-in engine and the engine's CBF
        static bool SameUnit(EcuSlot a, EcuSlot b) => a.Name == b.Name || (a.RequestId != 0 && a.RequestId == b.RequestId);

        // "Engine (MED177)" or "Engine (built in, OBD-II)"
        public static string EcuTitle(EcuSlot slot)
        {
            return slot.IsBuiltIn ? BuiltInEcus.DisplayName(slot.Path)
                : ControlUnit.NameOf(slot.Name) is string name ? $"{name} ({slot.Name})" : slot.Name;
        }

        public static string EcuDescription(EcuSlot slot)
        {
            using (Tr.Use(slot.Container))
            {
                // some CBFs put long technical notes in the description, only its first line is useful here
                return Tr.Ctf(slot.Ecu.EcuDescription_CTF, Tr.Kind.Sentence).Split('\n')[0].Trim();
            }
        }

        public void UnloadCbf()
        {
            CloseConnection();
            Ctx.PreConnectParameters.Clear();
            Ctx.PrimaryContainer = null;
            LoadedCbfPath = null;
            PrimarySlot = null;
            Tr.SetContainer(null);
            RefreshInterfaces();
            NotifyCbfOrVariantChange();
        }

        // opens another control unit next to the main one, so both can be read at once
        public void AddExtra(string path, bool save = true)
        {
            if (!BuiltInEcus.IsBuiltIn(path) && !File.Exists(path))
            {
                Console.WriteLine($"Extra CBF file could not be found at {path}");
                Settings.ExtraCbfFiles.Remove(path);
                Settings.Save();
                return;
            }
            EcuSlot slot;
            try
            {
                slot = EcuSlot.Load(path);
            }
            catch (Exception ex)
            {
                ShowMessage("Could not open file", $"{Path.GetFileName(path)} could not be read as a CBF file:\n{ex.Message}");
                return;
            }
            var same = EcuSlots.FirstOrDefault(x => SameUnit(x, slot));
            if (same != null)
            {
                Console.WriteLine($"{EcuTitle(slot)} is already open as {EcuTitle(same)}");
                return;
            }
            Ctx.ExtraEcus.Add(slot);
            if (save && !Settings.ExtraCbfFiles.Contains(path))
            {
                Settings.ExtraCbfFiles.Add(path);
                Settings.Save();
            }
            Console.WriteLine($"Added {EcuTitle(slot)}");
            NotifyCbfOrVariantChange();
            if (Connected)
            {
                RunBackground($"Connecting to {EcuTitle(slot)}", () => ConnectExtra(slot), NotifyCbfOrVariantChange);
            }
        }

        public void RemoveExtra(EcuSlot slot)
        {
            Ctx.ExtraEcus.Remove(slot);
            Settings.ExtraCbfFiles.Remove(slot.Path);
            Settings.Save();
            if (slot.Connected && !RunBackground($"Disconnecting {EcuTitle(slot)}", slot.Disconnect))
            {
                // something else is using the connection, the slot is closed with the connection instead
                Console.WriteLine($"{EcuTitle(slot)} will be disconnected with the rest");
            }
            NotifyCbfOrVariantChange();
        }

        public void AddExtraDialog()
        {
            string path = FileDialogs.OpenFile("Add another control unit's CBF file", "CBF files (*.cbf)|*.cbf|All files (*.*)|*.*");
            if (path != null)
            {
                AddExtra(path);
            }
        }

        // the entry for an open control unit in the list of units found in the car
        public ControlUnit UnitFor(EcuSlot slot)
        {
            var unit = Units.FirstOrDefault(u => u.RequestId == slot.RequestId);
            if (unit is null)
            {
                unit = new ControlUnit { RequestId = slot.RequestId, ResponseId = slot.ResponseId, Kwp = slot.Kwp };
                Units.Add(unit);
                Units.Sort((a, b) => a.RequestId.CompareTo(b.RequestId));
            }
            return unit;
        }

        // the best definition there is for a control unit: the user's CBF, a built-in one, or a plain one
        public string BestDefinition(ControlUnit unit)
        {
            var cbf = CbfLibrary.Find(unit);
            if (cbf != null)
            {
                return cbf.Path;
            }
            return unit.RequestId == 0x7E0 && !unit.Kwp ? BuiltInEcus.Engine
                : unit.RequestId == 0x7E1 && unit.Kwp ? BuiltInEcus.Gearbox
                : BuiltInEcus.Generic(unit.RequestId, unit.ResponseId, unit.Kwp);
        }

        // ---------------------------------------------------------------- adapter and connection

        void RefreshDevices()
        {
            var found = new List<BaseDevice>();
            try
            {
                CaesarConnection.VCI.J2534Device.ExtraDriverPaths = Settings.J2534DriverFiles.ToList();
                found.AddRange(Connection.GetDevices());
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Could not list adapters: {ex.Message}");
            }
            found.Add(new SimulatedDevice());
            Devices = found.ToArray();
            SelectedDevice = Array.FindIndex(Devices, d => d.GetPersistentHash() == Settings.LastSelectedDevice);
            // never fall back to the demo car, it could be mistaken for the real one
            if (SelectedDevice < 0 && Devices.Length > 1)
            {
                SelectedDevice = 0;
            }
        }

        void SelectDevice(int index)
        {
            SelectedDevice = index;
            SeenUnitCount = -1;     // the demo car has a list of its own
            Settings.LastSelectedDevice = Devices[index].GetPersistentHash();
            Settings.Save();
        }

        // macOS and Linux have no registry of J2534 drivers, so a driver library can be picked by hand
        void AddDriverFile()
        {
            string path = FileDialogs.OpenFile("Select a J2534 driver library (.dylib or .so)", "Driver libraries (*.dylib;*.so)|*.dylib;*.so|All files (*.*)|*.*");
            if (path == null)
            {
                return;
            }
            if (!Settings.J2534DriverFiles.Contains(path))
            {
                Settings.J2534DriverFiles.Add(path);
            }
            RefreshDevices();
            int added = Array.FindIndex(Devices, d => d.Parameter == path);
            if (added >= 0)
            {
                SelectedDevice = added;
                Settings.LastSelectedDevice = Devices[added].GetPersistentHash();
            }
            Settings.Save();
        }

        void RefreshInterfaces()
        {
            Interfaces.Clear();
            SelectedInterface = -1;
            if (!CbfLoaded)
            {
                return;
            }
            Interfaces.AddRange(Ctx.PrimaryEcu.ECUInterfaceSubtypes.Select(x => x.Qualifier));
            if (Interfaces.Count > 0)
            {
                SelectInterface(Math.Max(0, Interfaces.IndexOf(EcuSlot.BestInterface(Ctx.PrimaryEcu).Qualifier)));
            }
        }

        void SelectInterface(int index)
        {
            SelectedInterface = index;
            Ctx.PreConnectParameters.Clear();
            var iface = Ctx.PrimaryEcu.ECUInterfaceSubtypes.FirstOrDefault(x => x.Qualifier == Interfaces[index]);
            if (iface is null)
            {
                return;
            }
            var comParams = iface.CommunicationParameters.ToDictionary(t => t.ParamName, t => t.ComParamValue);

            // some ECUs need hand-tuned parameters, these override the CBF values
            foreach (var quirk in ComParamQuirks.GetQuirksForTarget(Ctx.PrimaryEcu.Qualifier, iface.Qualifier))
            {
                comParams[quirk.Key] = quirk.Value;
            }
            foreach (var kv in comParams)
            {
                Ctx.PreConnectParameters.Add(new DiogenesSharedContext.RawComParam { Name = kv.Key, Value = kv.Value });
            }
        }

        void ShowNoAdapter()
        {
            ShowMessage("No adapter selected", "Pick your J2534 adapter at the top. If it isn't listed, install its driver and choose \"Look again\"." +
                (OperatingSystem.IsMacOS() ? "\n\nFor an OpenPort 2.0 the driver is installed with:\nbrew install bisak/tap/openport-j2534" : ""));
        }

        public void Connect()
        {
            if (Adapter is null)
            {
                ShowNoAdapter();
                return;
            }
            if (!CbfLoaded)
            {
                OpenWithoutFiles();
            }
            // with a matching CBF of the user's own there is more to see than with the built-in definitions
            if (Settings.UseMatchingCbf && EcuSlots.Any(s => s.IsBuiltIn) && CbfLibrary.Entries.Count > 0)
            {
                UseMatchingCbfs(ConnectNow);
                return;
            }
            ConnectNow();
        }

        // asks the control units opened without a CBF for their version, and opens the user's CBF for exactly that version instead
        void UseMatchingCbfs(Action then)
        {
            var slots = EcuSlots.Where(s => s.IsBuiltIn).ToList();
            var units = slots.Select(s => new ControlUnit { RequestId = s.RequestId, ResponseId = s.ResponseId, Kwp = s.Kwp }).ToList();
            bool worked = false;
            RunOnOwnConnection("Identifying control units", connection =>
            {
                foreach (var unit in units)
                {
                    VehicleScan.ReadVersion(connection, unit, Trace);
                }
                worked = true;
            }, () =>
            {
                if (!worked)
                {
                    return;     // the reason is on screen already
                }
                SwapToCbfs(units);
                then();
            });
        }

        // the user's CBFs in place of the built-in definitions, for the control units whose exact version they know
        void SwapToCbfs(List<ControlUnit> units)
        {
            foreach (var slot in EcuSlots.Where(s => s.IsBuiltIn).ToList())
            {
                var unit = units.FirstOrDefault(u => u.RequestId == slot.RequestId && u.VariantId >= 0);
                var cbf = unit is null ? null : CbfLibrary.Find(unit);
                if (cbf is null || !CbfLibrary.KnowsVersion(cbf, unit))
                {
                    continue;
                }
                Console.WriteLine($"{EcuTitle(slot)}: using your {cbf.FileName}, it knows this version ({unit.VariantId:X4})");
                if (slot.IsPrimary)
                {
                    OpenEcu(cbf.Path);
                }
                else
                {
                    RemoveExtra(slot);
                    AddExtra(cbf.Path);
                }
            }
        }

        void ConnectNow()
        {
            var device = Adapter;
            if (device is null || !CbfLoaded)
            {
                return;
            }
            if (SelectedInterface < 0)
            {
                ShowMessage("No connection type", "This CBF file does not list any connection types.");
                return;
            }

            var slot = PrimarySlot;
            var ecu = Ctx.PrimaryEcu;
            var iface = ecu.ECUInterfaceSubtypes.First(x => x.Qualifier == Interfaces[SelectedInterface]);
            string physicalProtocol = $"{iface.PhysicalProtocol}";
            string diagProtocol = ecu.ECUInterfaces[iface.ParentInterfaceIndex].Qualifier;
            var comParams = Ctx.PreConnectParameters.ToDictionary(x => x.Name, x => x.Value);
            bool identify = Settings.AutoIdentifyVariant && !slot.IsBuiltIn;
            string title = EcuTitle(slot);
            bool worked = false;

            RunBackground("Connecting", () =>
            {
                try
                {
                    Ctx.Connection = OpenAdapter(device);
                    Ctx.Channel = Ctx.Connection.OpenChannel(physicalProtocol, diagProtocol, comParams, Trace, passive: slot.IsBuiltIn);
                    if (!EcuSlot.Answers(Ctx.Channel))
                    {
                        throw new Exception($"The adapter works, but {title} doesn't answer.\n\nSwitch the ignition on (engine running is fine) and check that the plug is all the way in. If other control units do answer, this car may not have this one: the quick test shows what is there.");
                    }
                    Console.WriteLine($"Connected to {title} using {device.Name} ({physicalProtocol} / {diagProtocol})");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Failed to connect: {ex.Message}");
                    CloseConnection();
                    ShowMessage("Could not connect", ex.Message);
                    return;
                }
                slot.ReadSupportedPids();
                if (identify)
                {
                    IdentifyEcuVariant();
                }
                foreach (var extra in Ctx.ExtraEcus.ToList())
                {
                    ConnectExtra(extra);
                }
                worked = true;
            }, () =>
            {
                NotifyCbfOrVariantChange();
                if (worked)
                {
                    ReadOpenFaults();
                }
            });
        }

        void IdentifyEcuVariant()
        {
            try
            {
                int variantId = Ctx.Channel.GetEcuVariant();
                Console.WriteLine($"ECU reports version ID {variantId:X4}");
                var match = Ctx.PrimaryEcu.ECUVariants.FirstOrDefault(v => v.VariantPatterns.Any(p => (p.VariantID & 0xFFFF) == variantId));
                if (match is null)
                {
                    Console.WriteLine($"No version in this CBF matches {variantId:X4}. You can pick one manually under Settings.");
                }
                else
                {
                    Console.WriteLine($"Identified ECU version: {match.Qualifier}");
                }
                Ctx.PrimaryVariant = match;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Could not identify the ECU version: {ex.Message}");
                Ctx.PrimaryVariant = null;
            }
        }

        // background thread
        void ConnectExtra(EcuSlot slot)
        {
            CloseHelper(slot.RequestId);
            slot.Connect(Ctx.Connection, Trace);
            if (slot.Error is null)
            {
                Console.WriteLine($"Also connected to {EcuTitle(slot)}" + (slot.Variant is null ? "" : $" ({slot.Variant.Qualifier})"));
            }
            else
            {
                Console.WriteLine($"Could not connect to {EcuTitle(slot)}: {slot.Error}");
            }
        }

        public void Disconnect()
        {
            // the live read that's under way still uses the connection, close once it is done
            if (busy)
            {
                PendingDisconnect = true;
            }
            else
            {
                CloseConnection();
            }
        }

        // frees the cable for another program, then runs the action on the main thread
        public void WhenDisconnected(Action action)
        {
            AfterDisconnect = action;
            Disconnect();
        }

        public void CloseConnection()
        {
            bool wasConnected = Ctx.Channel != null;
            CloseHelpers();
            // extra ECUs share the main connection, so they close first
            foreach (var extra in Ctx.ExtraEcus.ToList())
            {
                extra.Disconnect();
            }
            Ctx.PrimaryVariant = null;
            if (PrimarySlot != null)
            {
                PrimarySlot.SupportedPids = null;
            }
            try
            {
                Ctx.Channel?.Dispose();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error while disconnecting: {ex.Message}");
            }
            try
            {
                // also when closing the channel failed, otherwise the adapter stays taken until the app is restarted
                Ctx.Connection?.Dispose();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error while closing the adapter: {ex.Message}");
            }
            Ctx.Channel = null;
            Ctx.Connection = null;
            if (wasConnected)
            {
                Console.WriteLine("Disconnected");
                OnMainThread(NotifyCbfOrVariantChange);
            }
        }

        public void SetVariant(ECUVariant variant)
        {
            Ctx.PrimaryVariant = variant;
            NotifyCbfOrVariantChange();
        }

        void NotifyCbfOrVariantChange()
        {
            Vitals.NotifyCbfOrVariantChange();
            Gearbox.NotifyCbfOrVariantChange();
            Commands.NotifyCbfOrVariantChange();
            Coding.NotifyCbfOrVariantChange();
            Unit.NotifyCbfOrVariantChange();
            FaultCodes.NotifyCbfOrVariantChange();
        }

        public static string VariantName(ECUVariant v)
        {
            if (v is null)
            {
                return "";
            }
            string name = Tr.Ctf(v.Name_CTF, Tr.Kind.Title);
            return string.IsNullOrWhiteSpace(name) ? v.Qualifier : $"{name} ({v.Qualifier})";
        }
    }
}
