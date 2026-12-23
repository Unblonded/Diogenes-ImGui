using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Caesar;
using Diogenes.Translation;

namespace Diogenes
{
    // what can go wrong when a part is switched on, decides how much the app asks first
    public enum ActivationRisk
    {
        None,       // lamps, horn, fans
        Moves,      // switches or moves something harmless
        Engine,     // engine and gearbox parts
        Crush,      // can trap or crush someone: suspension, trunk lid, seats, windows
    }

    // one part a control unit can switch by itself: a lamp, a valve, a motor
    public class ActivationPart
    {
        public ActivationGroup Group;
        public DiagPreparation Input;
        public DiagPreparation Mask;    // "take over this one", null when the control unit has no such bits
        public string Name, Original, Unit;
        public List<(int value, string name)> Choices = new List<(int, string)>();     // empty for a number
        public double Factor = 1, Offset = 0;       // sent = shown * Factor + Offset
        public double Low, High;                    // limits of what is shown
        public bool Signed;                         // can be sent as a negative number
        public double Picked;                       // chosen on the page: one of the choices, or a number as shown
        public bool HasChoice;                      // false when "on" is the only thing worth choosing
        public bool MustChoose;                     // a number without a sensible default, it can't start before one is picked

        public bool IsNumber => Choices.Count == 0;

        public int ToRaw(double shown)
        {
            if (!IsNumber)
            {
                return (int)shown;
            }
            var (lowest, highest) = RawLimits;
            return unchecked((int)(long)Math.Clamp(Math.Round(Math.Clamp(shown, Low, High) * Factor + Offset), lowest, highest));
        }

        public (double lowest, double highest) RawLimits
        {
            get
            {
                double range = Math.Pow(2, Input.SizeInBits);
                return Signed ? (-range / 2, range / 2 - 1) : (0, range - 1);
            }
        }

        public string Show(double value) => IsNumber ? $"{value:0.##} {Unit}".Trim() : Choices.FirstOrDefault(c => c.value == (int)value).name ?? $"{value:0}";
    }

    // the parts that share one request
    public class ActivationGroup
    {
        public string Name, Original;
        public byte[] Template;
        public byte[] Stop;             // gives control back to the control unit
        public ActivationRisk Risk;
        public List<ActivationPart> Parts = new List<ActivationPart>();
        public HashSet<string> Services = new HashSet<string>();    // names of the CBF commands it was made from

        public string Key => Convert.ToHexString(Template);

        // the request that sets exactly these parts and leaves the others alone
        public byte[] Build(IEnumerable<KeyValuePair<ActivationPart, double>> values)
        {
            var bits = new BitArray(Template);
            var given = values.ToList();
            // Without mask bits the control unit takes over every value in the request, and all zeros can mean "as low as
            // possible". The ones that weren't chosen get the value that is shown as 0
            foreach (var other in Parts.Where(p => p.Mask is null && p.IsNumber && given.All(g => g.Key != p)))
            {
                Put(bits, other.Input, other.ToRaw(0));
            }
            foreach (var (part, value) in given)
            {
                Put(bits, part.Input, part.ToRaw(value));
                if (part.Mask != null)
                {
                    Put(bits, part.Mask, 1);
                }
            }
            return BitArrayExtension.ToBytes(bits);
        }

        static void Put(BitArray bits, DiagPreparation where, int value)
        {
            var content = BitArrayExtension.ToBitArray(value, bigEndian: true, bitArraySize: where.SizeInBits);
            for (int i = 0; i < where.SizeInBits; i++)
            {
                bits[where.BitPosition + i] = content[i];
            }
        }
    }

    // a routine built into the control unit: a self test, or teaching something in
    public class Procedure
    {
        public string Name, Original, Description;
        public byte[] Start;
        public byte[] Stop;             // null when it ends by itself
        public ActivationRisk Risk;
        public bool IsTest;             // only shows or checks something, nothing is stored
        public List<DiagService> Services = new List<DiagService>();    // all describe the same request, each knows another part of the answer
    }

