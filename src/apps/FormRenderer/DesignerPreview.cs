using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Unison.FormRenderer;

internal static class DesignerPreview
{
    // Build a private in-memory preview. Reuse an existing base call so we never
    // allocate an uninitialized WinForms object or invent base constructor arguments.
    // Fast path patches the raw PE/CLI metadata and IL in place without loading
    // Mono.Cecil; rare layouts (e.g. no parameterless constructor or tiny body)
    // fall back to Cecil.
    internal static byte[] Build(string path, string name, bool surface, bool fixedScale)
    {
        byte[] bytes = File.ReadAllBytes(path);
        if (TryPatchInPlace(bytes, name, surface, fixedScale))
            return bytes;
        return BuildWithCecil(path, bytes.Length, name, surface, fixedScale);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte[] BuildWithCecil(string path, int originalLength, string name, bool surface, bool fixedScale)
    {
        using var output = new MemoryStream((int)Math.Min(originalLength + 4096L, 16 * 1024 * 1024));
        using var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(Path.GetDirectoryName(path)!);
        resolver.AddSearchDirectory(Path.GetDirectoryName(typeof(object).Assembly.Location)!);
        resolver.AddSearchDirectory(Path.GetDirectoryName(typeof(System.Windows.Forms.Control).Assembly.Location)!);
        using var module = ModuleDefinition.ReadModule(path, new ReaderParameters { AssemblyResolver = resolver });
        if (module.Assembly.Name.HasPublicKey || !module.Attributes.HasFlag(ModuleAttributes.ILOnly))
            throw new NotSupportedException("Designer mode requires an unsigned, managed assembly.");
        var type = module.GetType(name.Replace('+', '/')) ?? throw new TypeLoadException(name);
        var initialize = type.Methods.SingleOrDefault(m =>
            m.Name == "InitializeComponent"
            && !m.IsStatic
            && !m.HasParameters
            && !m.HasGenericParameters
            && m.ReturnType.MetadataType == MetadataType.Void
        );
        if (initialize == null)
            throw new NotSupportedException($"{name} does not declare a parameterless InitializeComponent().");
        if (fixedScale)
        {
            foreach (var instruction in initialize.Body.Instructions)
                if (
                    instruction.Operand
                        is MethodReference { Name: "set_AutoScaleMode", DeclaringType.FullName: "System.Windows.Forms.ContainerControl" }
                    && instruction.Previous?.Previous?.OpCode.Code == Code.Ldarg_0
                    && instruction.Previous.OpCode.Code is Code.Ldc_I4_1 or Code.Ldc_I4_2 or Code.Ldc_I4_3
                )
                    instruction.Previous.OpCode = OpCodes.Ldc_I4_0;
        }

        var constructors = type.Methods.Where(m => m.IsConstructor && !m.IsStatic && m.HasBody).ToArray();
        var baseCall = constructors
            .SelectMany(m => m.Body.Instructions)
            .Where(i => i.OpCode == OpCodes.Call)
            .Select(i => i.Operand)
            .OfType<MethodReference>()
            .FirstOrDefault(m => m.Name == ".ctor" && !m.HasParameters && m.DeclaringType.FullName == type.BaseType.FullName);
        if (baseCall == null)
            throw new NotSupportedException($"{name} has no existing parameterless base constructor call.");

        var ctor = constructors.SingleOrDefault(m => !m.HasParameters);
        if (ctor == null)
        {
            ctor = new MethodDefinition(
                ".ctor",
                MethodAttributes.Private | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName | MethodAttributes.HideBySig,
                module.TypeSystem.Void
            );
            type.Methods.Add(ctor);
        }
        ctor.Body = new MethodBody(ctor);
        var il = ctor.Body.GetILProcessor();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, baseCall);
        if (surface)
        {
            ctor.IsPublic = true;
            // The designer hosts a base control. Application OnLoad overrides often
            // access runtime services which the original constructor would supply.
            foreach (
                var method in type.Methods.Where(m =>
                    m.IsVirtual
                    && !m.IsNewSlot
                    && !m.HasOverrides
                    && m.Parameters.Count == 1
                    && (
                        (m.Name is "OnLoad" or "OnVisibleChanged" or "OnGotFocus")
                            && m.Parameters[0].ParameterType.FullName == "System.EventArgs"
                        // Siting can trigger layout before InitializeComponent assigns the fields.
                        || m.Name == "OnLayout" && m.Parameters[0].ParameterType.FullName == "System.Windows.Forms.LayoutEventArgs"
                        // The root never acquired its runtime subscriptions, timers or services.
                        // Let the base control and design host dispose the actual components.
                        || m.Name == "Dispose" && m.Parameters[0].ParameterType.MetadataType == MetadataType.Boolean
                    )
                )
            )
                method.IsNewSlot = true;
        }
        else
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, initialize);
        }
        il.Emit(OpCodes.Ret);
        module.Write(output);
        return output.ToArray();
    }

    private static bool TryPatchInPlace(byte[] pe, string name, bool surface, bool fixedScale)
    {
        if (pe.Length < 128 || pe[0] != (byte)'M' || pe[1] != (byte)'Z')
            return false;
        int peOffset = ReadInt32(pe, 0x3C);
        if (peOffset < 0 || peOffset + 24 > pe.Length || ReadUInt32(pe, peOffset) != 0x00004550u)
            return false;
        int sectionCount = ReadUInt16(pe, peOffset + 6);
        int optHeaderSize = ReadUInt16(pe, peOffset + 20);
        int optOffset = peOffset + 24;
        if (optOffset + optHeaderSize > pe.Length)
            return false;
        ushort magic = ReadUInt16(pe, optOffset);
        int dataDirOffset;
        if (magic == 0x10B) // PE32
            dataDirOffset = optOffset + 96;
        else if (magic == 0x20B) // PE32+
            dataDirOffset = optOffset + 112;
        else
            return false;
        int numRvas = ReadInt32(pe, dataDirOffset - 4);
        if (numRvas <= 14 || dataDirOffset + 15 * 8 > pe.Length)
            return false;
        uint cliRva = ReadUInt32(pe, dataDirOffset + 14 * 8);
        uint cliSize = ReadUInt32(pe, dataDirOffset + 14 * 8 + 4);
        if (cliRva == 0 || cliSize < 72)
            return false;

        int sectionsOffset = optOffset + optHeaderSize;
        if (sectionsOffset + sectionCount * 40 > pe.Length)
            return false;

        int RvaToOffset(uint rva)
        {
            for (int i = 0; i < sectionCount; i++)
            {
                int s = sectionsOffset + i * 40;
                uint vSize = ReadUInt32(pe, s + 8);
                uint vAddr = ReadUInt32(pe, s + 12);
                uint rawSize = ReadUInt32(pe, s + 16);
                uint rawPtr = ReadUInt32(pe, s + 20);
                uint span = Math.Max(vSize, rawSize);
                if (rva >= vAddr && rva < vAddr + span)
                {
                    uint delta = rva - vAddr;
                    if (delta >= rawSize)
                        return -1;
                    int off = (int)(rawPtr + delta);
                    return off >= 0 && off < pe.Length ? off : -1;
                }
            }
            return -1;
        }

        int cliOff = RvaToOffset(cliRva);
        if (cliOff < 0 || cliOff + 72 > pe.Length)
            return false;
        uint metaRva = ReadUInt32(pe, cliOff + 8);
        uint metaSize = ReadUInt32(pe, cliOff + 12);
        uint cliFlags = ReadUInt32(pe, cliOff + 16);
        uint strongNameRva = ReadUInt32(pe, cliOff + 32);
        uint strongNameSize = ReadUInt32(pe, cliOff + 36);
        if ((cliFlags & 0x1u) == 0)
            throw new NotSupportedException("Designer mode requires an unsigned, managed assembly.");

        int metaOff = RvaToOffset(metaRva);
        if (metaOff < 0 || metaOff + 16 > pe.Length || ReadUInt32(pe, metaOff) != 0x424A5342u)
            return false;
        int verLen = ReadInt32(pe, metaOff + 12);
        int pos = metaOff + 16 + verLen;
        if (pos + 4 > pe.Length)
            return false;
        pos += 2; // Flags
        int streamCount = ReadUInt16(pe, pos);
        pos += 2;

        int tablesOff = -1, stringsOff = -1, stringsSize = 0, blobOff = -1, blobSize = 0;
        for (int i = 0; i < streamCount; i++)
        {
            if (pos + 8 > pe.Length)
                return false;
            int sOff = metaOff + ReadInt32(pe, pos);
            int sSize = ReadInt32(pe, pos + 4);
            pos += 8;
            int nameStart = pos;
            while (pos < pe.Length && pe[pos] != 0)
                pos++;
            int nameLen = pos - nameStart;
            pos = (pos + 4) & ~3;
            if (sOff < 0 || sOff + sSize > pe.Length)
                return false;
            if (nameLen == 2 && pe[nameStart] == (byte)'#' && pe[nameStart + 1] == (byte)'~')
                tablesOff = sOff;
            else if (nameLen == 2 && pe[nameStart] == (byte)'#' && pe[nameStart + 1] == (byte)'-')
                return false; // Uncompressed metadata stream: fall back to Cecil.
            else if (nameLen == 8 && BytesEqualAscii(pe, nameStart, "#Strings"))
            {
                stringsOff = sOff;
                stringsSize = sSize;
            }
            else if (nameLen == 5 && BytesEqualAscii(pe, nameStart, "#Blob"))
            {
                blobOff = sOff;
                blobSize = sSize;
            }
        }
        if (tablesOff < 0 || stringsOff < 0 || blobOff < 0 || tablesOff + 24 > pe.Length)
            return false;

        byte heapSizes = pe[tablesOff + 6];
        int strIdx = (heapSizes & 1) != 0 ? 4 : 2;
        int guidIdx = (heapSizes & 2) != 0 ? 4 : 2;
        int blobIdx = (heapSizes & 4) != 0 ? 4 : 2;
        ulong valid = ReadUInt64(pe, tablesOff + 8);
        int cursor = tablesOff + 24;
        var rowCounts = new int[64];
        for (int t = 0; t < 64; t++)
        {
            if (((valid >> t) & 1UL) != 0)
            {
                if (cursor + 4 > pe.Length)
                    return false;
                rowCounts[t] = ReadInt32(pe, cursor);
                cursor += 4;
            }
        }

        int SimpleIdx(int table) => rowCounts[table] < 65536 ? 2 : 4;
        int CodedIdx(int tagBits, params int[] tables)
        {
            int max = 0;
            for (int i = 0; i < tables.Length; i++)
                if (rowCounts[tables[i]] > max)
                    max = rowCounts[tables[i]];
            return max < (1 << (16 - tagBits)) ? 2 : 4;
        }

        int typeDefOrRef = CodedIdx(2, 0x02, 0x01, 0x1B);
        int hasConstant = CodedIdx(2, 0x04, 0x08, 0x17);
        int hasCustomAttr = CodedIdx(5, 0x06, 0x04, 0x01, 0x02, 0x08, 0x09, 0x0A, 0x00, 0x0E, 0x17, 0x14, 0x11, 0x1A, 0x1B, 0x20, 0x23, 0x26, 0x27, 0x28, 0x2A, 0x2C, 0x2B);
        int hasFieldMarshal = CodedIdx(1, 0x04, 0x08);
        int hasDeclSecurity = CodedIdx(2, 0x02, 0x06, 0x20);
        int memberRefParent = CodedIdx(3, 0x02, 0x01, 0x1A, 0x06, 0x1B);
        int hasSemantics = CodedIdx(1, 0x14, 0x17);
        int methodDefOrRef = CodedIdx(1, 0x06, 0x0A);
        int memberForwarded = CodedIdx(1, 0x04, 0x06);
        int implementation = CodedIdx(2, 0x26, 0x23, 0x27);
        int customAttrType = CodedIdx(3, 0x06, 0x0A);
        int resolutionScope = CodedIdx(2, 0x00, 0x1A, 0x23, 0x01);
        int typeOrMethodDef = CodedIdx(1, 0x02, 0x06);

        int fieldIdx = SimpleIdx(0x04);
        int methodIdx = SimpleIdx(0x06);
        int paramIdx = SimpleIdx(0x08);
        int typeDefIdx = SimpleIdx(0x02);
        int eventIdx = SimpleIdx(0x14);
        int propIdx = SimpleIdx(0x17);
        int moduleRefIdx = SimpleIdx(0x1A);
        int asmRefIdx = SimpleIdx(0x23);
        int genericParamIdx = SimpleIdx(0x2A);

        var rowSizes = new int[64];
        rowSizes[0x00] = 2 + strIdx + guidIdx * 3; // Module
        rowSizes[0x01] = resolutionScope + strIdx + strIdx; // TypeRef
        rowSizes[0x02] = 4 + strIdx + strIdx + typeDefOrRef + fieldIdx + methodIdx; // TypeDef
        rowSizes[0x03] = fieldIdx; // FieldPtr
        rowSizes[0x04] = 2 + strIdx + blobIdx; // Field
        rowSizes[0x05] = methodIdx; // MethodPtr
        rowSizes[0x06] = 4 + 2 + 2 + strIdx + blobIdx + paramIdx; // MethodDef
        rowSizes[0x07] = paramIdx; // ParamPtr
        rowSizes[0x08] = 2 + 2 + strIdx; // Param
        rowSizes[0x09] = typeDefIdx + typeDefOrRef; // InterfaceImpl
        rowSizes[0x0A] = memberRefParent + strIdx + blobIdx; // MemberRef
        rowSizes[0x0B] = 2 + hasConstant + blobIdx; // Constant
        rowSizes[0x0C] = hasCustomAttr + customAttrType + blobIdx; // CustomAttribute
        rowSizes[0x0D] = hasFieldMarshal + blobIdx; // FieldMarshal
        rowSizes[0x0E] = 2 + hasDeclSecurity + blobIdx; // DeclSecurity
        rowSizes[0x0F] = 2 + 4 + typeDefIdx; // ClassLayout
        rowSizes[0x10] = 4 + fieldIdx; // FieldLayout
        rowSizes[0x11] = blobIdx; // StandAloneSig
        rowSizes[0x12] = typeDefIdx + eventIdx; // EventMap
        rowSizes[0x13] = eventIdx; // EventPtr
        rowSizes[0x14] = 2 + strIdx + typeDefOrRef; // Event
        rowSizes[0x15] = typeDefIdx + propIdx; // PropertyMap
        rowSizes[0x16] = propIdx; // PropertyPtr
        rowSizes[0x17] = 2 + strIdx + blobIdx; // Property
        rowSizes[0x18] = 2 + methodIdx + hasSemantics; // MethodSemantics
        rowSizes[0x19] = typeDefIdx + methodDefOrRef + methodDefOrRef; // MethodImpl
        rowSizes[0x1A] = strIdx; // ModuleRef
        rowSizes[0x1B] = blobIdx; // TypeSpec
        rowSizes[0x1C] = 2 + memberForwarded + strIdx + moduleRefIdx; // ImplMap
        rowSizes[0x1D] = 4 + fieldIdx; // FieldRVA
        rowSizes[0x1E] = 4 + 4; // ENCLog
        rowSizes[0x1F] = 4; // ENCMap
        rowSizes[0x20] = 4 + 8 + 4 + blobIdx + strIdx + strIdx; // Assembly
        rowSizes[0x21] = 4; // AssemblyProcessor
        rowSizes[0x22] = 12; // AssemblyOS
        rowSizes[0x23] = 8 + 4 + blobIdx + strIdx + strIdx + blobIdx; // AssemblyRef
        rowSizes[0x24] = 4 + asmRefIdx; // AssemblyRefProcessor
        rowSizes[0x25] = 12 + asmRefIdx; // AssemblyRefOS
        rowSizes[0x26] = 4 + strIdx + blobIdx; // File
        rowSizes[0x27] = 4 + 4 + strIdx + strIdx + implementation; // ExportedType
        rowSizes[0x28] = 4 + 4 + strIdx + implementation; // ManifestResource
        rowSizes[0x29] = typeDefIdx + typeDefIdx; // NestedClass
        rowSizes[0x2A] = 2 + 2 + typeOrMethodDef + strIdx; // GenericParam
        rowSizes[0x2B] = methodDefOrRef + blobIdx; // MethodSpec
        rowSizes[0x2C] = genericParamIdx + typeDefOrRef; // GenericParamConstraint

        var tableOff = new int[64];
        for (int t = 0; t < 64; t++)
        {
            tableOff[t] = cursor;
            if (rowCounts[t] > 0)
            {
                if (rowSizes[t] == 0)
                    return false;
                cursor += rowCounts[t] * rowSizes[t];
                if (cursor > pe.Length)
                    return false;
            }
        }

        int ReadIndex(int offset, int size) => size == 2 ? ReadUInt16(pe, offset) : ReadInt32(pe, offset);
        string ReadStr(int strIndex)
        {
            int start = stringsOff + strIndex;
            int end = start;
            int limit = stringsOff + stringsSize;
            while (end < limit && pe[end] != 0)
                end++;
            return Encoding.UTF8.GetString(pe, start, end - start);
        }
        bool StrEquals(int strIndex, string expected)
        {
            int start = stringsOff + strIndex;
            int limit = stringsOff + stringsSize;
            int end = start;
            while (end < limit && pe[end] != 0)
                end++;
            int len = end - start;
            if (len == expected.Length)
            {
                bool ascii = true;
                for (int i = 0; i < len; i++)
                {
                    if (pe[start + i] >= 0x80 || expected[i] >= 0x80)
                    {
                        ascii = false;
                        break;
                    }
                    if (pe[start + i] != (byte)expected[i])
                        return false;
                }
                if (ascii)
                    return true;
            }
            return Encoding.UTF8.GetString(pe, start, len) == expected;
        }
        (int off, int len) ReadBlob(int bIndex)
        {
            int p = blobOff + bIndex;
            int len = ReadCompressedUInt(pe, ref p);
            return (p, len);
        }
        bool IsVoidParameterlessInstanceSig(int bIndex)
        {
            var (off, len) = ReadBlob(bIndex);
            return len == 3 && pe[off] == 0x20 && pe[off + 1] == 0x00 && pe[off + 2] == 0x01;
        }

        // Check unsigned requirement (exact match to Cecil: module.Assembly.Name.HasPublicKey).
        if (rowCounts[0x20] > 0)
        {
            int asmRow = tableOff[0x20];
            int pubKeyIdx = ReadIndex(asmRow + 16, blobIdx);
            var (_, pkLen) = ReadBlob(pubKeyIdx);
            if (pkLen > 0 || (strongNameRva != 0 && strongNameSize != 0))
                throw new NotSupportedException("Designer mode requires an unsigned, managed assembly.");
        }

        // Helpers for TypeDef / TypeRef lookups.
        int TypeDefRow(int rid) => tableOff[0x02] + (rid - 1) * rowSizes[0x02];
        int TypeRefRow(int rid) => tableOff[0x01] + (rid - 1) * rowSizes[0x01];
        int MethodDefRow(int rid) => tableOff[0x06] + (rid - 1) * rowSizes[0x06];
        int MemberRefRow(int rid) => tableOff[0x0A] + (rid - 1) * rowSizes[0x0A];

        int tdNameOff = 4;
        int tdNsOff = 4 + strIdx;
        int tdExtendsOff = 4 + strIdx * 2;
        int tdMethodListOff = 4 + strIdx * 2 + typeDefOrRef + fieldIdx;

        int trNameOff = resolutionScope;
        int trNsOff = resolutionScope + strIdx;

        int mdFlagsOff = 6;
        int mdNameOff = 8;
        int mdSigOff = 8 + strIdx;

        int mrNameOff = memberRefParent;
        int mrSigOff = memberRefParent + strIdx;

        // Locate target TypeDef (supports nested types separated by '+').
        string[] parts = name.Split('+');
        int lastDot = parts[0].LastIndexOf('.');
        string rootNs = lastDot < 0 ? "" : parts[0].Substring(0, lastDot);
        string rootName = lastDot < 0 ? parts[0] : parts[0].Substring(lastDot + 1);
        int targetRid = 0;
        for (int rid = 1; rid <= rowCounts[0x02]; rid++)
        {
            int row = TypeDefRow(rid);
            uint flags = ReadUInt32(pe, row);
            if ((flags & 0x7u) >= 2u) // Nested visibility
                continue;
            if (StrEquals(ReadIndex(row + tdNameOff, strIdx), rootName)
                && StrEquals(ReadIndex(row + tdNsOff, strIdx), rootNs))
            {
                targetRid = rid;
                break;
            }
        }
        for (int p = 1; p < parts.Length && targetRid != 0; p++)
        {
            int found = 0;
            for (int nr = 1; nr <= rowCounts[0x29]; nr++)
            {
                int nRow = tableOff[0x29] + (nr - 1) * rowSizes[0x29];
                int nested = ReadIndex(nRow, typeDefIdx);
                int enclosing = ReadIndex(nRow + typeDefIdx, typeDefIdx);
                if (enclosing == targetRid && StrEquals(ReadIndex(TypeDefRow(nested) + tdNameOff, strIdx), parts[p]))
                {
                    found = nested;
                    break;
                }
            }
            targetRid = found;
        }
        if (targetRid == 0)
            throw new TypeLoadException(name);

        int targetRow = TypeDefRow(targetRid);
        int mStart = ReadIndex(targetRow + tdMethodListOff, methodIdx);
        int mEnd = targetRid < rowCounts[0x02]
            ? ReadIndex(TypeDefRow(targetRid + 1) + tdMethodListOff, methodIdx)
            : rowCounts[0x06] + 1;

        // Find parameterless non-static non-generic void InitializeComponent().
        int initRid = 0;
        for (int rid = mStart; rid < mEnd; rid++)
        {
            int row = MethodDefRow(rid);
            ushort flags = ReadUInt16(pe, row + mdFlagsOff);
            if ((flags & 0x0010) != 0) // Static
                continue;
            if (!StrEquals(ReadIndex(row + mdNameOff, strIdx), "InitializeComponent"))
                continue;
            if (!IsVoidParameterlessInstanceSig(ReadIndex(row + mdSigOff, blobIdx)))
                continue;
            if (initRid != 0)
                return false; // Ambiguous, let Cecil throw the exact same exception.
            initRid = rid;
        }
        if (initRid == 0)
            throw new NotSupportedException($"{name} does not declare a parameterless InitializeComponent().");

        // Resolve full names of TypeDef / TypeRef coded indices (matching Cecil's FullName with '/' for nested).
        string? FullNameOfTypeDef(int rid)
        {
            if (rid <= 0 || rid > rowCounts[0x02])
                return null;
            int row = TypeDefRow(rid);
            uint flags = ReadUInt32(pe, row);
            string nm = ReadStr(ReadIndex(row + tdNameOff, strIdx));
            if ((flags & 0x7u) >= 2u)
            {
                for (int nr = 1; nr <= rowCounts[0x29]; nr++)
                {
                    int nRow = tableOff[0x29] + (nr - 1) * rowSizes[0x29];
                    if (ReadIndex(nRow, typeDefIdx) == rid)
                    {
                        string? enc = FullNameOfTypeDef(ReadIndex(nRow + typeDefIdx, typeDefIdx));
                        return enc == null ? null : enc + "/" + nm;
                    }
                }
                return null;
            }
            string ns = ReadStr(ReadIndex(row + tdNsOff, strIdx));
            return ns.Length == 0 ? nm : ns + "." + nm;
        }

        string? FullNameOfTypeRef(int rid)
        {
            if (rid <= 0 || rid > rowCounts[0x01])
                return null;
            int row = TypeRefRow(rid);
            int scope = ReadIndex(row, resolutionScope);
            string nm = ReadStr(ReadIndex(row + trNameOff, strIdx));
            if ((scope & 0x3) == 3) // Nested in TypeRef
            {
                string? enc = FullNameOfTypeRef(scope >> 2);
                return enc == null ? null : enc + "/" + nm;
            }
            string ns = ReadStr(ReadIndex(row + trNsOff, strIdx));
            return ns.Length == 0 ? nm : ns + "." + nm;
        }

        int extendsCoded = ReadIndex(targetRow + tdExtendsOff, typeDefOrRef);
        int extendsTag = extendsCoded & 0x3;
        int extendsRid = extendsCoded >> 2;
        if (extendsTag == 2) // TypeSpec (generic base class): fall back to Cecil for exact FullName match.
            return false;
        string? baseFullName = extendsTag == 0 ? FullNameOfTypeDef(extendsRid) : FullNameOfTypeRef(extendsRid);
        if (baseFullName == null)
            return false;

        int OwnerTypeDefOfMethod(int mRid)
        {
            int lo = 1, hi = rowCounts[0x02];
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                int start = ReadIndex(TypeDefRow(mid) + tdMethodListOff, methodIdx);
                if (mRid < start)
                    hi = mid - 1;
                else
                    lo = mid + 1;
            }
            return hi;
        }

        bool IsBaseParameterlessCtorToken(uint token)
        {
            uint table = token >> 24;
            int rid = (int)(token & 0x00FFFFFFu);
            if (table == 0x06) // MethodDef
            {
                if (rid <= 0 || rid > rowCounts[0x06])
                    return false;
                int row = MethodDefRow(rid);
                if (!StrEquals(ReadIndex(row + mdNameOff, strIdx), ".ctor"))
                    return false;
                if (!IsVoidParameterlessInstanceSig(ReadIndex(row + mdSigOff, blobIdx)))
                    return false;
                int owner = OwnerTypeDefOfMethod(rid);
                return FullNameOfTypeDef(owner) == baseFullName;
            }
            if (table == 0x0A) // MemberRef
            {
                if (rid <= 0 || rid > rowCounts[0x0A])
                    return false;
                int row = MemberRefRow(rid);
                if (!StrEquals(ReadIndex(row + mrNameOff, strIdx), ".ctor"))
                    return false;
                if (!IsVoidParameterlessInstanceSig(ReadIndex(row + mrSigOff, blobIdx)))
                    return false;
                int parent = ReadIndex(row, memberRefParent);
                int pTag = parent & 0x7;
                int pRid = parent >> 3;
                string? decl = pTag == 0 ? FullNameOfTypeDef(pRid) : pTag == 1 ? FullNameOfTypeRef(pRid) : null;
                return decl == baseFullName;
            }
            return false;
        }

        bool IsSetAutoScaleModeToken(uint token)
        {
            uint table = token >> 24;
            int rid = (int)(token & 0x00FFFFFFu);
            if (table == 0x0A && rid > 0 && rid <= rowCounts[0x0A])
            {
                int row = MemberRefRow(rid);
                if (!StrEquals(ReadIndex(row + mrNameOff, strIdx), "set_AutoScaleMode"))
                    return false;
                int parent = ReadIndex(row, memberRefParent);
                int pTag = parent & 0x7;
                int pRid = parent >> 3;
                string? decl = pTag == 0 ? FullNameOfTypeDef(pRid) : pTag == 1 ? FullNameOfTypeRef(pRid) : null;
                return decl == "System.Windows.Forms.ContainerControl";
            }
            if (table == 0x06 && rid > 0 && rid <= rowCounts[0x06])
            {
                int row = MethodDefRow(rid);
                if (!StrEquals(ReadIndex(row + mdNameOff, strIdx), "set_AutoScaleMode"))
                    return false;
                return FullNameOfTypeDef(OwnerTypeDefOfMethod(rid)) == "System.Windows.Forms.ContainerControl";
            }
            return false;
        }

        // Locate parameterless .ctor and an existing base ..ctor() call.
        int paramlessCtorRid = 0;
        uint baseCtorToken = 0;
        for (int rid = mStart; rid < mEnd; rid++)
        {
            int row = MethodDefRow(rid);
            ushort flags = ReadUInt16(pe, row + mdFlagsOff);
            if ((flags & 0x0010) != 0 || (flags & 0x1800) != 0x1800) // !IsStatic && SpecialName && RTSpecialName
                continue;
            if (!StrEquals(ReadIndex(row + mdNameOff, strIdx), ".ctor"))
                continue;
            uint rva = ReadUInt32(pe, row);
            if (rva == 0)
                continue;
            if (IsVoidParameterlessInstanceSig(ReadIndex(row + mdSigOff, blobIdx)))
            {
                if (paramlessCtorRid != 0)
                    return false;
                paramlessCtorRid = rid;
            }
            if (baseCtorToken == 0)
            {
                int bodyOff = RvaToOffset(rva);
                if (bodyOff < 0 || !TryGetMethodIL(pe, bodyOff, out int ilStart, out int ilLen, out _))
                    return false;
                int cur = ilStart, ilEnd = ilStart + ilLen;
                while (cur < ilEnd)
                {
                    if (!TryDecodeInstruction(pe, cur, ilEnd, out ushort op, out int opSize, out int next))
                        return false;
                    if (op == 0x28 && opSize == 4) // call
                    {
                        uint tok = ReadUInt32(pe, cur + 1);
                        if (IsBaseParameterlessCtorToken(tok))
                        {
                            baseCtorToken = tok;
                            break;
                        }
                    }
                    cur = next;
                }
            }
        }
        if (baseCtorToken == 0)
            throw new NotSupportedException($"{name} has no existing parameterless base constructor call.");

        if (paramlessCtorRid == 0)
            return false; // Needs a synthesized parameterless .ctor: fall back to Cecil.

        // Check if our replacement Tiny IL body fits in-place inside the existing .ctor slot.
        int ctorRow = MethodDefRow(paramlessCtorRid);
        int ctorBodyOff = RvaToOffset(ReadUInt32(pe, ctorRow));
        if (ctorBodyOff < 0 || !TryGetMethodIL(pe, ctorBodyOff, out _, out _, out int ctorSlotSize))
            return false;
        int newIlLen = surface ? 7 : 13;
        int neededBytes = 1 + newIlLen;
        if (ctorSlotSize < neededBytes)
            return false; // Existing body too small: fall back to Cecil.

        // Pre-validate fixedScale target before mutating any byte.
        List<int>? scalePatchOffsets = null;
        if (fixedScale)
        {
            int initRow = MethodDefRow(initRid);
            int initBodyOff = RvaToOffset(ReadUInt32(pe, initRow));
            if (initBodyOff < 0 || !TryGetMethodIL(pe, initBodyOff, out int ilStart, out int ilLen, out _))
                return false;
            ushort prev2 = 0xFFFF, prev1 = 0xFFFF;
            int prev1Off = -1;
            int cur = ilStart, ilEnd = ilStart + ilLen;
            while (cur < ilEnd)
            {
                if (!TryDecodeInstruction(pe, cur, ilEnd, out ushort op, out int opSize, out int next))
                    return false;
                if ((op == 0x28 || op == 0x6F) && opSize == 4
                    && prev2 == 0x02
                    && prev1 is 0x17 or 0x18 or 0x19
                    && IsSetAutoScaleModeToken(ReadUInt32(pe, cur + 1)))
                {
                    (scalePatchOffsets ??= []).Add(prev1Off);
                }
                prev2 = prev1;
                prev1 = op;
                prev1Off = cur;
                cur = next;
            }
        }

        // Pre-compute MethodImpl overrides if surface mode will detach virtual overrides.
        HashSet<int>? explicitOverrides = null;
        if (surface && rowCounts[0x19] > 0)
        {
            for (int r = 1; r <= rowCounts[0x19]; r++)
            {
                int mRow = tableOff[0x19] + (r - 1) * rowSizes[0x19];
                if (ReadIndex(mRow, typeDefIdx) == targetRid)
                {
                    int bodyCoded = ReadIndex(mRow + typeDefIdx, methodDefOrRef);
                    if ((bodyCoded & 1) == 0) // MethodDef
                        (explicitOverrides ??= []).Add(bodyCoded >> 1);
                }
            }
        }

        // Compilers can fold identical bodies into one RVA. Rewriting such a
        // body would also change unrelated methods, so let Cecil separate them.
        uint ctorRva = ReadUInt32(pe, ctorRow);
        uint initRva = ReadUInt32(pe, MethodDefRow(initRid));
        for (int rid = 1; rid <= rowCounts[0x06]; rid++)
        {
            uint rva = ReadUInt32(pe, MethodDefRow(rid));
            if ((rid != paramlessCtorRid && rva == ctorRva)
                || (scalePatchOffsets != null && rid != initRid && rva == initRva))
                return false;
        }

        if (scalePatchOffsets != null)
            foreach (int off in scalePatchOffsets)
                pe[off] = 0x16; // ldc.i4.0

        // Overwrite parameterless .ctor body with Tiny header + minimal IL.
        int w = ctorBodyOff;
        pe[w++] = (byte)((newIlLen << 2) | 0x02); // Tiny header
        pe[w++] = 0x02; // ldarg.0
        pe[w++] = 0x28; // call base..ctor()
        WriteUInt32(pe, w, baseCtorToken);
        w += 4;
        if (!surface)
        {
            pe[w++] = 0x02; // ldarg.0
            pe[w++] = 0x28; // call InitializeComponent()
            WriteUInt32(pe, w, 0x06000000u | (uint)initRid);
            w += 4;
        }
        pe[w++] = 0x2A; // ret
        int slotEnd = ctorBodyOff + ctorSlotSize;
        while (w < slotEnd)
            pe[w++] = 0x00;

        if (surface)
        {
            // Make parameterless .ctor Public.
            ushort ctorFlags = ReadUInt16(pe, ctorRow + mdFlagsOff);
            ctorFlags = (ushort)((ctorFlags & ~0x0007) | 0x0006);
            WriteUInt16(pe, ctorRow + mdFlagsOff, ctorFlags);

            // Detach virtual OnLoad/OnVisibleChanged/OnGotFocus/OnLayout/Dispose(bool) overrides via NewSlot.
            for (int rid = mStart; rid < mEnd; rid++)
            {
                int row = MethodDefRow(rid);
                ushort flags = ReadUInt16(pe, row + mdFlagsOff);
                if ((flags & 0x0040) == 0 || (flags & 0x0100) != 0) // Virtual && !NewSlot
                    continue;
                if (explicitOverrides != null && explicitOverrides.Contains(rid))
                    continue;
                int nmIdx = ReadIndex(row + mdNameOff, strIdx);
                int kind =
                    StrEquals(nmIdx, "OnLoad") || StrEquals(nmIdx, "OnVisibleChanged") || StrEquals(nmIdx, "OnGotFocus") ? 1
                    : StrEquals(nmIdx, "OnLayout") ? 2
                    : StrEquals(nmIdx, "Dispose") ? 3
                    : 0;
                if (kind == 0)
                    continue;
                if (MatchesSingleParamSig(ReadIndex(row + mdSigOff, blobIdx), kind))
                    WriteUInt16(pe, row + mdFlagsOff, (ushort)(flags | 0x0100));
            }
        }

        // Clear PE Optional Header checksum if non-zero.
        if (optOffset + 68 <= pe.Length && ReadUInt32(pe, optOffset + 64) != 0)
            WriteUInt32(pe, optOffset + 64, 0);

        return true;

        bool MatchesSingleParamSig(int sigIdx, int kind)
        {
            var (off, len) = ReadBlob(sigIdx);
            int p = off;
            int end = off + len;
            if (p >= end)
                return false;
            byte cc = pe[p++];
            if ((cc & 0x20) == 0 || (cc & 0x10) != 0) // HASTHIS && !GENERIC
                return false;
            if (p >= end || ReadCompressedUInt(pe, ref p) != 1)
                return false;
            // Skip custom modifiers on return type (rare) and read return type (must be VOID for these overrides).
            while (p < end && pe[p] is 0x1F or 0x20)
            {
                p++;
                _ = ReadCompressedUInt(pe, ref p);
            }
            if (p >= end || pe[p++] != 0x01) // ELEMENT_TYPE_VOID
                return false;
            while (p < end && pe[p] is 0x1F or 0x20)
            {
                p++;
                _ = ReadCompressedUInt(pe, ref p);
            }
            if (p >= end)
                return false;
            byte paramType = pe[p++];
            if (kind == 3)
                return paramType == 0x02; // ELEMENT_TYPE_BOOLEAN
            if (paramType != 0x12) // ELEMENT_TYPE_CLASS
                return false;
            if (p >= end)
                return false;
            int coded = ReadCompressedUInt(pe, ref p);
            int tTag = coded & 0x3;
            int tRid = coded >> 2;
            string? fullName = tTag == 0 ? FullNameOfTypeDef(tRid) : tTag == 1 ? FullNameOfTypeRef(tRid) : null;
            return kind == 1
                ? fullName == "System.EventArgs"
                : fullName == "System.Windows.Forms.LayoutEventArgs";
        }
    }

    private static bool TryGetMethodIL(byte[] pe, int bodyOff, out int ilStart, out int ilLen, out int slotSize)
    {
        ilStart = ilLen = slotSize = 0;
        if (bodyOff < 0 || bodyOff >= pe.Length)
            return false;
        byte b0 = pe[bodyOff];
        int kind = b0 & 0x3;
        if (kind == 0x2) // Tiny format
        {
            ilLen = b0 >> 2;
            ilStart = bodyOff + 1;
            slotSize = 1 + ilLen;
            return ilStart + ilLen <= pe.Length;
        }
        if (kind == 0x3) // Fat format
        {
            if (bodyOff + 12 > pe.Length)
                return false;
            int headerBytes = ((pe[bodyOff + 1] >> 4) & 0xF) * 4;
            if (headerBytes < 12)
                return false;
            ilLen = ReadInt32(pe, bodyOff + 4);
            ilStart = bodyOff + headerBytes;
            slotSize = headerBytes + ilLen;
            return ilLen >= 0 && ilStart + ilLen <= pe.Length;
        }
        return false;
    }

    // Operand byte lengths for single-byte CIL opcodes 0x00..0xFE.
    // -1 = invalid, -2 = switch (variable), -3 = 0xFE two-byte prefix.
    private static ReadOnlySpan<sbyte> SingleByteOperandSizes =>
    [
        // 00..0F: nop..ldarg.s(1)
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 1,
        // 10..1F: starg.s(1)..ldc.i4.s(1)
        1, 1, 1, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1,
        // 20..2F: ldc.i4(4), ldc.i8(8), ldc.r4(4), ldc.r8(8), -1, dup..calli(4), ret, br.s..bge.s
        4, 8, 4, 8, -1, 0, 0, 4, 4, 4, 0, 1, 1, 1, 1, 1,
        // 30..3F: bgt.s..brtrue
        1, 1, 1, 1, 1, 1, 1, 1, 4, 4, 4, 4, 4, 4, 4, 4,
        // 40..4F: bgt..switch(-2), ldind.i1..ldind.r4
        4, 4, 4, 4, 4, -2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        // 50..5F: ldind.r8..and
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        // 60..6F: or..callvirt(4)
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 4,
        // 70..7F: cpobj(4), ldobj(4), ldstr(4), newobj(4), castclass(4), isinst(4), conv.r.un, -1, -1, unbox(4), throw, ldfld..stsfld(4)
        4, 4, 4, 4, 4, 4, 0, -1, -1, 4, 0, 4, 4, 4, 4, 4,
        // 80..8F: stsfld(4), stobj(4), conv.ovf.., box(4), newarr(4), ldlen, ldelema(4)
        4, 4, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 4, 4, 0, 4,
        // 90..9F: ldelem.i1..stelem.i8
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        // A0..AF: stelem.r4..unbox.any(4)
        0, 0, 0, 4, 4, 4, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1,
        // B0..BF: -1..conv.ovf.u
        -1, -1, -1, 0, 0, 0, 0, 0, 0, 0, 0, -1, -1, -1, -1, -1,
        // C0..CF: -1, -1, refanyval(4), ckfinite, -1, -1, mkrefany(4), -1, -1, -1, -1, -1, -1, -1, -1, -1
        -1, -1, 4, 0, -1, -1, 4, -1, -1, -1, -1, -1, -1, -1, -1, -1,
        // D0..DF: ldtoken(4), conv.u2..leave(4), leave.s(1), stind.i, conv.u
        4, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 4, 1, 0,
        // E0..EF: conv.u, unused
        0, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1,
        // F0..FF: unused, FE = two-byte prefix
        -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -3, -1,
    ];

    private static ReadOnlySpan<sbyte> TwoByteOperandSizes =>
    [
        // FE 00..0F: arglist..ldloca(2)
        0, 0, 0, 0, 0, 0, 4, 4, -1, 2, 2, 2, 2, 2, 2, 0,
        // FE 10..1F: -1, endfilter, unaligned.(1), volatile., tail., initobj(4), constrained.(4), cpblk, initblk, no.(1), rethrow, -1, sizeof(4), refanytype, readonly., -1
        -1, 0, 1, 0, 0, 4, 4, 0, 0, 1, 0, -1, 4, 0, 0, -1,
    ];

    private static bool TryDecodeInstruction(byte[] pe, int cur, int end, out ushort op, out int opSize, out int next)
    {
        op = pe[cur];
        sbyte size = SingleByteOperandSizes[op];
        if (size >= 0)
        {
            opSize = size;
            next = cur + 1 + size;
            return next <= end;
        }
        if (size == -2) // switch
        {
            if (cur + 5 > end)
            {
                opSize = 0;
                next = end;
                return false;
            }
            uint count = ReadUInt32(pe, cur + 1);
            long total = 5L + count * 4L;
            if (total > end - cur)
            {
                opSize = 0;
                next = end;
                return false;
            }
            opSize = (int)total - 1;
            next = cur + (int)total;
            return true;
        }
        if (size == -3 && cur + 1 < end) // 0xFE prefix
        {
            byte b2 = pe[cur + 1];
            if (b2 < TwoByteOperandSizes.Length)
            {
                sbyte s2 = TwoByteOperandSizes[b2];
                if (s2 >= 0)
                {
                    op = (ushort)(0xFE00 | b2);
                    opSize = s2;
                    next = cur + 2 + s2;
                    return next <= end;
                }
            }
        }
        opSize = 0;
        next = end;
        return false;
    }

    private static int ReadCompressedUInt(byte[] buf, ref int pos)
    {
        byte b0 = buf[pos++];
        if ((b0 & 0x80) == 0)
            return b0;
        if ((b0 & 0xC0) == 0x80)
            return ((b0 & 0x3F) << 8) | buf[pos++];
        int b1 = buf[pos++];
        int b2 = buf[pos++];
        int b3 = buf[pos++];
        return ((b0 & 0x1F) << 24) | (b1 << 16) | (b2 << 8) | b3;
    }

    private static bool BytesEqualAscii(byte[] buf, int off, string ascii)
    {
        for (int i = 0; i < ascii.Length; i++)
            if (buf[off + i] != (byte)ascii[i])
                return false;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ushort ReadUInt16(byte[] b, int o) => (ushort)(b[o] | (b[o + 1] << 8));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ReadInt32(byte[] b, int o) => b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ReadUInt32(byte[] b, int o) => (uint)ReadInt32(b, o);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ReadUInt64(byte[] b, int o) => ReadUInt32(b, o) | ((ulong)ReadUInt32(b, o + 4) << 32);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteUInt16(byte[] b, int o, ushort v)
    {
        b[o] = (byte)v;
        b[o + 1] = (byte)(v >> 8);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteUInt32(byte[] b, int o, uint v)
    {
        b[o] = (byte)v;
        b[o + 1] = (byte)(v >> 8);
        b[o + 2] = (byte)(v >> 16);
        b[o + 3] = (byte)(v >> 24);
    }
}
