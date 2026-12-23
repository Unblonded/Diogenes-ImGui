using System;
using System.Collections.Generic;
using System.Linq;
using Caesar;

namespace Diogenes
{
    // Things worth doing with one click, put together from the commands in the CBFs. Which control unit they belong to
    // follows from the CBF that has the command, so they work on every model whose CBF uses the same names.
    public class QuickAction
    {
        public string Id, Section, Label, Note;
        public int Seconds;             // how long it stays on by itself
        public ActivationRisk Risk;
        public bool Teach;              // stores something, belongs on the service page

        // either an output and what to set it to...
        public string Output;
        public (string input, double value)[] Values;
        // ...or a routine with an optional second one that stops it
        public string Start, Stop;

        public string Command => Output ?? Start;
    }

    public static class QuickActions
    {
        const string LevelValves = "IOC_NiveauEndstufen_alle_Ansteuern";
        const string FrontLights = "IOC_Licht_Control";
        const string RearLights = "IOC_Schlussleuchten_Bremsleuchten_Control";

        static QuickAction On(string section, string label, int seconds, ActivationRisk risk, string note, string output, params (string, double)[] values) =>
            new QuickAction { Id = label, Section = section, Label = label, Seconds = seconds, Risk = risk, Note = note, Output = output, Values = values };

        static QuickAction Run(string section, string label, int seconds, ActivationRisk risk, string note, string start, string stop = null, bool teach = false) =>
            new QuickAction { Id = label, Section = section, Label = label, Seconds = seconds, Risk = risk, Note = note, Start = start, Stop = stop, Teach = teach };

        static IEnumerable<QuickAction> Corner(string name, string code)
        {
            string valve = $"Niveauventil_{code}";
            yield return On("Air suspension", $"Lower {name}", 8, ActivationRisk.Crush, "Opens the strut's level valve and the release valve, so its air goes out.", LevelValves, (valve, 1), ("Ablassventil", 1));
            yield return On("Air suspension", $"Raise {name}", 8, ActivationRisk.Crush, "Opens the strut's level valve and runs the compressor.", LevelValves, (valve, 1), ("Kompressorrelais", 1));
        }