    // Finds what a control unit can switch on for testing, from the commands in its CBF
    public static class ActivationCatalog
    {
        static Regex Rx(string pattern) => new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // Never offered with one click. Mileage, identity and factory functions don't test a part, and the pressure-free
        // compressor start protects the compressor (the CBF itself warns about switching it off)
        static readonly Regex NotForTesting = Rx("odo_|odm|_vin|vin_|kilometer|wegstrecke|v_signal|druckfreien_kompressoranlauf|can_(in|out)|entwicklung|production|fabrik|kombi_einlernen|" +
            "default|flash|_crc|signature|check_routine|erase|eeprom|loeschen|clear_|histor|fbs|fahrberechtigung|transport|seriennummer|restore|personal|hochvolt|hybrid|energmanag|airbag|zuendpille|gurtstraff|servicespeicher|assyst|" +
            "datum|uhrzeit|kanalkonfig|applikation|lin_diag|funkempfaenger|nach_crash|histogram|parametrier|" +
            // warnings and protection, dyno and factory modes, power supply, and what can't be put back without measuring
            "gurtwarn|alarm|notlauf|rollenmodus|_eol|produktion|taupunkt|powerfail|leistungselektronik|report_dtc|funkenband|segeln|niedervolt|erstbefuell|adblue|partikelfilter|katheizen|unterdruecken|piezo|als_referenz|" +
            "start_stopp_erw|niveaueichung|sollniveau|niveauregler|entnormier|speicherroutine|vorbelegung|statistikz|globalen_codier|displaymodus|konfig|werkseinst|betriebsmodus|sbc|entkoppl|backup_batt|bordnetzumsch|bremsfluessigkeit|hochdruck|druckabbauventil");

        static readonly Regex Crushing = Rx("niveau|ablass|zsp|sitzverst|kopfst|rollo|heckdeckel|heckklappe|antriebsmotor|kupplung$|zentralverr|fenster|schiebedach|regenschliess|rss_|verdeck|laderaumabd|garagen|normier|oeffnungsanf|schliessanf");
        static readonly Regex Harmless = Rx("licht|lampe|leucht|blinker|sidemarker|fanfare|warnton|gong|summer|zeiger|display|wasch|heizung|luefter|belueft|heckscheibe|daempf");
        static readonly Regex SelfTest = Rx("test|pruefung|ansteuern|messung");
        static readonly Regex Correction = Rx("korrektur|kop_rkaco|esdrkaco");
        static readonly Regex GenericName = Rx("^(io|manual|control)\\b");
        static readonly Regex OffWord = Rx("^(aus|off|stop+|stopp|keine?\\b.*|kein kommando|normal|inaktiv|nein|no|deaktiv.*|reserv.*|none|0)$");

