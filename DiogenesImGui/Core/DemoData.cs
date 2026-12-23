using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Caesar;

namespace Diogenes
{
    // A small made-up ECU with German texts, built from the library's own classes.
    // Started with "DiogenesImGui --demo" to try the interface (and its translation) without a real CBF file.
    public static class DemoData
    {
        public static CaesarContainer Create()
        {
            var b = new EcuBuilder();
            var ecu = new ECU
            {
                Qualifier = "DEMO_KI",
                EcuName_CTF = -1,
                EcuDescription_CTF = b.S("Kombiinstrument (Demo, keine echten Daten)"),
            };

            // presentations
            ecu.GlobalPresentations.Add(b.StringPres("PRES_FIN", "Fahrzeugidentifizierungsnummer"));                                    // 0
            ecu.GlobalPresentations.Add(b.ScaledPres("PRES_KM", "Kilometerstand", "km", 1f, 0f));                                         // 1
            ecu.GlobalPresentations.Add(b.ScaledPres("PRES_SPANNUNG", "Versorgungsspannung", "V", 0.1f, 0f));                              // 2
            ecu.GlobalPresentations.Add(b.EnumPres("PRES_TUER", "Zustand Fahrertür", (0, "geschlossen"), (1, "geöffnet")));               // 3
            ecu.GlobalPresentations.Add(b.ScaledPres("PRES_AUSSENTEMP", "Außentemperatur", "°C", 0.5f, -40f));                           // 4

            ecu.GlobalPrepPresentations.Add(b.EnumPres("PREP_LAMPE", "Leuchte", (0, "Abblendlicht links"), (1, "Abblendlicht rechts"), (2, "Nebelscheinwerfer"), (3, "Blinker links")));  // 0
            ecu.GlobalPrepPresentations.Add(b.EnumPres("PREP_EINAUS", "Ein/Aus", (0, "Aus"), (1, "Ein")));                                // 1
            ecu.GlobalPrepPresentations.Add(b.ScaledPres("PREP_INTERVALL", "Wartungsintervall", "km", 100f, 0f));                         // 2
            ecu.GlobalPrepPresentations.Add(b.UIntPres("PREP_DAUER", "Dauer", "s"));                                                     // 3

            var services = new List<DiagService>();

            var vin = b.Service("DT_STO_Fahrzeugidentnummer", "Fahrzeugidentnummer lesen", "Liest die im Steuergerät gespeicherte Fahrgestellnummer aus.", DiagService.ServiceType.StoredData, new byte[] { 0x22, 0xF1, 0x90 });
            vin.OutputPreparations.Add(new List<DiagPreparation> { b.Prep("FIN", null, 24, 17 * 8, 0, false) });
            services.Add(vin);

            var km = b.Service("DT_Kilometerstand", "Kilometerstand lesen", null, DiagService.ServiceType.Data, new byte[] { 0x22, 0x01, 0x02 });
            km.OutputPreparations.Add(new List<DiagPreparation> { b.Prep("KM", null, 24, 24, 1, false) });
            services.Add(km);

            var status = b.Service("DT_Status_Fahrzeug", "Fahrzeugzustand lesen", "Spannung, Türen und Außentemperatur", DiagService.ServiceType.Data, new byte[] { 0x22, 0x01, 0x10 });
            status.OutputPreparations.Add(new List<DiagPreparation>
            {
                b.Prep("Spannung", null, 24, 8, 2, false),
                b.Prep("Tuer_FA", null, 32, 8, 3, false),
                b.Prep("Aussentemperatur", null, 40, 8, 4, false),
            });
            services.Add(status);

            var lamp = b.Service("IOC_Leuchtenansteuerung", "Leuchte ansteuern", "Schaltet eine Leuchte für den Test ein oder aus.", DiagService.ServiceType.IoControl, new byte[] { 0x2F, 0x02, 0x00, 0x00, 0x00 });
            lamp.InputPreparations.Add(b.Prep("Leuchte", "Leuchte", 24, 8, 0, true));
            lamp.InputPreparations.Add(b.Prep("Zustand", "Zustand", 32, 8, 1, true));
            lamp.InputPreparationPresentations.AddRange(lamp.InputPreparations);
            services.Add(lamp);

            var interval = b.Service("DL_Wartungsintervall_schreiben", "Wartungsintervall schreiben", "Ändert das Serviceintervall im Kombiinstrument.", DiagService.ServiceType.Download, new byte[] { 0x2E, 0x01, 0x20, 0x00, 0x96 });
            interval.InputPreparations.Add(b.Prep("Intervall", "Wartungsintervall", 24, 16, 2, true, new byte[] { 0x00, 0x96 }));
            interval.InputPreparationPresentations.AddRange(interval.InputPreparations);
            services.Add(interval);

            services.Add(b.Service("FN_Fehlerspeicher_loeschen", "Fehlerspeicher löschen", "Löscht alle gespeicherten Fehler.", DiagService.ServiceType.DiagnosticFunction, new byte[] { 0x14, 0xFF, 0xFF, 0xFF }));
            services.Add(b.Service("SES_Erweiterte_Diagnosesitzung", "Erweiterte Diagnosesitzung starten", null, DiagService.ServiceType.Session, new byte[] { 0x10, 0x03 }));
            services.Add(b.Service("SEC_SecurityAccess_RequestSeed", null, null, DiagService.ServiceType.DiagnosticFunction, new byte[] { 0x27, 0x01 }));
            services.Add(b.Service("RT_Lenkwinkelsensor_Kalibrierung", "Lenkwinkelsensor kalibrieren", "Nur bei Stillstand und geradeaus stehenden Rädern durchführen.", DiagService.ServiceType.Routine, new byte[] { 0x31, 0x01, 0x02, 0x01 }));
            services.Add(b.Service("DT_Memory_nur_Entwicklung_Length", null, null, DiagService.ServiceType.Data, new byte[] { 0x22, 0xEF, 0x00 }));

            var readCoding = b.Service("RVC_Grundcodierung_Lesen", "Grundcodierung lesen", null, DiagService.ServiceType.VariantCodingRead, new byte[] { 0x22, 0x02, 0x00 });
            readCoding.OutputPreparations.Add(new List<DiagPreparation> { b.Prep("Codierung", null, 24, 32, -1, false) });
            services.Add(readCoding);
            var writeCoding = b.Service("WVC_Grundcodierung_Schreiben", "Grundcodierung schreiben", null, DiagService.ServiceType.VariantCodingWrite, new byte[] { 0x2E, 0x02, 0x00, 0, 0, 0, 0 });
            writeCoding.InputPreparations.Add(b.Prep("Codierung", "Codierung", 24, 32, -1, true));
            services.Add(writeCoding);

            ecu.GlobalDiagServices.AddRange(services);

            // coding
            var domain = new VCDomain
            {
                Qualifier = "CODING_KI",
                Name_CTF = b.S("Grundcodierung Kombiinstrument"),
                Description_CTF = -1,
                ReadServiceName = "RVC_Grundcodierung_Lesen",
                WriteServiceName = "WVC_Grundcodierung_Schreiben",
                DumpSize = 4,
            };
            VCFragment Fragment(string qualifier, string name, int bitPos, int bitLength, params (byte value, string option)[] options)
            {
                var f = new VCFragment { Qualifier = qualifier, Name_CTF = b.S(name), Description_CTF = -1, ByteBitPos = bitPos, BitLength = bitLength };
                foreach (var (value, option) in options)
                {
                    f.Subfragments.Add(new VCSubfragment { Name_CTF = -1, Description_CTF = b.S(option), Dump = new[] { value } });
                }
                return f;
            }
            domain.VCFragments.Add(Fragment("Laendervariante", "Länderversion", 0, 8, (0, "Europa"), (1, "USA"), (2, "Japan"), (3, "Rest der Welt")));
            domain.VCFragments.Add(Fragment("Tagfahrlicht", "Tagfahrlicht", 8, 1, (0, "nicht aktiv"), (1, "aktiv")));
            domain.VCFragments.Add(Fragment("Anhaengerkupplung", "Anhängerkupplung", 9, 1, (0, "nicht verbaut"), (1, "verbaut")));
            domain.VCFragments.Add(Fragment("Einheit", "Einheit Wegstrecke", 10, 1, (0, "Kilometer"), (1, "Meilen")));
            domain.VCFragments.Add(Fragment("Sprache", "Sprache Anzeige", 16, 8, (0, "Deutsch"), (1, "Englisch"), (2, "Französisch")));
            ecu.GlobalVCDs.Add(domain);

            // fault codes
            void Dtc(string code, string text) => ecu.GlobalDTCs.Add(new DTC { Qualifier = code, Description_CTF = b.S(text), Reference_CTF = -1 });
            Dtc("B1000", "Steuergerät ist defekt");
            Dtc("B1001", "Versorgungsspannung zu niedrig");
            Dtc("B1002", "Versorgungsspannung zu hoch");
            Dtc("B1203", "Außentemperaturfühler: Kurzschluss nach Masse");
            Dtc("B1204", "Außentemperaturfühler: Unterbrechung");
            Dtc("U0100", "Keine Kommunikation mit Motorsteuerung");
            Dtc("U0155", "CAN-Botschaft vom Kombiinstrument fehlt");
            Dtc("B1A21", "Tankfüllstandsgeber: Signal unplausibel");

            // connection
            var subtype = new ECUInterfaceSubtype { Qualifier = "HSCAN_UDS_500", Name_CTF = -1, Description_CTF = -1, ParentInterfaceIndex = 0, PhysicalProtocolRaw = (int)ECUInterfaceSubtype.PhysicalProtocolType.HSCAN };
            foreach (var kv in BuiltInEcus.ComParams(0x60A, 0x481))
            {
                subtype.CommunicationParameters.Add(new ComParameter { ParamName = kv.Key, ComParamValue = kv.Value });
            }
            ecu.ECUInterfaceSubtypes.Add(subtype);
            ecu.ECUInterfaces.Add(new ECUInterface { Qualifier = "UDS", Name_CTF = -1, Description_CTF = -1 });

            // two versions of the same ECU
            var variantA = new ECUVariant { Qualifier = "KI_DEMO_Version_A", VariantPatterns = new List<ECUVariantPattern> { new ECUVariantPattern { UdsVendorID = 0x1307 } }, Name_CTF = b.S("Kombiinstrument Softwarestand 12/2019"), Description_CTF = -1 };
            variantA.DiagServices = services.ToArray();
            variantA.VCDomains.Add(domain);
            variantA.DTCs = ecu.GlobalDTCs.ToArray();
            variantA.ParentECU = ecu;

            var container = b.Finish(ecu, "Deutsch");

            // added after Restore, which would otherwise rebuild the variant's lists from file offsets
            ecu.ECUVariants.Add(variantA);
            return container;
        }
    }
}
