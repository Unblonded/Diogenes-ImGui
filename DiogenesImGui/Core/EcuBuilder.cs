using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Caesar;

namespace Diogenes
{
    // Builds an ECU description in memory from the same classes a CBF file is read into, so the rest of the
    // app can use it like one. Used by the demo ECU and by the built-in definitions that need no CBF.
    public class EcuBuilder
    {
        public readonly List<string> Strings = new List<string>();

        public int S(string text)
        {
            Strings.Add(text);
            return Strings.Count - 1;
        }

        public DiagPresentation Pres(string qualifier, string description, string unit = "")
        {
            return new DiagPresentation
            {
                Qualifier = qualifier,
                Description_CTF = S(description),
                DisplayedUnit_CTF = S(unit),
                Description2_CTF = -1,
                Unk14 = -1,
                ScaleTableOffset = -1,
                BasicEnumOffset = -1,
                Unk17 = -1,
                Unk19 = -1,
                Unk22 = -1,
                InternalDataType = -1,
                TypeLength_1A = 1,
                Type_1C = 0,
            };
        }

        public DiagPresentation EnumPres(string qualifier, string description, params (int value, string name)[] options)
        {
            var pres = Pres(qualifier, description);
            foreach (var (value, name) in options)
            {
                var e = (BasicEnum)RuntimeHelpers.GetUninitializedObject(typeof(BasicEnum));
                e.EnumValue = value;
                e.EnumName = name;
                e.EnumName_CTF = S(name);
                pres.BasicEnums.Add(e);
            }
            pres.BasicEnumCount = options.Length;
            return pres;
        }

        public DiagPresentation ScaledPres(string qualifier, string description, string unit, float factor, float offset)
        {
            var pres = Pres(qualifier, description, unit);
            pres.Unk14 = 0;
            pres.Scales.Add(new Scale { MultiplyFactor = factor, AddConstOffset = offset, EnumDescription = S(description) });
            pres.ScaleCount = 1;
            return pres;
        }

        public DiagPresentation UIntPres(string qualifier, string description, string unit = "")
        {
            var pres = Pres(qualifier, description, unit);
            pres.InternalDataType = 5;
            return pres;
        }

        public DiagPresentation StringPres(string qualifier, string description)
        {
            var pres = Pres(qualifier, description);
            pres.InternalDataType = 6;
            return pres;
        }

        public DiagPreparation Prep(string qualifier, string name, int bitPosition, int sizeInBits, int presIndex, bool input, byte[] defaultValue = null)
        {
            var bits = new BitArray(sizeInBits);
            if (defaultValue != null)
            {
                BitArrayExtension.CopyBitsClamped(bits, new BitArray(defaultValue));
            }
            return new DiagPreparation
            {
                Qualifier = qualifier,
                Name_CTF = name is null ? -1 : S(name),
                BitPosition = bitPosition,
                SizeInBits = sizeInBits,
                FieldType = input ? DiagPreparation.InferredDataType.PrepPresentationType : DiagPreparation.InferredDataType.NativePresentationType,
                PrepPresPoolIndex = input ? presIndex : -1,
                PresPoolIndex = input ? -1 : presIndex,
                Dump = defaultValue ?? new byte[(sizeInBits + 7) / 8],
                Content = bits,
            };
        }

        public DiagService Service(string qualifier, string name, string description, DiagService.ServiceType type, byte[] request)
        {
            return new DiagService
            {
                Qualifier = qualifier,
                Name_CTF = name is null ? -1 : S(name),
                Description_CTF = description is null ? -1 : S(description),
                DataClass_ServiceType = (ushort)type,
                RequestBytes = request,
            };
        }

        // wraps the finished ECU in a container, language is what the texts are written in
        public CaesarContainer Finish(ECU ecu, string language)
        {
            var container = new CaesarContainer();
            container.CaesarCTFHeader = new CTFHeader { CtfLanguages = new List<CTFLanguage> { new CTFLanguage { Qualifier = language, StringEntries = Strings } } };
            container.CaesarECUs.Add(ecu);
            ecu.Restore(container.CaesarCTFHeader.CtfLanguages[0], container);
            return container;
        }
    }
}
