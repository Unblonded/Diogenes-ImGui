using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using Caesar;
using CaesarConnection.Protocol;
using Diogenes.Translation;

namespace Diogenes
{
    // One block of an ECU's coding (its configuration): reading it, changing single settings, and writing it back.
    // Only writes that the CBF describes completely are allowed. Many engine and gearbox blocks (SCN coding) also
    // need a signature from Mercedes, and guessing at those could leave the car unable to start.
    public class CodingBlock
    {
        public class Setting
        {
            public VCFragment Fragment;
            public VCSubfragment Current;       // null when the car holds a value the CBF doesn't list
            public VCSubfragment Chosen;
            public bool Editable;
            public bool Changed => Chosen != null && Chosen != Current;
        }

        public readonly VCDomain Domain;
        public readonly DiagService ReadService, WriteService;
        public readonly string WhyNotReadable, WhyReadOnly;     // null when it can be
        readonly int ReadOffset;        // where the coding starts in the read answer, in bytes
        readonly int WriteOffset;       // and in the write request

        public byte[] Coding { get; private set; }              // as last read from the car, null before
        public List<Setting> Settings { get; private set; } = new List<Setting>();
        public IEnumerable<Setting> Changes => Settings.Where(s => s.Changed);

        public CodingBlock(VCDomain domain, ECU ecu, ECUVariant variant)
        {
            Domain = domain;
            DiagService Find(string name) => string.IsNullOrEmpty(name) ? null
                : variant?.DiagServices.FirstOrDefault(x => x?.Qualifier == name) ?? ecu.GlobalDiagServices.FirstOrDefault(x => x?.Qualifier == name);
            ReadService = Find(domain.ReadServiceName);
            WriteService = Find(domain.WriteServiceName);

            WhyNotReadable = CheckRead(out ReadOffset);
            WhyReadOnly = WhyNotReadable ?? CheckWrite(out WriteOffset);
            Settings = domain.VCFragments.Select(f => new Setting { Fragment = f }).ToList();
        }

        string CheckRead(out int offset)
        {
            offset = 0;
            if (ReadService is null)
            {
                return "The CBF has no command for reading this block.";
            }
            if (ReadService.DiagServiceCode.Count > 0 || ReadService.RequestBytes is null || ReadService.RequestBytes.Length == 0)
            {
                return "This block is read by a script, which isn't supported.";
            }
            var output = ReadService.OutputPreparations.SelectMany(x => x).FirstOrDefault(p => p.SizeInBits >= Domain.DumpSize * 8 && p.BitPosition % 8 == 0);
            if (Domain.DumpSize <= 0 || output is null)
            {
                return "The CBF doesn't say where the coding is in the answer.";
            }
            offset = output.BitPosition / 8;
            return null;
        }

        string CheckWrite(out int offset)
        {
            offset = 0;
            if (WriteService is null)
            {
                return "The CBF has no command for writing this block.";
            }
            if (WriteService.DiagServiceCode.Count > 0)
            {
                return "This block is written by a script, which isn't supported.";
            }
            byte[] request = WriteService.RequestBytes ?? Array.Empty<byte>();
            var inputs = WriteService.InputPreparations.Where(p => p.SizeInBits == Domain.DumpSize * 8 && p.BitPosition % 8 == 0).ToList();
            if (inputs.Count != 1)
            {
                return "The write command doesn't take this block as one piece.";
            }
            offset = inputs[0].BitPosition / 8;
            if (offset + Domain.DumpSize != request.Length)
            {
                return "The write command needs extra bytes after the coding, probably a signature (SCN) that only Mercedes can issue.";
            }
            // 2E FF FF and the like are placeholders a script would fill in
            if (request.Length < 3 || !(request[0] is 0x2E or 0x3B) || (request[0] == 0x2E && request[1] == 0xFF && request[2] == 0xFF))
            {
                return "The write command isn't a plain write.";
            }
            // reading and writing have to talk about the same block
            int idBytes = request[0] == 0x2E ? 2 : 1;
            if (offset != idBytes + 1 || ReadOffset != idBytes + 1 || !ReadService.RequestBytes.Skip(1).Take(idBytes).SequenceEqual(request.Skip(1).Take(idBytes)))
            {
                return "Reading and writing use different addresses in the control unit.";
            }
            return null;
        }

