using System;
using System.Linq;

namespace Diogenes
{
    // What the command line asks for:
    //   DiogenesImGui <file.cbf>    opens a control unit
    //   DiogenesImGui --simulate    connects to the demo car, to look around without a real one
    //   DiogenesImGui --demo        the same with a made-up instrument cluster that has commands and coding
    public class StartOptions
    {
        public string File;
        public bool DemoCar;
        public bool DemoData;

        public static StartOptions Parse(string[] args)
        {
            bool demoData = args.Contains("--demo");
            return new StartOptions
            {
                File = Array.Find(args, a => !a.StartsWith("--")),
                DemoData = demoData,
                DemoCar = demoData || args.Contains("--simulate"),
            };
        }
    }
}
