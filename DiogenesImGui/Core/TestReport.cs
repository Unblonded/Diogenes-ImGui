using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;

namespace Diogenes
{
    // The quick test result as a web page that can be kept, printed or sent to a workshop
    public static class TestReport
    {
        const string Style = @"
body { font: 15px/1.45 -apple-system, 'Segoe UI', sans-serif; color: #171c22; max-width: 900px; margin: 40px auto; padding: 0 20px; }
h1 { font-size: 26px; margin-bottom: 4px } h2 { font-size: 18px; margin-top: 34px }
p.sub, .dim { color: #5c6673 }
table { border-collapse: collapse; width: 100% } th { text-align: left; font-weight: 600; color: #5c6673 }
th, td { padding: 7px 12px 7px 0; border-bottom: 1px solid #dfe4ea; vertical-align: top }
.code { font-family: ui-monospace, Consolas, monospace; white-space: nowrap }
.bad { color: #c62828 } .warn { color: #a86000 } .good { color: #15804a }
@media print { body { margin: 0; max-width: none } tr { break-inside: avoid } }";

        public static string Html(List<ControlUnit> units, string vin, string adapter, List<(string name, string value)> readings)
        {
            string E(string text) => WebUtility.HtmlEncode(text ?? "");
            var html = new StringBuilder();
            html.Append("<!DOCTYPE html>\n<html lang=\"en\"><head><meta charset=\"utf-8\"><title>Vehicle test report</title><style>").Append(Style).Append("</style></head><body>\n");
            html.Append("<h1>Vehicle test report</h1>\n");
            var tested = units.Max(u => u.Tested);
            html.Append($"<p class=\"sub\">{(vin is null ? "VIN not read" : $"VIN {E(vin)}")}<br>Tested {(tested is DateTime t ? t.ToString("d MMMM yyyy, HH:mm", CultureInfo.InvariantCulture) : "never")}, adapter: {E(adapter ?? "none")}</p>\n");

            html.Append("<h2>Control units</h2>\n<table><tr><th>Control unit</th><th>Address</th><th>Hardware</th><th>Software</th><th>Version</th><th>Result</th></tr>\n");
            foreach (var u in units)
            {
                string result = u.Tested is null ? "<span class=\"dim\">not tested</span>"
                    : u.Error != null ? $"<span class=\"warn\">{E(u.Error)}</span>"
                    : u.FaultCount == 0 ? "<span class=\"good\">no faults</span>"
                    : $"<span class=\"{(u.HasActiveFault ? "bad" : "warn")}\">{u.FaultCount} fault{(u.FaultCount == 1 ? "" : "s")}</span>";
                html.Append($"<tr><td>{E(u.Name)}</td><td class=\"code\">{u.Ids}</td><td class=\"code\">{E(u.HardwareNumber)}</td><td class=\"code\">{E(u.SoftwareNumber)}</td><td class=\"code\">{(u.VariantId >= 0 ? u.VariantId.ToString("X4") : "")}</td><td>{result}</td></tr>\n");
            }
            html.Append("</table>\n");

            foreach (var u in units.Where(u => u.FaultCount > 0))
            {
                html.Append($"<h2>{E(u.Name)}</h2>\n<table><tr><th>Code</th><th>State</th><th>Meaning</th></tr>\n");
                foreach (var f in u.Faults)
                {
                    html.Append($"<tr><td class=\"code\">{E(f.Code)}</td><td class=\"{(f.Active ? "bad" : f.Pending ? "warn" : "dim")}\">{f.State}</td><td>{E(f.Meaning ?? UI.QuickTestPage.NoMeaning(u))}</td></tr>\n");
                }
                html.Append("</table>\n");
            }

            if (readings.Count > 0)
            {
                html.Append("<h2>Readings</h2>\n<table>\n");
                foreach (var (name, value) in readings)
                {
                    html.Append($"<tr><td>{E(name)}</td><td>{E(value)}</td></tr>\n");
                }
                html.Append("</table>\n");
            }
            html.Append("<p class=\"dim\">Made with Diogenes. Fault texts are machine translated where the original is German.</p>\n</body></html>\n");
            return html.ToString();
        }
    }
}