        static byte[] Send(BaseProtocol channel, byte[] request, string what)
        {
            byte[] response = channel?.Send(request, true) ?? throw new Exception("Not connected");
            if (response.Length == 0)
            {
                throw new Exception($"The control unit didn't answer while {what}.");
            }
            if (response[0] == 0x7F)
            {
                throw new Exception($"The control unit refused {what}: {ServiceCategories.NegativeResponseMeaning(response.Length > 2 ? response[2] : (byte)0)}.");
            }
            return response;
        }

        // background thread, throws with a readable reason
        public byte[] ReadFrom(BaseProtocol channel)
        {
            if (WhyNotReadable != null)
            {
                throw new Exception(WhyNotReadable);
            }
            byte[] response = Send(channel, ReadService.RequestBytes, "reading the coding");
            if (response.Length < ReadOffset + Domain.DumpSize)
            {
                throw new Exception($"The answer is too short for this block: {response.Length - ReadOffset} bytes instead of {Domain.DumpSize}. The CBF may be for a different version.");
            }
            return response.Skip(ReadOffset).Take(Domain.DumpSize).ToArray();
        }

        // main thread, after ReadFrom. Also forgets any changes that weren't written
        public void Load(byte[] coding)
        {
            Coding = coding;
            foreach (var s in Settings)
            {
                var f = s.Fragment;
                bool inside = coding != null && f.BitLength > 0 && f.ByteBitPos >= 0 && f.ByteBitPos + f.BitLength <= coding.Length * 8;
                s.Current = inside ? f.GetSubfragmentConfiguration(coding) : null;
                s.Chosen = s.Current;
                // an unlisted value means this CBF doesn't fully understand the setting, so leave it alone
                s.Editable = s.Current != null && WhyReadOnly is null && f.Subfragments.Count > 1;
            }
        }

        // the coding with the chosen settings applied
        public byte[] WithChanges()
        {
            byte[] result = Coding.ToArray();
            foreach (var s in Changes)
            {
                result = s.Fragment.SetSubfragmentConfiguration(result, s.Chosen);
            }
            return result;
        }

        // Writes new coding and checks it. The backup is saved before anything is sent. Background thread, throws with
        // a readable reason. expected is what the car should still hold, so nothing changed since it was read is lost
        public void WriteTo(BaseProtocol channel, byte[] expected, byte[] coding, string backupPath, Backup backup)
        {
            if (WhyReadOnly != null)
            {
                throw new Exception(WhyReadOnly);
            }
            if (coding.Length != Domain.DumpSize)
            {
                throw new Exception($"This block is {Domain.DumpSize} bytes long, not {coding.Length}.");
            }
            byte[] before = ReadFrom(channel);
            if (!before.SequenceEqual(expected))
            {
                throw new Exception("The coding in the car changed since it was read. Nothing was written, read it again first.");
            }
            backup.Coding = Convert.ToHexString(before);
            backup.Save(backupPath);

            byte[] request = WriteService.RequestBytes.ToArray();
            coding.CopyTo(request, WriteOffset);
            Send(channel, request, "writing the coding");

            byte[] after = ReadFrom(channel);
            if (!after.SequenceEqual(coding))
            {
                throw new Exception($"The control unit accepted the coding but now holds something else:\n{Convert.ToHexString(after)}\nThe old coding is saved in {backupPath}.");
            }
        }

        // a coding block saved to a file, so it can be put back
        public class Backup
        {
            public string Ecu { get; set; }
            public string Version { get; set; }
            public string Vin { get; set; }
            public string Block { get; set; }
            public string Time { get; set; }
            public string Coding { get; set; }

            public static string Folder => Path.Combine(AppSettings.SettingsFolder, "coding-backups");

            public static string NewPath(string ecu, string block)
            {
                string name = string.Concat($"{ecu}_{block}_{DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture)}.json".Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
                return Path.Combine(Folder, name);
            }

            public void Save(string path)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            }

            public static Backup Open(string path) => JsonSerializer.Deserialize<Backup>(File.ReadAllText(path));
        }
    }
}