        public static readonly QuickAction[] All = new List<QuickAction>
        {
            Run("Trunk", "Open the trunk", 20, ActivationRisk.Crush, "The power trunk lid opens. It may need to be unlocked first.", "RT_Diagnose_Oeffnungsanforderung_Start", "RT_Diagnose_Oeffnungsanforderung_Stopp"),
            Run("Trunk", "Close the trunk", 20, ActivationRisk.Crush, "The power trunk lid closes.", "RT_Diagnose_Schliessanforderung_Start", "RT_Diagnose_Schliessanforderung_Stopp"),
            On("Trunk", "Release the trunk lock", 1, ActivationRisk.Crush, "The same as the trunk button on the key.", "IOC_Zentralverriegelung_Komfortschliessung_oeffnung_Control", ("HDFE_DIAG", 1)),
            On("Trunk", "Trunk warning beeper", 2, ActivationRisk.None, "The sound the lid makes while it moves.", "IOC_Ansteuerung_Digitale_Ausgaenge_Ansteuern", ("Ansteuerung_Warntongeber", 1)),
        }
        .Concat(Corner("front left", "VL")).Concat(Corner("front right", "VR")).Concat(Corner("rear left", "HL")).Concat(Corner("rear right", "HR"))
        .Concat(new[]
        {
            On("Air suspension", "Lower the whole car", 10, ActivationRisk.Crush, "Opens all four level valves and the release valve.", LevelValves, ("Niveauventil_VL", 1), ("Niveauventil_VR", 1), ("Niveauventil_HL", 1), ("Niveauventil_HR", 1), ("Ablassventil", 1)),
            On("Air suspension", "Run the compressor", 5, ActivationRisk.Crush, "With all valves closed, to hear whether it runs.", LevelValves, ("Kompressorrelais", 1)),

            On("Lights", "Low beam", 5, ActivationRisk.None, null, FrontLights, ("Abblendlicht_Links", 1), ("Abblendlicht_Rechts", 1)),
            On("Lights", "High beam", 5, ActivationRisk.None, null, FrontLights, ("Fernlicht_Links", 1), ("Fernlicht_Rechts", 1)),
            On("Lights", "Parking lights", 5, ActivationRisk.None, null, FrontLights, ("Standlicht_Links", 1), ("Standlicht_Rechts", 1)),
            On("Lights", "Daytime running lights", 5, ActivationRisk.None, null, FrontLights, ("Tagfahrlicht_Links", 1), ("Tagfahrlicht_Rechts", 1)),
            On("Lights", "Front turn signals", 5, ActivationRisk.None, null, FrontLights, ("FRA_Vorne_Links", 1), ("FRA_Vorne_Rechts", 1)),
            On("Lights", "Front fog lights", 5, ActivationRisk.None, null, FrontLights, ("NSW_Links", 1), ("NSW_Rechts", 1)),
            On("Lights", "Brake lights", 5, ActivationRisk.None, null, RearLights, ("LICHT_BL_INNEN_LI", 1), ("LICHT_BL_INNEN_RE", 1), ("LICHT_BL_AUSSEN_LI", 1), ("LICHT_BL_AUSSEN_RE", 1), ("LICHT_3BL", 1)),
            On("Lights", "Tail lights", 5, ActivationRisk.None, null, RearLights, ("LICHT_SL_INNEN_LI", 1), ("LICHT_SL_INNEN_RE", 1), ("LICHT_SL_AUSSEN_LI", 1), ("LICHT_SL_AUSSEN_RE", 1)),
            On("Lights", "Reversing lights", 5, ActivationRisk.None, null, "IOC_Nebelschlussleuchten_Rueckfahrleuchten_Control", ("LICHT_RFL_LI", 1), ("LICHT_RFL_RE", 1)),
            On("Lights", "Rear fog lights", 5, ActivationRisk.None, null, "IOC_Nebelschlussleuchten_Rueckfahrleuchten_Control", ("LICHT_NSL_LI", 1), ("LICHT_NSL_RE", 1)),

            On("Body", "Horn", 1, ActivationRisk.None, null, "IOC_Fanfaren_Control", ("FAF_IO", 1)),
            On("Body", "Windshield washer", 2, ActivationRisk.None, null, "IOC_Wascherpumpe_vorn_und_hinten_Control", ("WPV_IO", 1)),
            On("Body", "Headlight washer", 2, ActivationRisk.None, null, "IOC_Scheinwerferreinigungsanlagenpumpe_Control", ("SRA_Ein", 1)),
            On("Body", "Unlock the fuel flap", 1, ActivationRisk.None, null, "IOC_Zentralverriegelung_Komfortschliessung_oeffnung_Control", ("TKS_UNLOCK_DIAG", 1)),
            On("Body", "Lock the fuel flap", 1, ActivationRisk.None, null, "IOC_Zentralverriegelung_Komfortschliessung_oeffnung_Control", ("TKS_LOCK_DIAG", 1)),
            On("Body", "Rear window heater", 10, ActivationRisk.None, null, "IOC_Bereich_Heckscheibe_Control", ("HHS__IO", 1)),
            On("Body", "Front seat heaters", 15, ActivationRisk.None, "Both at level 3.", "IOC_Sitzheizung_Control", ("Control_Option", 0x1101)),

            Run("Instrument cluster", "Gauge sweep", 0, ActivationRisk.None, "All needles go to the end and back.", "RT_Zeigertest_auto_Start", "RT_Zeigertest_auto_Stop"),
            Run("Instrument cluster", "All warning lamps", 6, ActivationRisk.None, null, "RT_Lampentest_alle_Start", "RT_Lampentest_alle_Stop"),
            Run("Instrument cluster", "Chime", 0, ActivationRisk.None, null, "RT_Summertest_Gongtest_Start", "RT_Summertest_Gongtest_Stop"),

            On("Engine", "Radiator fan at 50 %", 10, ActivationRisk.Engine, "Keep hands and clothing away from the fan.", "IOC_Luefter", ("Luefter", 50)),
            On("Engine", "Fuel pump", 5, ActivationRisk.Engine, "With the engine off you can hear it run.", "IOC_Kraftstoffpumpe", ("Kraftstoffpumpe", 1)),
            On("Engine", "Check engine lamp", 5, ActivationRisk.Engine, null, "IOC_Check_Engine_Lamp", ("Systemwarnlampe", 1)),
            On("Engine", "Close the exhaust flaps", 5, ActivationRisk.Engine, "Only on cars that have them.", "IOC_Abgasklappe", ("Abgasklappe", 1)),
            On("Engine", "Charge air coolant pump", 10, ActivationRisk.Engine, null, "IOC_Ladeluftkuehlmittelpumpe", ("Relais_Ladeluftkuehlmittelpumpe", 1)),

            Run("Engine", "Teach in the throttle", 0, ActivationRisk.Engine, "After cleaning or replacing the throttle body. Ignition on, engine off.", "RT_Drosselklappenadaption_Start", teach: true),
            Run("Engine", "Reset the fuel mixture adaptation", 0, ActivationRisk.Engine, "After fixing an air leak, injector or sensor. The engine learns again over the next drives.", "RT_Gemischadaptionswerte_loeschen_Start", teach: true),
            Run("Trunk", "Teach in the trunk lid", 30, ActivationRisk.Crush, "Drives the lid through its whole range to learn its end positions, after work on it.", "RT_Automatische_Normierung_Start", "RT_Automatische_Normierung_Stopp", teach: true),
            Run("Air suspension", "Check the suspension's output stages", 0, ActivationRisk.Moves, "The control unit checks its own valve and compressor drivers.", "RT_Endstufenpruefung_durchfuehren_Starten_Ergebnis", teach: true),
        }).ToArray();

        // ids of the ones an ECU has the commands for
        public static List<string> In(ECU ecu)
        {
            var names = ecu.GlobalDiagServices.Where(s => s != null).Select(s => s.Qualifier).ToHashSet();
            return All.Where(a => names.Contains(a.Command)).Select(a => a.Id).Concat(ServiceReset.IsIn(ecu) ? new[] { ServiceReset.Id } : new string[0]).ToList();
        }
    }
}
