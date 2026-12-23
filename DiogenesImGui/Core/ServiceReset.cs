using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Caesar;
using CaesarConnection.Protocol;
using Diogenes.Translation;

namespace Diogenes
{
    // The service indicator in the instrument cluster (ASSYST PLUS): what is due, what was done, and the reset after a
    // service. The commands come from the cluster's CBF
    public static class ServiceReset
    {
        public const string Id = "Service reset";       // among the actions a CBF provides

        const string ResetCommand = "RT_Gesamtwartung_durchfuehren_ASSYST_PLUS_Starten_Status";
        const string UndoCommand = "RT_Ruecknahme_letzte_Geamtservicebestaetigung_ASSYST_PLUS_Starten_Status";
        const string ValuesPrefix = "DT_Aktuelle_Servicewerte_ASSYST_PLUS_";
        const string HistoryPrefix = "RT_Servicespeicher_lesen_ASSYST_PLUS_Starten_";
        const int MostRecords = 30;

        public class State
        {
            public double? Kilometers, Days, DailyKilometers;
            public string Code;                 // as the car's own menu shows it, like "B4"
            public List<Record> History = new List<Record>();
            public bool CanUndo;
        }

        public class Record
        {
            public double? Mileage, Distance, Days;
            public bool UndoAllowed;
        }

        public static bool IsIn(ECU ecu) => ecu.GlobalDiagServices.Any(s => s?.Qualifier == ResetCommand);

        static DiagService Command(EcuSlot slot, string name) => slot.Services.Concat(slot.Ecu.GlobalDiagServices).FirstOrDefault(s => s?.Qualifier == name);

        // which oils the control unit can note down, in English. Inside Tr.Use of the slot's CBF
        public static List<(int value, string name)> OilTypes(EcuSlot slot)
        {
            var input = Command(slot, ResetCommand)?.InputPreparations.FirstOrDefault(p => p.Qualifier == "Oelsorte");
            return input is null || input.PrepPresPoolIndex < 0 || input.PrepPresPoolIndex >= slot.Ecu.GlobalPrepPresentations.Count ? new List<(int, string)>()
                : slot.Ecu.GlobalPrepPresentations[input.PrepPresPoolIndex].BasicEnums.Select(e => (e.EnumValue, e.EnumValue == 0 ? "Not specified" : e.EnumName.Replace("Ölqualität", "MB").Trim())).ToList();
        }

        // ---------------------------------------------------------------- background thread

        public static State Read(EcuSlot slot, BaseProtocol channel)
        {
            var state = new State();
            using (Tr.Use(slot.Container))
            {
                byte[] values = null;
                VitalCatalog.Reading Get(string name)
                {
                    var service = Command(slot, ValuesPrefix + name);
                    if (service is null)
                    {
                        return null;
                    }
                    values ??= channel.Send(service.RequestBytes);
                    return Decode(slot, service, values);
                }
                var kilometers = Get("Kilometer_bis_naechster_Service");
                if (kilometers?.Error != null)
                {
                    throw new Exception($"The instrument cluster didn't return the service data: {kilometers.Error}");
                }
                state.Kilometers = kilometers?.Number;
                state.Days = Get("Zeit_bis_naechster_Service")?.Number;
                state.DailyKilometers = Get("Durchschnittliche_Tageskilometer")?.Number;
                state.Code = Get("Servicecode_2010")?.Text?.Trim();

                var mileage = Command(slot, HistoryPrefix + "Kilometerstand");
                for (int number = 1; mileage != null && number <= MostRecords; number++)
                {
                    byte[] request = mileage.RequestBytes.ToArray();
                    request[^1] = (byte)number;
                    byte[] answer = channel.Send(request);
                    VitalCatalog.Reading Field(string name) => Command(slot, HistoryPrefix + name) is DiagService s ? Decode(slot, s, answer) : null;
                    var record = new Record { Mileage = Field("Kilometerstand")?.Number, Distance = Field("reale_Laufstrecke")?.Number, Days = Field("reale_Laufzeit")?.Number };
                    // refused or an empty slot: that was the last one
                    if (record.Mileage is null or <= 0 or >= 0xFFFFFF)
                    {
                        break;
                    }
                    record.UndoAllowed = Bit(slot, Command(slot, HistoryPrefix + "Serviceruecknahme"), answer) == 1;
                    state.History.Add(record);
                }
                state.CanUndo = Command(slot, UndoCommand) != null && state.History.Any(r => r.UndoAllowed);
            }
            return state;
        }

