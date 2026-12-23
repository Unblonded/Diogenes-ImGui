using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Caesar;
using CaesarConnection.ComParam;

namespace Diogenes
{
    // Control unit definitions that need no CBF file. They only use public standards: OBD-II live data
    // (SAE J1979) for the engine, and the standard UDS / KWP identification and fault requests for the rest.
    // The one Mercedes specific reading is the 7G-Tronic fluid temperature, whose request and formula are
    // widely published by owners (header 7E1, request 21 30, 12th data byte minus 50).
    //
    // A definition is named by a path like "builtin:engine", so it can go wherever a CBF file path can.
    public static class BuiltInEcus
    {
        const string Prefix = "builtin:";
        public const string Engine = Prefix + "engine";
        public const string Gearbox = Prefix + "7g-tronic";

        public static bool IsBuiltIn(string path) => path != null && path.StartsWith(Prefix, StringComparison.Ordinal);

        // a control unit found on the bus that has no CBF: identification, faults and raw commands
        public static string Generic(int requestId, int responseId, bool kwp) => $"{Prefix}{(kwp ? "kwp" : "uds")}/{requestId:X3}/{responseId:X3}";

        public static string DisplayName(string path)
        {
            if (path == Engine)
            {
                return "Engine (built in, OBD-II)";
            }
            if (path == Gearbox)
            {
                return "7G-Tronic gearbox (built in)";
            }
            return TryParseGeneric(path, out int request, out _, out _) ? $"Control unit {request:X3} (built in)" : path;
        }

