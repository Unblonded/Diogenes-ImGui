using System;
using System.Collections.Generic;
using System.Linq;
using Caesar;
using CaesarConnection.Protocol;
using Diogenes.Translation;

namespace Diogenes
{
    // Reads the ECU's stored fault codes with the standard request (UDS 19 02 / KWP 18 02)
    // and looks their meaning up in the CBF. Read never clears anything, only Clear does.
    public static class FaultMemoryReader
    {
        public class Fault
        {
            public string Code;
            public string Raw;          // the code's bytes in hex, some CBFs list codes that way
            public DTC Dtc;             // matching code in the CBF, null when it isn't listed
            public string Original;     // its German text, and its English one when the CBF has that too
            public string English;
            public string EcuName;
            public byte Status;
            public bool Active;
            public bool Pending;

            public string State => Active ? "Active now" : Pending ? "Pending" : "Stored";

            // from the CBF, or the public standard when there is none. null when neither knows the code
            public string Meaning => English ?? (string.IsNullOrWhiteSpace(Original) ? ObdCodes.Meaning(Code) : Tr.Text(Original));
        }

        public class Result
        {
            public List<Fault> Faults = new List<Fault>();
            public string Error;
        }

        // runs on a background thread. ecuName is only shown next to the faults, knownCodes can be null when there is no CBF
        public static Result Read(BaseProtocol channel, string ecuName, IEnumerable<DTC> knownCodes)
        {
            var result = ReadCodes(channel, ecuName);
            Describe(result.Faults, knownCodes);
            return result;
        }

        // finds each fault in a CBF's list. Longer matches first: with failure type, then without
        public static void Describe(List<Fault> faults, IEnumerable<DTC> knownCodes)
        {
            if (knownCodes is null || faults.Count == 0)
            {
                return;
            }
            var lookup = BuildLookup(knownCodes);
            foreach (var f in faults)
            {
                f.Dtc = Lookup(lookup, f.Code, f.Code.Substring(0, 5), f.Raw, f.Raw.Substring(0, 4));
            }
        }

        // takes the texts along so the CBF doesn't have to stay in memory. Main thread, inside Tr.Use of that CBF
        public static void TakeTexts(List<Fault> faults)
        {
            foreach (var f in faults.Where(f => f.Dtc != null))
            {
                f.Original = Tr.Original(f.Dtc.Description_CTF);
                f.English = Tr.OfficialEnglish(f.Dtc.Description_CTF);
                f.Dtc = null;
            }
        }

        static Result ReadCodes(BaseProtocol channel, string ecuName)
        {
            var result = new Result();
            if (channel is null)
            {
                result.Error = "Not connected";
                return result;
            }
            // CBFs often don't list the fault services at all, so go by the protocol we connected with
            bool kwp = channel is KW2C3PE;
            byte[] request = kwp ? new byte[] { 0x18, 0x02, 0xFF, 0x00 } : new byte[] { 0x19, 0x02, 0xFF };
            byte[] response = channel.Send(request, true);
            if (response is null || response.Length == 0)
            {
                // one lost or late answer shouldn't make it look like there is no result
                response = channel.Send(request, true);
            }

            if (response is null || response.Length == 0)
            {
                result.Error = "No answer from the ECU";
                return result;
            }
            if (response[0] == 0x7F)
            {
                // engines that only speak OBD-II still answer the emission fault requests
                if (!kwp && ReadObd(channel, ecuName, result))
                {
                    return result;
                }
                byte code = response.Length > 2 ? response[2] : (byte)0;
                result.Error = $"The ECU refused: {ServiceCategories.NegativeResponseMeaning(code)}";
                return result;
            }

            if (!kwp && response[0] == 0x59 && response.Length >= 3)
            {
                // 59 02 <availability mask> then <3 byte code><status> per fault
                for (int i = 3; i + 3 < response.Length; i += 4)
                {
                    byte status = response[i + 3];
                    // many ECUs list every code they support with only "test not completed" bits set,
                    // only keep codes that actually failed: now, this cycle, pending or confirmed
                    if ((status & 0x0F) == 0)
                    {
                        continue;
                    }
                    string sae = Sae(response[i], response[i + 1]);
                    var fault = new Fault
                    {
                        Code = $"{sae}{response[i + 2]:X2}",
                        Status = status,
                        Active = (status & 0x01) != 0,
                        Pending = (status & 0x04) != 0 && (status & 0x08) == 0,
                    };
                    fault.Raw = $"{response[i]:X2}{response[i + 1]:X2}{response[i + 2]:X2}";
                    fault.EcuName = ecuName;
                    result.Faults.Add(fault);
                }
            }
            else if (kwp && response[0] == 0x58 && response.Length >= 2)
            {
                // 58 <count> then <2 byte code><status> per fault
                for (int i = 2; i + 2 < response.Length; i += 3)
                {
                    byte status = response[i + 2];
                    // KWP storage state in bits 5-6: 00 nothing detected, 01 stored but not present,
                    // 10 maturing (intermittent), 11 present right now
                    int storage = (status >> 5) & 0x03;
                    if (storage == 0)
                    {
                        continue;
                    }
                    string hex = $"{response[i]:X2}{response[i + 1]:X2}";
                    string sae = Sae(response[i], response[i + 1]);
                    var fault = new Fault
                    {
                        Code = sae,
                        Status = status,
                        Active = storage == 0x03,
                        Pending = storage == 0x02,
                    };
                    fault.Raw = hex;
                    fault.EcuName = ecuName;
                    result.Faults.Add(fault);
                }
            }
            else
            {
                result.Error = $"Unexpected answer: {BitUtility.BytesToHex(response, true)}";
            }
            return result;
        }