        public static List<ActivationGroup> FindGroups(EcuSlot slot)
        {
            var ecu = slot.Ecu;
            var groups = new List<ActivationGroup>();
            var services = slot.Services.Where(s => s?.RequestBytes != null && s.DiagServiceCode.Count == 0 && IsSwitchOn(s.RequestBytes) && !NotForTesting.IsMatch(s.Qualifier) && !ServiceCategories.IsDestructive(s));
            foreach (var service in services)
            {
                var inputs = service.InputPreparations.Where(p => p != null && p.FieldType == DiagPreparation.InferredDataType.PrepPresentationType
                    && p.PrepPresPoolIndex >= 0 && p.PrepPresPoolIndex < ecu.GlobalPrepPresentations.Count && p.BitPosition + p.SizeInBits <= service.RequestBytes.Length * 8).ToList();
                var masks = inputs.Where(IsMask).ToList();
                var values = inputs.Except(masks).ToList();
                var parts = values.Where(p => !NotForTesting.IsMatch(p.Qualifier)).Select(p => MakePart(p, ecu.GlobalPrepPresentations[p.PrepPresPoolIndex])).Where(p => p != null).ToList();
                if (masks.Count > 0)
                {
                    MatchMasks(parts, values, masks);
                    // without its mask bit the control unit would ignore the value
                    parts.RemoveAll(p => p.Mask is null);
                }
                if (parts.Count == 0)
                {
                    continue;
                }

                // some CBFs list every valve as a command of its own next to one for all of them. They are the same request
                string key = Convert.ToHexString(service.RequestBytes);
                string name = GroupName(service);
                var group = groups.FirstOrDefault(g => g.Key == key && parts.All(p => !g.Parts.Any(o => Overlaps(o.Input, p.Input) && !Same(o.Input, p.Input))));
                if (group is null)
                {
                    string original = Tr.Original(service.Name_CTF);
                    group = new ActivationGroup
                    {
                        Original = string.IsNullOrWhiteSpace(original) ? service.Qualifier : original,
                        Name = name,
                        Template = service.RequestBytes.ToArray(),
                        Stop = StopRequest(service.RequestBytes),
                    };
                    groups.Add(group);
                }
                else if (group.Name != name)
                {
                    // named after its first valve otherwise
                    group.Name = group.Name.Split(": ")[0];
                }
                group.Services.Add(service.Qualifier);
                foreach (var part in parts.Where(p => !group.Parts.Any(o => Same(o.Input, p.Input))))
                {
                    part.Group = group;
                    group.Parts.Add(part);
                }
                group.Risk = (ActivationRisk)Math.Max((int)group.Risk, (int)RiskOf(slot, $"{service.Qualifier} {string.Join(" ", parts.Select(p => p.Input.Qualifier))}"));
            }
            foreach (var group in groups.Where(g => g.Parts.Count == 1))
            {
                // the only part of a command: its own name is often just "IO control" or a code
                if (group.Parts[0].Original.Contains('_') || !group.Parts[0].Original.Contains(' ') || GenericName.IsMatch(group.Parts[0].Original))
                {
                    group.Parts[0].Name = group.Name;
                }
            }
            return groups.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        // UDS 2F <id> 03 ... and KWP 30 <id> 07 ... take control of an output
        static bool IsSwitchOn(byte[] request) => (request.Length > 4 && request[0] == 0x2F && request[3] == 0x03) || (request.Length > 3 && request[0] == 0x30 && request[2] == 0x07);

        // "return control to the control unit", the same for every output by the standards
        static byte[] StopRequest(byte[] start) => start[0] == 0x2F ? new byte[] { 0x2F, start[1], start[2], 0x00 } : new byte[] { 0x30, start[1], 0x00 };

        static bool IsMask(DiagPreparation p) => p.Qualifier.StartsWith("EM_", StringComparison.OrdinalIgnoreCase);

        static bool Same(DiagPreparation a, DiagPreparation b) => a.BitPosition == b.BitPosition && a.SizeInBits == b.SizeInBits;

        static bool Overlaps(DiagPreparation a, DiagPreparation b) => a.BitPosition < b.BitPosition + b.SizeInBits && b.BitPosition < a.BitPosition + a.SizeInBits;

        // by name, and what is left by order when there is one for each
        static void MatchMasks(List<ActivationPart> parts, List<DiagPreparation> values, List<DiagPreparation> masks)
        {
            var match = new Dictionary<DiagPreparation, DiagPreparation>();
            foreach (var value in values)
            {
                var mask = masks.FirstOrDefault(m => string.Equals(m.Qualifier, "EM_" + value.Qualifier, StringComparison.OrdinalIgnoreCase));
                if (mask != null)
                {
                    match[value] = mask;
                }
            }
            var leftValues = values.Where(v => !match.ContainsKey(v)).OrderBy(v => v.BitPosition).ToList();
            var leftMasks = masks.Except(match.Values).OrderBy(m => m.BitPosition).ToList();
            if (leftValues.Count == 1 && leftMasks.Count == 1)
            {
                match[leftValues[0]] = leftMasks[0];
            }
            foreach (var part in parts)
            {
                part.Mask = match.GetValueOrDefault(part.Input);
            }
        }

        static ActivationPart MakePart(DiagPreparation input, DiagPresentation pres)
        {
            var part = new ActivationPart { Input = input, Original = Tr.Original(input.Name_CTF), Unit = Tr.Original(pres.DisplayedUnit_CTF).Trim() };
            if (string.IsNullOrWhiteSpace(part.Original))
            {
                part.Original = input.Qualifier;
            }
            part.Name = PartName(part.Original);
            DiagPresentation.PresentationTypes type;
            try
            {
                type = pres.GetDataType();
            }
            catch (Exception)
            {
                return null;    // a kind of value the library can't handle yet
            }
            if (type == DiagPresentation.PresentationTypes.PresBasicEnum && pres.BasicEnums.Count > 0)
            {
                part.Choices = pres.BasicEnums.Where(e => e.EnumValue >= 0 && (input.SizeInBits > 30 || e.EnumValue < 1 << input.SizeInBits))
                    .Select(e => (e.EnumValue, Tr.Text(e.EnumName, Tr.Kind.Title))).ToList();
                if (part.Choices.Count == 0)
                {
                    return null;
                }
                part.HasChoice = pres.BasicEnums.Count(e => !OffWord.IsMatch(e.EnumName.Trim())) > 1;
                var on = pres.BasicEnums.FirstOrDefault(e => e.EnumValue > 0 && !OffWord.IsMatch(e.EnumName.Trim()));
                part.Picked = on?.EnumValue ?? part.Choices.Last().value;
                return part;
            }
            // plain numbers without a scale are mostly internal bit patterns, those stay on the commands page
            if (type != DiagPresentation.PresentationTypes.PresScaledDecimal || pres.Scales.Count != 1 || pres.Scales[0].MultiplyFactor == 0)
            {
                return null;
            }
            part.HasChoice = true;
            part.Factor = pres.Scales[0].MultiplyFactor;
            part.Offset = pres.Scales[0].AddConstOffset;
            part.Signed = pres.IsSigned();
            double a = (part.RawLimits.lowest - part.Offset) / part.Factor, b = (part.RawLimits.highest - part.Offset) / part.Factor;
            part.Low = Math.Min(a, b);
            part.High = Math.Max(a, b);
            if (part.Unit == "%" && Correction.IsMatch(part.Original + " " + input.Qualifier + " " + pres.Qualifier))
            {
                // goes both ways, so half open isn't a sensible start
                part.Low = Math.Max(part.Low, -100);
                part.High = Math.Min(part.High, 100);
                part.MustChoose = true;
                part.Picked = 0;
            }
            else if (part.Unit == "%")
            {
                part.Low = Math.Max(part.Low, 0);
                part.High = Math.Min(part.High, 100);
                part.Picked = 50;
            }
            else
            {
                part.MustChoose = true;
            }
            part.Picked = Math.Clamp(part.Picked, part.Low, part.High);
            return part;
        }

        static ActivationRisk RiskOf(EcuSlot slot, string names)
        {
            return slot.RequestId is 0x7E0 or 0x7E1 ? ActivationRisk.Engine
                : Crushing.IsMatch(names) ? ActivationRisk.Crush
                : Harmless.IsMatch(names) ? ActivationRisk.None
                : ActivationRisk.Moves;
        }

        // ---------------------------------------------------------------- procedures

        public static List<Procedure> FindProcedures(EcuSlot slot)
        {
            // what the gearbox forgets can't always be learned again, the 7G-Tronic page offers the safe ones
            if (slot.RequestId == 0x7E1)
            {
                return new List<Procedure>();
            }
            var services = slot.Services.Where(s => s?.RequestBytes != null && s.DiagServiceCode.Count == 0 && s.RequestBytes.Length > 1 && s.RequestBytes[0] == 0x31
                && !NotForTesting.IsMatch(s.Qualifier) && !ServiceCategories.IsDestructive(s)
                && !QuickActions.All.Any(a => a.Start == s.Qualifier && !a.Teach)
                && s.InputPreparations.All(p => p.FieldType != DiagPreparation.InferredDataType.PrepPresentationType)).ToList();
            var result = new List<Procedure>();
            foreach (var same in services.Where(s => slot.Kwp || (s.RequestBytes.Length >= 4 && s.RequestBytes[1] == 0x01)).GroupBy(s => Convert.ToHexString(s.RequestBytes)))
            {
                var first = same.First();
                // "stop" as a routine of its own (engine), it belongs to the one it stops
                if (Rx("stopp?en").IsMatch(first.Qualifier))
                {
                    continue;
                }
                string original = Tr.Original(first.Name_CTF);
                var procedure = new Procedure
                {
                    Original = string.IsNullOrWhiteSpace(original) ? first.Qualifier : original,
                    Name = GroupName(first),
                    Description = Tr.Ctf(first.Description_CTF).Trim(),
                    Start = first.RequestBytes.ToArray(),
                    Stop = StopOf(first, services),
                    IsTest = SelfTest.IsMatch(first.Qualifier) && !Rx("normier|adaption").IsMatch(first.Qualifier),
                    Risk = RiskOf(slot, first.Qualifier),
                    Services = same.ToList(),
                };
                result.Add(procedure);
            }
            return result.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        static byte[] StopOf(DiagService start, List<DiagService> services)
        {
            byte[] request = start.RequestBytes;
            if (request.Length >= 4)
            {
                // UDS: 31 02 with the same routine number
                var stop = services.FirstOrDefault(s => s.RequestBytes.Length >= 4 && s.RequestBytes[1] == 0x02 && s.RequestBytes[2] == request[2] && s.RequestBytes[3] == request[3]);
                if (stop != null)
                {
                    return stop.RequestBytes.ToArray();
                }
            }
            string name = start.Qualifier.Replace("_Start", "");
            return services.FirstOrDefault(s => s != start && Rx("stopp?en").IsMatch(s.Qualifier) && s.Qualifier.StartsWith(name, StringComparison.OrdinalIgnoreCase))?.RequestBytes.ToArray();
        }

        // what a routine answered, in words. Main thread, inside Tr.Use of its CBF
        public static List<string> Results(IEnumerable<DiagService> services, ECU ecu, byte[] response)
        {
            var lines = new List<string>();
            foreach (var service in services)
            {
                foreach (var prep in service.OutputPreparations.SelectMany(p => p).Where(p => p != null && p.PresPoolIndex >= 0 && p.PresPoolIndex < ecu.GlobalPresentations.Count))
                {
                    var source = new VitalCatalog.Source { Service = service, Prep = prep, Pres = ecu.GlobalPresentations[prep.PresPoolIndex], UnitText = Tr.Original(ecu.GlobalPresentations[prep.PresPoolIndex].DisplayedUnit_CTF) };
                    var reading = VitalCatalog.Decode(source, response);
                    if (reading.Error is null)
                    {
                        string value = reading.Number is double n ? $"{VitalCatalog.FormatNumber(n)} {source.UnitText}".Trim() : reading.Text;
                        lines.Add($"{GroupName(service)}: {value}");
                    }
                }
            }
            return lines.Distinct().ToList();
        }

        // ---------------------------------------------------------------- names

        // "Fanfaren: Control" -> "Horn"
        static string GroupName(DiagService service)
        {
            string original = Tr.Original(service.Name_CTF);
            if (string.IsNullOrWhiteSpace(original))
            {
                return Tr.Qualifier(ServiceCategories.StripPrefix(service.Qualifier));
            }
            string shortened = Regex.Replace(original, @":\s*(Control|Ansteuern|Start(en)?\b.*|Stopp?|Request Results.*)?\s*$", "", RegexOptions.IgnoreCase);
            return PartName(shortened);
        }

        // Mercedes' abbreviations in the names of outputs
        static readonly Dictionary<string, string> Abbreviations = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "VL", "front left" }, { "VR", "front right" }, { "HL", "rear left" }, { "HR", "rear right" }, { "VA", "front axle" }, { "HA", "rear axle" },
            { "LI", "left" }, { "RE", "right" }, { "FRA", "turn signal" }, { "NSW", "front fog light" }, { "NSL", "rear fog light" }, { "RFL", "reversing light" },
            { "SL", "tail light" }, { "BL", "brake light" }, { "3BL", "third brake light" }, { "KZL", "license plate light" }, { "SM", "side marker" }, { "HHS", "rear window heater" },
            { "FKS", "rear head restraint" }, { "TKS", "fuel flap lock" }, { "HDFE", "trunk release" }, { "HWISCH", "rear wiper" }, { "IL", "interior light" },
            { "AMB", "ambient light" }, { "FRB", "footwell light" }, { "RR1", "reserve relay" }, { "ZWP", "auxiliary water pump" }, { "WPV", "front washer pump" }, { "WPH", "rear washer pump" },
            { "KUV", "climate switch valve" }, { "KRV", "climate control valve" }, { "FW", "wiper" }, { "RSS", "rain closing" }, { "LV", "seat fore-aft" }, { "NV", "seat tilt" },
            { "KNV", "head restraint tilt" }, { "ZVS", "central locking" }, { "FONDBOX", "rear box" }, { "KL15", "terminal 15" }, { "KL15R", "terminal 15R" }, { "KL58d", "terminal 58d" }, { "ZSP", "reservoir" }, { "SHZ", "seat heater" }, { "SBL", "seat ventilation" }, { "NIVEAUENDSTUFEN", "level valves" },
        };
        // only next to one of those, on their own they mean something else
        static readonly Dictionary<string, string> Directions = new Dictionary<string, string>
        {
            { "L", "left" }, { "R", "right" }, { "vor", "forward" }, { "zurück", "back" }, { "auf", "up" }, { "ab", "down" },
        };
        static readonly HashSet<string> Noise = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "IO", "DIAG", "ST", "LICHT", "CONTROL", "CONTROLL" };

        static string PartName(string original)
        {
            // "L-R vor": the seat's backrest (Lehne)
            original = Regex.Replace(original, "^L-([LR]) ", "Lehne-$1 ");
            original = Regex.Replace(original, "^(Ansteuerung( de[rs])?|IO-Control) ", "", RegexOptions.IgnoreCase);
            var words = original.Split(new[] { ' ', '_', '-' }, StringSplitOptions.RemoveEmptyEntries).ToList();
            bool coded = words.Any(w => Abbreviations.ContainsKey(w) || w == "Lehne");
            if (!coded)
            {
                return Tr.Text(original.Replace('_', ' ').Trim(), Tr.Kind.Title);
            }
            var shown = words.Where(w => !Noise.Contains(w)).Select(w => Abbreviations.TryGetValue(w, out string meaning) || Directions.TryGetValue(w, out meaning) ? meaning : Tr.Text(w, Tr.Kind.Sentence).ToLowerInvariant()).ToList();
            string text = string.Join(" ", shown);
            return text.Length == 0 ? original : char.ToUpperInvariant(text[0]) + text.Substring(1);
        }
    }
}