        static bool TryParseGeneric(string path, out int requestId, out int responseId, out bool kwp)
        {
            requestId = responseId = 0;
            kwp = false;
            string[] parts = path.Substring(Prefix.Length).Split('/');
            if (parts.Length != 3 || !(parts[0] is "uds" or "kwp"))
            {
                return false;
            }
            kwp = parts[0] == "kwp";
            return int.TryParse(parts[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out requestId)
                && int.TryParse(parts[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out responseId);
        }

        public static CaesarContainer Create(string path)
        {
            if (path == Engine)
            {
                return CreateEngine();
            }
            if (path == Gearbox)
            {
                return CreateGearbox();
            }
            if (TryParseGeneric(path, out int requestId, out int responseId, out bool kwp))
            {
                return CreateGeneric(requestId, responseId, kwp);
            }
            throw new Exception($"There is no built-in definition called {path}");
        }

        // connection values for a control unit known only by its CAN ids
        public static Dictionary<string, int> ComParams(int requestId, int responseId, int baudrate = 500000) => new Dictionary<string, int>
        {
            { CP.BAUDRATE, baudrate },
            { CP.REQUEST_CANIDENTIFIER, requestId },
            { CP.RESPONSE_CANIDENTIFIER, responseId },
        };

        // ---------------------------------------------------------------- definitions

        class Definition
        {
            public readonly EcuBuilder B = new EcuBuilder();
            public readonly ECU Ecu;

            public Definition(string qualifier, string description, int requestId, int responseId, bool kwp)
            {
                Ecu = new ECU { Qualifier = qualifier, EcuName_CTF = -1, EcuDescription_CTF = B.S(description) };
                var iface = new ECUInterface { Qualifier = kwp ? "KW2C3PE" : "UDS", Name_CTF = -1, Description_CTF = -1 };
                var subtype = new ECUInterfaceSubtype
                {
                    Qualifier = $"CAN 500k, {requestId:X3} / {responseId:X3}",
                    Name_CTF = -1,
                    Description_CTF = -1,
                    ParentInterfaceIndex = 0,
                    PhysicalProtocolRaw = (int)ECUInterfaceSubtype.PhysicalProtocolType.HSCAN,
                };
                foreach (var kv in ComParams(requestId, responseId))
                {
                    subtype.CommunicationParameters.Add(new ComParameter { ParamName = kv.Key, ComParamValue = kv.Value });
                }
                Ecu.ECUInterfaces.Add(iface);
                Ecu.ECUInterfaceSubtypes.Add(subtype);
            }

            void Read(string name, byte[] request, int bit, int bits, DiagPresentation pres, bool stored = false)
            {
                string q = name.Replace("(", "").Replace(")", "").Replace(",", "").Replace(" ", "_");
                Ecu.GlobalPresentations.Add(pres);
                var service = B.Service((stored ? "DT_STO_" : "DT_") + q, name, null, stored ? DiagService.ServiceType.StoredData : DiagService.ServiceType.Data, request);
                service.OutputPreparations.Add(new List<DiagPreparation> { B.Prep(q, null, bit, bits, Ecu.GlobalPresentations.Count - 1, false) });
                Ecu.GlobalDiagServices.Add(service);
            }

            public void Number(string name, string unit, byte[] request, int bit, int bits, double factor, double offset = 0)
            {
                var pres = B.ScaledPres("PRES_" + name.Replace(' ', '_'), name, unit, (float)factor, (float)offset);
                Read(name, request, bit, bits, pres);
            }

            public void Text(string name, byte[] request, int bit, int length) =>
                Read(name, request, bit, length * 8, B.StringPres("PRES_" + name.Replace(' ', '_'), name), stored: true);

            public void Flag(string name, byte[] request, int bit, string off, string on) =>
                Read(name, request, bit, 1, B.EnumPres("PRES_" + name.Replace(' ', '_'), name, (0, off), (1, on)));

            public void Command(string qualifier, string name, string description, DiagService.ServiceType type, params byte[] request) =>
                Ecu.GlobalDiagServices.Add(B.Service(qualifier, name, description, type, request));

            public CaesarContainer Finish() => B.Finish(Ecu, "English");
        }

        static CaesarContainer CreateEngine()
        {
            var d = new Definition("OBD_ENGINE", "Engine, standard OBD-II data (no CBF needed)", 0x7E0, 0x7E8, kwp: false);

            // answers are 41 <pid> <A> <B>..., so A starts at bit 16
            void Pid(int pid, string name, string unit, int bits, double factor, double offset = 0, int bit = 16) =>
                d.Number(name, unit, new byte[] { 0x01, (byte)pid }, bit, bits, factor, offset);

            const double percent = 100.0 / 255;
            const double trim = 100.0 / 128;

            Pid(0x05, "Engine coolant temperature", "°C", 8, 1, -40);
            Pid(0x5C, "Engine oil temperature", "°C", 8, 1, -40);
            Pid(0x0C, "Engine speed", "1/min", 16, 0.25);
            Pid(0x0D, "Vehicle speed", "km/h", 8, 1);
            Pid(0x04, "Engine load", "%", 8, percent);
            Pid(0x42, "Control module supply voltage", "V", 16, 0.001);
            Pid(0x0F, "Intake air temperature", "°C", 8, 1, -40);
            Pid(0x46, "Ambient air temperature", "°C", 8, 1, -40);
            Pid(0x49, "Accelerator pedal position", "%", 8, percent);
            Pid(0x4A, "Accelerator pedal position, second sensor", "%", 8, percent);
            Pid(0x2F, "Fuel level", "%", 8, percent);
            Pid(0x5E, "Fuel consumption rate", "l/h", 16, 0.05);
            Pid(0x0B, "Intake manifold pressure", "kPa", 8, 1);
            Pid(0x33, "Barometric pressure", "kPa", 8, 1);
            Pid(0x10, "Mass air flow", "g/s", 16, 0.01);
            Pid(0x0E, "Ignition timing advance", "deg", 8, 0.5, -64);
            Pid(0x11, "Throttle position", "%", 8, percent);
            Pid(0x45, "Relative throttle position", "%", 8, percent);
            Pid(0x4C, "Commanded throttle actuator", "%", 8, percent);
            Pid(0x43, "Absolute load", "%", 16, percent);
            Pid(0x44, "Commanded air-fuel ratio (lambda)", "", 16, 2.0 / 65536);
            Pid(0x06, "Short term fuel trim, bank 1", "%", 8, trim, -100);
            Pid(0x07, "Long term fuel trim, bank 1", "%", 8, trim, -100);
            Pid(0x08, "Short term fuel trim, bank 2", "%", 8, trim, -100);
            Pid(0x09, "Long term fuel trim, bank 2", "%", 8, trim, -100);
            Pid(0x23, "Fuel rail pressure", "kPa", 16, 10);
            Pid(0x59, "Fuel rail pressure, absolute", "kPa", 16, 10);
            Pid(0x3C, "Catalyst temperature, bank 1 sensor 1", "°C", 16, 0.1, -40);
            Pid(0x3D, "Catalyst temperature, bank 2 sensor 1", "°C", 16, 0.1, -40);
            Pid(0x3E, "Catalyst temperature, bank 1 sensor 2", "°C", 16, 0.1, -40);
            Pid(0x3F, "Catalyst temperature, bank 2 sensor 2", "°C", 16, 0.1, -40);
            Pid(0x61, "Driver demanded engine torque", "%", 8, 1, -125);
            Pid(0x62, "Actual engine torque", "%", 8, 1, -125);
            Pid(0x63, "Engine reference torque", "Nm", 16, 1);
            Pid(0x2E, "Fuel tank purge", "%", 8, percent);
            Pid(0x52, "Ethanol content of the fuel", "%", 8, percent);
            Pid(0x1F, "Run time since engine start", "s", 16, 1);
            Pid(0x21, "Distance driven with the check engine light on", "km", 16, 1);
            Pid(0x31, "Distance since faults were cleared", "km", 16, 1);
            Pid(0x30, "Warm-ups since faults were cleared", "", 8, 1);
            Pid(0x4D, "Run time with the check engine light on", "min", 16, 1);
            Pid(0x4E, "Run time since faults were cleared", "min", 16, 1);
            Pid(0x01, "Number of emission related faults", "", 7, 1);
            d.Flag("Check engine light", new byte[] { 0x01, 0x01 }, 23, "Off", "On");

            // 49 <pid> <number of items> <text>
            d.Text("Vehicle identification number (VIN)", new byte[] { 0x09, 0x02 }, 24, 17);
            d.Text("Engine software calibration number", new byte[] { 0x09, 0x04 }, 24, 16);
            d.Text("Control unit name", new byte[] { 0x09, 0x0A }, 24, 20);

            d.Command("FN_Clear_emission_faults", "Clear emission related faults (OBD-II)", "Erases the stored emission faults, their freeze frames and the readiness monitors. The car needs a few drives before it is ready for an emissions test again.", DiagService.ServiceType.Download, 0x04);
            return d.Finish();
        }

        static CaesarContainer CreateGearbox()
        {
            var d = new Definition("GEARBOX_7G", "7G-Tronic gearbox 722.9 (no CBF needed)", 0x7E1, 0x7E9, kwp: true);
            // 61 30 then the fluid temperature in the 12th data byte
            d.Number("Transmission fluid temperature", "°C", new byte[] { 0x21, 0x30 }, 104, 8, 1, -50);
            d.Text("Vehicle identification number (VIN)", new byte[] { 0x1A, 0x90 }, 16, 17);
            AddKwpCommands(d);
            return d.Finish();
        }

        static CaesarContainer CreateGeneric(int requestId, int responseId, bool kwp)
        {
            var d = new Definition($"ECU_{requestId:X3}", $"Control unit {requestId:X3} (no CBF, identification and faults only)", requestId, responseId, kwp);
            if (kwp)
            {
                d.Text("Vehicle identification number (VIN)", new byte[] { 0x1A, 0x90 }, 16, 17);
                AddKwpCommands(d);
                return d.Finish();
            }
            // the text lengths are what most control units use, longer answers are cut and shorter ones refused
            d.Text("Vehicle identification number (VIN)", new byte[] { 0x22, 0xF1, 0x90 }, 24, 17);
            d.Text("Hardware part number", new byte[] { 0x22, 0xF1, 0x11 }, 24, 10);
            d.Text("Software part number", new byte[] { 0x22, 0xF1, 0x21 }, 24, 10);
            d.Command("FN_Clear_all_faults", "Clear all faults", "Erases every stored fault in this control unit.", DiagService.ServiceType.Download, 0x14, 0xFF, 0xFF, 0xFF);
            d.Command("SES_Default", "Return to the normal session", null, DiagService.ServiceType.Session, 0x10, 0x01);
            d.Command("SES_Extended", "Start an extended diagnostic session", null, DiagService.ServiceType.Session, 0x10, 0x03);
            d.Command("RT_Restart", "Restart the control unit", "Same as switching it off and on again. Only do this while parked.", DiagService.ServiceType.Routine, 0x11, 0x01);
            return d.Finish();
        }

        static void AddKwpCommands(Definition d)
        {
            d.Command("FN_Clear_all_faults", "Clear all faults", "Erases every stored fault in this control unit.", DiagService.ServiceType.Download, 0x14, 0xFF, 0x00);
            d.Command("SES_Default", "Return to the normal session", null, DiagService.ServiceType.Session, 0x10, 0x81);
            d.Command("SES_Extended", "Start a diagnostic session", null, DiagService.ServiceType.Session, 0x10, 0x92);
        }

        // ---------------------------------------------------------------- supported OBD-II readings

        // asks the engine which readings it has, so the dashboard doesn't wait for ones it will never answer.
        // null when the car didn't say. Runs on a background thread
        public static HashSet<int> ReadSupportedPids(Func<byte[], byte[]> send)
        {
            var supported = new HashSet<int>();
            for (int block = 0; block < 0x80; block += 0x20)
            {
                byte[] response = send(new byte[] { 0x01, (byte)block });
                if (response is null || response.Length < 6 || response[0] != 0x41)
                {
                    break;
                }
                for (int i = 0; i < 32; i++)
                {
                    if ((response[2 + i / 8] & (0x80 >> (i % 8))) != 0)
                    {
                        supported.Add(block + i + 1);
                    }
                }
                // the last bit of each block says whether there is another block
                if (!supported.Contains(block + 0x20))
                {
                    break;
                }
            }
            return supported.Count > 0 ? supported : null;
        }

        public static bool IsSupported(DiagService service, HashSet<int> pids)
        {
            byte[] request = service.RequestBytes;
            return pids is null || request.Length != 2 || request[0] != 0x01 || pids.Contains(request[1]);
        }
    }
}