        // OBD-II services 03 (confirmed), 07 (pending) and 0A (permanent): <service + 40> <count> then 2 bytes per code
        static bool ReadObd(BaseProtocol channel, string ecuName, Result result)
        {
            bool answered = false;
            foreach (byte service in new byte[] { 0x03, 0x07, 0x0A })
            {
                byte[] response = channel.Send(new[] { service }, true);
                if (response is null || response.Length < 2 || response[0] != service + 0x40)
                {
                    continue;
                }
                answered = true;
                for (int i = 2; i + 1 < response.Length; i += 2)
                {
                    string code = Sae(response[i], response[i + 1]);
                    if ((response[i] == 0 && response[i + 1] == 0) || result.Faults.Any(f => f.Code == code))
                    {
                        continue;
                    }
                    result.Faults.Add(new Fault
                    {
                        Code = code,
                        Pending = service == 0x07,
                        Status = (byte)(service == 0x07 ? 0x04 : 0x08),
                        Raw = $"{response[i]:X2}{response[i + 1]:X2}",
                        EcuName = ecuName,
                    });
                }
            }
            return answered;
        }

        // erases every stored and pending fault in this ECU (UDS 14 FF FF FF / KWP 14 FF 00), returns null when it worked
        // runs on a background thread
        public static string Clear(BaseProtocol channel)
        {
            if (channel is null)
            {
                return "Not connected";
            }
            byte[] request = channel is KW2C3PE ? new byte[] { 0x14, 0xFF, 0x00 } : new byte[] { 0x14, 0xFF, 0xFF, 0xFF };
            byte[] response = channel.Send(request, true);

            if (response is null || response.Length == 0)
            {
                return "No answer from the ECU";
            }
            if (response[0] == 0x7F)
            {
                byte code = response.Length > 2 ? response[2] : (byte)0;
                // engines that only speak OBD-II have their own request for it
                if (code == 0x11 && !(channel is KW2C3PE) && ClearObd(channel))
                {
                    return null;
                }
                return $"The ECU refused: {ServiceCategories.NegativeResponseMeaning(code)}";
            }
            if (response[0] != 0x54)
            {
                return $"Unexpected answer: {BitUtility.BytesToHex(response, true)}";
            }
            if (!(channel is KW2C3PE))
            {
                ClearObd(channel);
            }
            return null;
        }

        // some engine ECUs keep emission related pending codes until they get the OBD-II clear (service 04).
        // ECUs without OBD just refuse it, so this only logs and never fails the erase
        static bool ClearObd(BaseProtocol channel)
        {
            byte[] response = channel.Send(new byte[] { 0x04 }, true);
            string outcome = response is null || response.Length == 0 ? "no answer"
                : response[0] == 0x44 ? "done"
                : response[0] == 0x7F && response.Length > 2 && response[2] == 0x11 ? "not used by this ECU"
                : response[0] == 0x7F && response.Length > 2 ? $"refused: {ServiceCategories.NegativeResponseMeaning(response[2])}"
                : $"unexpected answer {BitUtility.BytesToHex(response, true)}";
            Console.WriteLine($"  OBD-II clear (service 04): {outcome}");
            return outcome == "done";
        }

        // first two bytes as an SAE code, e.g. 01 28 -> P0128
        static string Sae(byte high, byte low)
        {
            char letter = "PCBU"[high >> 6];
            return $"{letter}{(high >> 4) & 0x03}{high & 0x0F:X1}{low:X2}";
        }

        static Dictionary<string, DTC> BuildLookup(IEnumerable<DTC> codes)
        {
            var lookup = new Dictionary<string, DTC>(StringComparer.OrdinalIgnoreCase);
            foreach (var dtc in codes)
            {
                if (dtc?.Qualifier is null)
                {
                    continue;
                }
                string q = dtc.Qualifier.Trim();
                lookup.TryAdd(q, dtc);
                foreach (string prefix in new[] { "DTC_", "D_", "0x" })
                {
                    if (q.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        lookup.TryAdd(q.Substring(prefix.Length), dtc);
                    }
                }
            }
            return lookup;
        }

        static DTC Lookup(Dictionary<string, DTC> lookup, params string[] candidates)
        {
            foreach (string c in candidates)
            {
                if (lookup.TryGetValue(c, out var dtc))
                {
                    return dtc;
                }
            }
            return null;
        }
    }
}
