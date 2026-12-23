using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Caesar;
using CaesarConnection.ComParam;
using CaesarConnection.Protocol;

namespace Diogenes
{
    // One control unit the app can talk to: the main CBF (shared with the other tabs) or an extra CBF
    // loaded so the Vitals tab can read more of the car at once, e.g. engine + transmission.
    // Extra ECUs share the adapter's connection with the main one.
    public class EcuSlot
    {
        static DiogenesSharedContext Ctx => DiogenesSharedContext.Singleton;

        public readonly bool IsPrimary;
        public readonly string Path;
        readonly CaesarContainer OwnContainer;
        BaseProtocol OwnChannel;
        ECUVariant OwnVariant;

        // why the last connection attempt failed, null when fine
        public string Error;

        public CaesarContainer Container => IsPrimary ? Ctx.PrimaryContainer : OwnContainer;
        public ECU Ecu => Container.CaesarECUs[0];
        public BaseProtocol Channel => IsPrimary ? Ctx.Channel : OwnChannel;
        public ECUVariant Variant => IsPrimary ? Ctx.PrimaryVariant : OwnVariant;
        public bool Connected => Channel != null;
        public string Name => Ecu.Qualifier;
        public bool IsBuiltIn => BuiltInEcus.IsBuiltIn(Path);

        // Which of the CBF's connections to use. Body control units often list the car's inner bus first (125 kbit/s), but
        // the OBD port only leads to the diagnosis bus with 500 kbit/s, and the gateway passes requests on from there
        public static ECUInterfaceSubtype BestInterface(ECU ecu) =>
            ecu.ECUInterfaceSubtypes.FirstOrDefault(i => i.CommunicationParameters.Any(p => p.ParamName == CP.BAUDRATE && p.ComParamValue == 500000))
            ?? ecu.ECUInterfaceSubtypes.FirstOrDefault();

        // CAN ids and protocol of that connection
        public int RequestId => FirstParam(CP.REQUEST_CANIDENTIFIER);
        public int ResponseId => FirstParam(CP.RESPONSE_CANIDENTIFIER);
        public bool Kwp => BestInterface(Ecu) is ECUInterfaceSubtype i && Ecu.ECUInterfaces[i.ParentInterfaceIndex].Qualifier == "KW2C3PE";

        int FirstParam(string name) => BestInterface(Ecu)?.CommunicationParameters.FirstOrDefault(p => p.ParamName == name)?.ComParamValue ?? 0;

        // engine readings the car said it has, null when unknown (see BuiltInEcus.ReadSupportedPids)
        public HashSet<int> SupportedPids;

        public IEnumerable<DiagService> Services => Variant != null ? Variant.DiagServices : Ecu.GlobalDiagServices.Where(s => BuiltInEcus.IsSupported(s, SupportedPids));

        public List<DTC> Codes => (Variant != null && Variant.DTCs.Length > 0 ? Variant.DTCs : Ecu.GlobalDTCs.ToArray())
            .Where(x => x != null).ToList();

        EcuSlot(bool primary, string path, CaesarContainer container)
        {
            IsPrimary = primary;
            Path = path;
            OwnContainer = container;
        }

        public static EcuSlot ForPrimary(string path) => new EcuSlot(true, path, null);

        public static EcuSlot Load(string path)
        {
            if (BuiltInEcus.IsBuiltIn(path))
            {
                return new EcuSlot(false, path, BuiltInEcus.Create(path));
            }
            byte[] bytes = File.ReadAllBytes(path);
            if (!CaesarContainer.VerifyChecksum(bytes, out _))
            {
                throw new Exception("This file failed its checksum test, so it is probably damaged or not a CBF file.");
            }
            return new EcuSlot(false, path, new CaesarContainer(bytes));
        }

        // CBF connection values for an interface, with the hand-tuned overrides some ECUs need
        public static Dictionary<string, int> ComParamsFor(ECU ecu, ECUInterfaceSubtype iface)
        {
            var comParams = iface.CommunicationParameters.ToDictionary(t => t.ParamName, t => t.ComParamValue);
            foreach (var quirk in ComParamQuirks.GetQuirksForTarget(ecu.Qualifier, iface.Qualifier))
            {
                comParams[quirk.Key] = quirk.Value;
            }
            return comParams;
        }

        public static ECUVariant IdentifyVariant(BaseProtocol channel, ECU ecu)
        {
            int variantId = channel.GetEcuVariant();
            return ecu.ECUVariants.FirstOrDefault(v => v.VariantPatterns.Any(p => (p.VariantID & 0xFFFF) == variantId));
        }

        // any answer counts, even a refusal. Background thread
        public static bool Answers(BaseProtocol channel)
        {
            // functional addressing asks every ECU at once, there is no single answer to wait for
            return channel.EcuIsFunctional() || channel.Send(channel is KW2C3PE ? new byte[] { 0x3E, 0x01 } : new byte[] { 0x3E, 0x00 }).Length > 0;
        }

        // extra ECUs only, runs on a background thread
        public void Connect(CaesarConnection.Connection connection, TextWriter trace)
        {
            Error = null;
            var iface = BestInterface(Ecu);
            if (iface is null)
            {
                Error = "This CBF file does not list any connection types.";
                return;
            }
            string physicalProtocol = $"{iface.PhysicalProtocol}";
            string diagProtocol = Ecu.ECUInterfaces[iface.ParentInterfaceIndex].Qualifier;
            try
            {
                OwnChannel = connection.OpenChannel(physicalProtocol, diagProtocol, ComParamsFor(Ecu, iface), trace, passive: IsBuiltIn);
            }
            catch (Exception ex)
            {
                OwnChannel = null;
                Error = ex.Message;
                return;
            }
            if (!Answers(OwnChannel))
            {
                Disconnect();
                Error = "no answer";
                return;
            }
            ReadSupportedPids();
            // built-in definitions fit every version
            if (IsBuiltIn)
            {
                return;
            }
            try
            {
                OwnVariant = IdentifyVariant(OwnChannel, Ecu);
            }
            catch (Exception)
            {
                // not fatal: the ECU-wide command list is used instead
                OwnVariant = null;
            }
        }

        // Engines have these next to what their CBF describes, see VitalsTab. Background thread
        public void ReadSupportedPids()
        {
            SupportedPids = null;
            if (RequestId == 0x7E0 && !Kwp && Channel != null)
            {
                SupportedPids = BuiltInEcus.ReadSupportedPids(request => Channel.Send(request));
            }
        }

        public void Disconnect()
        {
            try
            {
                OwnChannel?.Dispose();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error while disconnecting {Name}: {ex.Message}");
            }
            OwnChannel = null;
            OwnVariant = null;
        }
    }
}
