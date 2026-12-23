using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading;
using CaesarConnection;
using CaesarConnection.Protocol;
using CaesarConnection.VCI;
using Diogenes.Translation;

namespace Diogenes
{
    // A control unit found in the car, remembered between sessions
    public class ControlUnit
    {
        public int RequestId { get; set; }
        public int ResponseId { get; set; }
        public bool Kwp { get; set; }
        public int VariantId { get; set; } = -1;        // software version number, matches the versions in a CBF
        public string CustomName { get; set; }
        public string HardwareNumber { get; set; }
        public string SoftwareNumber { get; set; }
        public string Vin { get; set; }

        // results of the last quick test, not saved
        [JsonIgnore] public DateTime? Tested;
        [JsonIgnore] public string Error;
        [JsonIgnore] public List<FaultMemoryReader.Fault> Faults;
        [JsonIgnore] public CbfEntry Cbf;               // the user's CBF for it, when there is one
        [JsonIgnore] public bool ShowFaults;            // opened in the quick test list

        [JsonIgnore] public string Ids => $"{RequestId:X3} / {ResponseId:X3}";
        [JsonIgnore] public bool Answered => Tested != null && Error is null;
        [JsonIgnore] public int FaultCount => Faults?.Count ?? 0;
        [JsonIgnore] public bool HasActiveFault => Faults != null && Faults.Any(f => f.Active);

        [JsonIgnore]
        public string Name => !string.IsNullOrWhiteSpace(CustomName) ? CustomName
            : StandardName ?? NameOf(Cbf?.EcuName) ?? DescriptionAsName ?? Cbf?.EcuName ?? $"Control unit {RequestId:X3}";

        // some CBFs have a title there, others the start of a long document
        string DescriptionAsName => Cbf?.EnglishDescription is string text && text.Length is > 3 and < 46 && !GermanText.LooksGerman(text) ? text : null;

        // Mercedes' abbreviations at the start of a CBF's name, followed by the model or version
        static readonly (Regex pattern, string name)[] Abbreviations =
        {
            (new Regex("^(IC|KI)_?[0-9]"), "Instrument cluster"),
            (new Regex("^SAM_?[FV]"), "Front SAM"),
            (new Regex("^SAM_?[RH]"), "Rear SAM"),
            (new Regex("^(EZS|EIS)"), "Ignition switch"),
            (new Regex("^ESP"), "Brakes (ESP)"),
            (new Regex("^(VGS|EGS)"), "Transmission"),
            (new Regex("^(MED?|CRD?|CDI)_?[0-9]"), "Engine"),
            (new Regex("^SPC_?[0-9]"), "Suspension"),
            (new Regex("^HFS_?[0-9]"), "Trunk lid"),
            (new Regex("^SSGH"), "Rear seats"),
        };

        // "Front SAM" for "SAMF_212", null when it isn't a well known one
        public static string NameOf(string ecuName) => ecuName is null ? null : Abbreviations.FirstOrDefault(a => a.pattern.IsMatch(ecuName)).name;

        // only the two addresses fixed by ISO 15765-4 have a known job without a CBF
        [JsonIgnore]
        public string StandardName => RequestId switch
        {
            0x7E0 => "Engine",
            0x7E1 => "Transmission",
            _ => null,
        };
    }

    // Finds the control units in the car and reads their identification and faults, without needing any CBF.
    // Everything here runs on a background thread, and only the fault erase changes anything.
    public static class VehicleScan
    {
        // ids diagnostic requests are sent to. 7DF asks every ECU at once and 7E8-7EF are answers
        static readonly int[] RequestIds = Enumerable.Range(0x600, 0x200).Where(id => id != 0x7DF && (id < 0x7E8 || id > 0x7EF)).ToArray();

        static readonly byte[] TesterPresent = { 0x02, 0x3E, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 };

        const int SweepWaitMs = 8;
        const int SettleMs = 250;
        const int ConfirmWaitMs = 150;

        // "yes, I'm here", or a refusal of exactly that request
        static bool IsTesterPresentAnswer(byte[] data)
        {
            return data.Length >= 3 && ((data[0] >= 1 && data[0] <= 7 && data[1] == 0x7E) || (data[0] == 3 && data[1] == 0x7F && data[2] == 0x3E));
        }

        // Asks every possible address "are you there?" and works out which answer belongs to which address.
        // Answers can take longer than the gap between questions, so each one is asked again on its own to be sure.
        public static List<(int request, int response)> FindControlUnits(CanBus bus, IEnumerable<int> likely, Action<float, string> progress, CancellationToken cancel)
        {
            var order = likely.Where(RequestIds.Contains).Concat(RequestIds).Distinct().ToList();
            var sentBefore = new Dictionary<int, int>();    // response id -> how many questions were out when it first answered
            bus.Receive(0);

            void Collect(int sent, int wait)
            {
                foreach (var frame in bus.Receive(wait))
                {
                    if (IsTesterPresentAnswer(frame.Data))
                    {
                        sentBefore.TryAdd(frame.Id, sent);
                    }
                }
            }

            for (int i = 0; i < order.Count; i++)
            {
                cancel.ThrowIfCancellationRequested();
                bus.Send(order[i], TesterPresent);
                Collect(i + 1, SweepWaitMs);
                progress(0.7f * i / order.Count, $"Looking for control units: {sentBefore.Count} found");
            }
            var settled = DateTime.Now.AddMilliseconds(SettleMs);
            while (DateTime.Now < settled)
            {
                Collect(order.Count, 20);
            }

            var found = new List<(int request, int response)>();
            var taken = new HashSet<int>();
            int done = 0;
            foreach (var (response, sent) in sentBefore.OrderBy(x => x.Value))
            {
                // the most recent questions first, one of them is almost always the right one
                foreach (int request in order.Take(sent).Reverse().Take(40))
                {
                    cancel.ThrowIfCancellationRequested();
                    if (taken.Contains(request))
                    {
                        continue;
                    }
                    if (Answers(bus, request, response))
                    {
                        taken.Add(request);
                        found.Add((request, response));
                        break;
                    }
                }
                done++;
                progress(0.7f + 0.3f * done / sentBefore.Count, $"Checking control unit {done} of {sentBefore.Count}");
            }
            return found.OrderBy(x => x.request).ToList();
        }