        // The field for the workshop tester's serial number stays 0, this isn't one
        public static byte[] ResetRequest(EcuSlot slot, int oilType)
        {
            var service = Command(slot, ResetCommand) ?? throw new Exception("This instrument cluster doesn't have that function.");
            byte[] request = service.RequestBytes.ToArray();
            var oil = service.InputPreparations.FirstOrDefault(p => p.Qualifier == "Oelsorte");
            if (oil != null)
            {
                var bits = new BitArray(request);
                var value = BitArrayExtension.ToBitArray(oilType, bigEndian: true, bitArraySize: oil.SizeInBits);
                for (int i = 0; i < oil.SizeInBits; i++)
                {
                    bits[oil.BitPosition + i] = value[i];
                }
                request = BitArrayExtension.ToBytes(bits);
            }
            return request;
        }

        public static void Reset(EcuSlot slot, BaseProtocol channel, int oilType) => Run(slot, channel, ResetCommand, ResetRequest(slot, oilType));

        public static void Undo(EcuSlot slot, BaseProtocol channel)
        {
            var service = Command(slot, UndoCommand) ?? throw new Exception("This instrument cluster doesn't have that function.");
            Run(slot, channel, UndoCommand, service.RequestBytes);
        }

        static void Run(EcuSlot slot, BaseProtocol channel, string command, byte[] request)
        {
            byte[] answer = channel.Send(request);
            if (answer.Length == 0)
            {
                throw new Exception("The instrument cluster didn't answer. Read the service data again to see whether it worked.");
            }
            if (answer[0] == 0x7F)
            {
                throw new Exception($"The instrument cluster refused: {ServiceCategories.NegativeResponseMeaning(answer.Length > 2 ? answer[2] : (byte)0)}");
            }
            // it also reports whether it worked, in German
            var service = Command(slot, command);
            var prep = Output(slot, service);
            if (prep != null && new BitArray(answer) is BitArray bits && prep.BitPosition + prep.SizeInBits <= bits.Length)
            {
                using (Tr.Use(slot.Container))
                {
                    string result = slot.Ecu.GlobalPresentations[prep.PresPoolIndex].Interpret(BitArrayExtension.Slice(bits, prep.BitPosition, prep.SizeInBits));
                    if (result.StartsWith("nicht", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new Exception("The instrument cluster reports that it did not work.");
                    }
                }
            }
        }

        static DiagPreparation Output(EcuSlot slot, DiagService service) => service.OutputPreparations.SelectMany(p => p).FirstOrDefault(p => p != null && p.PresPoolIndex >= 0 && p.PresPoolIndex < slot.Ecu.GlobalPresentations.Count);

        static VitalCatalog.Reading Decode(EcuSlot slot, DiagService service, byte[] answer)
        {
            var prep = Output(slot, service);
            return prep is null ? null : VitalCatalog.Decode(new VitalCatalog.Source { Service = service, Prep = prep, Pres = slot.Ecu.GlobalPresentations[prep.PresPoolIndex] }, answer);
        }

        static int Bit(EcuSlot slot, DiagService service, byte[] answer)
        {
            var prep = service is null ? null : Output(slot, service);
            var bits = new BitArray(answer);
            return prep != null && prep.BitPosition < bits.Length && bits[prep.BitPosition] ? 1 : 0;
        }
    }
}