        static bool Answers(CanBus bus, int request, int response)
        {
            bus.Receive(0);
            bus.Send(request, TesterPresent);
            var until = DateTime.Now.AddMilliseconds(ConfirmWaitMs);
            while (DateTime.Now < until)
            {
                var frames = bus.Receive(15).Where(f => IsTesterPresentAnswer(f.Data)).ToList();
                if (frames.Any(f => f.Id == response))
                {
                    return true;
                }
                // someone else answered, so this question belongs to them
                if (frames.Count > 0)
                {
                    return false;
                }
            }
            return false;
        }

        public static BaseProtocol Open(Connection connection, ControlUnit unit, System.IO.TextWriter trace)
        {
            return connection.OpenChannel("HSCAN", unit.Kwp ? "KW2C3PE" : "UDS", BuiltInEcus.ComParams(unit.RequestId, unit.ResponseId), trace, passive: true);
        }

        // only the software version, for picking the right CBF
        public static void ReadVersion(Connection connection, ControlUnit unit, System.IO.TextWriter trace)
        {
            using (var channel = Open(connection, unit, trace))
            {
                byte[] response = channel.Send(unit.Kwp ? new byte[] { 0x1A, 0x86 } : new byte[] { 0x22, 0xF1, 0x00 });
                unit.VariantId = VersionFrom(response);
            }
        }

        // -1 when it isn't in there
        static int VersionFrom(byte[] response)
        {
            if (response.Length >= 6 && response[0] == 0x62)
            {
                return (response[4] << 8) | response[5];
            }
            return response.Length >= 14 && response[0] == 0x5A ? (response[12] << 8) | response[13] : -1;
        }

        // works out which protocol a newly found control unit speaks and what it is
        public static void Identify(Connection connection, ControlUnit unit, System.IO.TextWriter trace)
        {
            using (var channel = Open(connection, unit, trace))
            {
                unit.Kwp = false;
                byte[] uds = channel.Send(new byte[] { 0x22, 0xF1, 0x00 });
                if (uds.Length > 0 && uds[0] == 0x62)
                {
                    unit.VariantId = VersionFrom(uds);
                }
                else
                {
                    // older control units don't know service 22 and answer KWP's identification instead
                    byte[] kwp = channel.Send(new byte[] { 0x1A, 0x86 });
                    if (kwp.Length > 0 && kwp[0] == 0x5A)
                    {
                        unit.Kwp = true;
                        unit.VariantId = VersionFrom(kwp);
                    }
                }
                if (unit.Kwp)
                {
                    unit.Vin = Ascii(channel.Send(new byte[] { 0x1A, 0x90 }), 2, 17) ?? unit.Vin;
                    return;
                }
                unit.HardwareNumber = Ascii(channel.Send(new byte[] { 0x22, 0xF1, 0x11 }), 3, 40) ?? unit.HardwareNumber;
                unit.SoftwareNumber = Ascii(channel.Send(new byte[] { 0x22, 0xF1, 0x21 }), 3, 10) ?? unit.SoftwareNumber;
                unit.Vin = Ascii(channel.Send(new byte[] { 0x22, 0xF1, 0x90 }), 3, 17) ?? unit.Vin;
            }
        }

        public static void ReadFaults(Connection connection, ControlUnit unit, System.IO.TextWriter trace)
        {
            using (var channel = Open(connection, unit, trace))
            {
                ReadFaults(channel, unit);
            }
        }

        static void ReadFaults(BaseProtocol channel, ControlUnit unit)
        {
            Store(unit, FaultMemoryReader.Read(channel, unit.Ids, null));
        }

        // keepOld: when reading again fails, what was found before is still the best there is. Not after erasing
        public static void Store(ControlUnit unit, FaultMemoryReader.Result result, bool keepOld = false)
        {
            if (keepOld && result.Error != null && unit.Faults != null)
            {
                Console.WriteLine($"{unit.Name}: reading the faults again failed ({result.Error}), showing the ones from {unit.Tested:HH:mm}");
                return;
            }
            unit.Error = result.Error;
            unit.Faults = result.Error is null ? result.Faults : null;
            unit.Tested = DateTime.Now;
        }

        // null when it worked. Reads the faults back either way, so the list shows what's really left
        public static string EraseFaults(Connection connection, ControlUnit unit, System.IO.TextWriter trace)
        {
            using (var channel = Open(connection, unit, trace))
            {
                string error = FaultMemoryReader.Clear(channel);
                ReadFaults(channel, unit);
                return error;
            }
        }

        // text out of an identification answer, null when it was refused or isn't text
        static string Ascii(byte[] response, int start, int length)
        {
            if (response is null || response.Length <= start || response[0] == 0x7F)
            {
                return null;
            }
            byte[] bytes = response.Skip(start).Take(length).TakeWhile(b => b != 0 && b != 0xFF).ToArray();
            return bytes.Length >= 4 && bytes.All(b => b >= 0x20 && b < 0x7F) ? Encoding.ASCII.GetString(bytes).Trim() : null;
        }
    }
}
