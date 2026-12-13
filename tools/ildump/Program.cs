using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;

// Minimal metadata dumper + IL disassembler (no external packages).
// Usage:
//   ildump refs <dll>                      assembly refs, type refs, member refs
//   ildump types <dll> [regex]             type list
//   ildump type <dll> <fullnameRegex>      members of matching types (fields, methods, props, attrs)
//   ildump il <dll> <typeRegex> [methodRegex]  IL of method bodies
//   ildump strings <dll>                   user string heap
//   ildump find <dll> <regex>              search type/member names
static class P
{
    static MetadataReader md; static PEReader pe; static SigProv sp = new();
    static int Main(string[] a)
    {
        pe = new PEReader(File.OpenRead(a[1])); md = pe.GetMetadataReader(); sp.md = md;
        switch (a[0])
        {
            case "refs": Refs(); break;
            case "types": Types(a.Length > 2 ? a[2] : "."); break;
            case "type": TypeDump(a[2], false, null); break;
            case "il": TypeDump(a[2], true, a.Length > 3 ? a[3] : null); break;
            case "strings": Strings(); break;
            case "find": Find(a[2]); break;
            case "asm": Asm(); break;
        }
        return 0;
    }
    static void Asm()
    {
        var ad = md.GetAssemblyDefinition();
        Console.WriteLine($"{md.GetString(ad.Name)} {ad.Version}");
        foreach (var h in ad.GetCustomAttributes()) Console.WriteLine("  [" + Attr(h) + "]");
        foreach (var h in md.AssemblyReferences) { var r = md.GetAssemblyReference(h); Console.WriteLine($"  ref {md.GetString(r.Name)} {r.Version}"); }
    }
    static string TName(TypeDefinitionHandle h)
    {
        var t = md.GetTypeDefinition(h);
        var n = md.GetString(t.Name); var ns = md.GetString(t.Namespace);
        if (t.IsNested) return TName(t.GetDeclaringType()) + "/" + n;
        return ns.Length > 0 ? ns + "." + n : n;
    }
    public static string TRef(TypeReferenceHandle h)
    {
        var t = md.GetTypeReference(h); var n = md.GetString(t.Name); var ns = md.GetString(t.Namespace);
        string scope = "";
        if (t.ResolutionScope.Kind == HandleKind.TypeReference) return TRef((TypeReferenceHandle)t.ResolutionScope) + "/" + n;
        if (t.ResolutionScope.Kind == HandleKind.AssemblyReference) scope = "[" + md.GetString(md.GetAssemblyReference((AssemblyReferenceHandle)t.ResolutionScope).Name) + "]";
        return scope + (ns.Length > 0 ? ns + "." : "") + n;
    }
    public static string AnyType(EntityHandle h) => h.Kind switch
    {
        HandleKind.TypeDefinition => TName((TypeDefinitionHandle)h),
        HandleKind.TypeReference => TRef((TypeReferenceHandle)h),
        HandleKind.TypeSpecification => md.GetTypeSpecification((TypeSpecificationHandle)h).DecodeSignature(sp, null),
        _ => h.Kind.ToString()
    };
    static void Refs()
    {
        Asm();
        Console.WriteLine("== TypeRefs"); foreach (var h in md.TypeReferences) Console.WriteLine("  " + TRef(h));
        Console.WriteLine("== MemberRefs"); foreach (var h in md.MemberReferences) Console.WriteLine("  " + MemberRef(h));
        Console.WriteLine("== MethodSpecs"); foreach (var i in Enumerable.Range(1, md.GetTableRowCount(TableIndex.MethodSpec))) { var h = MetadataTokens.MethodSpecificationHandle(i); Console.WriteLine("  " + Tok(h)); }
    }
    static string MemberRef(MemberReferenceHandle h)
    {
        var m = md.GetMemberReference(h); var parent = AnyType(m.Parent); var name = md.GetString(m.Name);
        if (m.Parent.Kind == HandleKind.MethodDefinition) parent = "methoddef";
        if (m.GetKind() == MemberReferenceKind.Field) return $"field {m.DecodeFieldSignature(sp, null)} {parent}::{name}";
        var s = m.DecodeMethodSignature(sp, null);
        return $"{s.ReturnType} {parent}::{name}{Gen(s.GenericParameterCount)}({string.Join(", ", s.ParameterTypes)})";
    }
    static string Gen(int n) => n > 0 ? "<" + n + ">" : "";
    static string MethodDef(MethodDefinitionHandle h, bool withType = true)
    {
        var m = md.GetMethodDefinition(h); var s = m.DecodeSignature(sp, null);
        var names = m.GetParameters().Select(p => md.GetParameter(p)).Where(p => p.SequenceNumber > 0).OrderBy(p => p.SequenceNumber).Select(p => md.GetString(p.Name)).ToList();
        var ps = s.ParameterTypes.Select((t, i) => t + (i < names.Count ? " " + names[i] : ""));
        return $"{s.ReturnType} {(withType ? TName(m.GetDeclaringType()) + "::" : "")}{md.GetString(m.Name)}{Gen(s.GenericParameterCount)}({string.Join(", ", ps)})";
    }
    static void Types(string rx)
    {
        var r = new System.Text.RegularExpressions.Regex(rx);
        foreach (var h in md.TypeDefinitions) { var n = TName(h); if (r.IsMatch(n)) { var t = md.GetTypeDefinition(h); Console.WriteLine($"{n} : {(t.BaseType.IsNil ? "" : AnyType(t.BaseType))}  m={t.GetMethods().Count} f={t.GetFields().Count}"); } }
    }
    static void Find(string rx)
    {
        var r = new System.Text.RegularExpressions.Regex(rx, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        foreach (var h in md.TypeDefinitions)
        {
            var tn = TName(h); var t = md.GetTypeDefinition(h);
            if (r.IsMatch(tn)) Console.WriteLine("TYPE " + tn);
            foreach (var f in t.GetFields()) { var fd = md.GetFieldDefinition(f); var n = md.GetString(fd.Name); if (r.IsMatch(n)) Console.WriteLine($"FIELD {tn}::{n} : {fd.DecodeSignature(sp, null)}"); }
            foreach (var m in t.GetMethods()) { var n = md.GetString(md.GetMethodDefinition(m).Name); if (r.IsMatch(n)) Console.WriteLine("METHOD " + MethodDef(m)); }
            foreach (var p in t.GetProperties()) { var n = md.GetString(md.GetPropertyDefinition(p).Name); if (r.IsMatch(n)) Console.WriteLine($"PROP {tn}::{n}"); }
        }
    }
    static void TypeDump(string rx, bool il, string mrx)
    {
        var r = new System.Text.RegularExpressions.Regex("^(" + rx + ")$");
        var mr = mrx == null ? null : new System.Text.RegularExpressions.Regex(mrx);
        foreach (var h in md.TypeDefinitions)
        {
            var n = TName(h); if (!r.IsMatch(n)) continue;
            var t = md.GetTypeDefinition(h);
            Console.WriteLine($"=== {t.Attributes} {n} : {(t.BaseType.IsNil ? "" : AnyType(t.BaseType))}");
            foreach (var i in t.GetInterfaceImplementations()) Console.WriteLine("  implements " + AnyType(md.GetInterfaceImplementation(i).Interface));
            foreach (var ca in t.GetCustomAttributes()) Console.WriteLine("  [" + Attr(ca) + "]");
            if (mr == null)
            {
                foreach (var f in t.GetFields())
                {
                    var fd = md.GetFieldDefinition(f);
                    var attrs = string.Join(" ", fd.GetCustomAttributes().Select(c => "[" + Attr(c) + "]"));
                    Console.WriteLine($"  field {fd.Attributes} {fd.DecodeSignature(sp, null)} {md.GetString(fd.Name)} {attrs}");
                }
                foreach (var p in t.GetProperties())
                {
                    var pd = md.GetPropertyDefinition(p); var acc = pd.GetAccessors();
                    Console.WriteLine($"  prop {pd.DecodeSignature(sp, null).ReturnType} {md.GetString(pd.Name)} {(acc.Getter.IsNil ? "" : "get")} {(acc.Setter.IsNil ? "" : "set")}");
                }
            }
            foreach (var m in t.GetMethods())
            {
                var mdf = md.GetMethodDefinition(m);
                if (mr != null && !mr.IsMatch(md.GetString(mdf.Name))) continue;
                Console.WriteLine($"  method {mdf.Attributes & (MethodAttributes.MemberAccessMask | MethodAttributes.Static | MethodAttributes.Virtual)} {MethodDef(m, false)}  rva={mdf.RelativeVirtualAddress}");
                foreach (var ca in mdf.GetCustomAttributes()) Console.WriteLine("     [" + Attr(ca) + "]");
                if (il && mdf.RelativeVirtualAddress != 0) Dis(pe.GetMethodBody(mdf.RelativeVirtualAddress));
            }
            foreach (var nt in t.GetNestedTypes()) { /* nested listed separately by regex */ }
        }
    }
    static string Attr(CustomAttributeHandle h)
    {
        var ca = md.GetCustomAttribute(h); string tn;
        if (ca.Constructor.Kind == HandleKind.MemberReference) tn = AnyType(md.GetMemberReference((MemberReferenceHandle)ca.Constructor).Parent);
        else tn = TName(md.GetMethodDefinition((MethodDefinitionHandle)ca.Constructor).GetDeclaringType());
        try
        {
            var v = ca.DecodeValue(new AttrProv());
            var args = v.FixedArguments.Select(x => Fmt(x.Value)).Concat(v.NamedArguments.Select(x => x.Name + "=" + Fmt(x.Value)));
            return tn + "(" + string.Join(", ", args) + ")";
        }
        catch { return tn + "(?)"; }
    }
    static string Fmt(object o) => o switch
    {
        null => "null",
        string s => "\"" + s + "\"",
        ImmutableArray<CustomAttributeTypedArgument<string>> arr => "[" + string.Join(",", arr.Select(x => Fmt(x.Value))) + "]",
        _ => o.ToString()
    };
    static void Strings()
    {
        var h = MetadataTokens.UserStringHandle(1);
        while (!h.IsNil) { Console.WriteLine(md.GetUserString(h)); h = md.GetNextHandle(h); }
    }
    static Dictionary<short, OpCode> ops;
    static string Tok(EntityHandle h)
    {
        try
        {
            switch (h.Kind)
            {
                case HandleKind.MethodDefinition: return MethodDef((MethodDefinitionHandle)h);
                case HandleKind.MemberReference: return MemberRef((MemberReferenceHandle)h);
                case HandleKind.FieldDefinition:
                    { var f = md.GetFieldDefinition((FieldDefinitionHandle)h); return $"{f.DecodeSignature(sp, null)} {TName(f.GetDeclaringType())}::{md.GetString(f.Name)}"; }
                case HandleKind.MethodSpecification:
                    {
                        var ms = md.GetMethodSpecification((MethodSpecificationHandle)h);
                        var ga = ms.DecodeSignature(sp, null);
                        return Tok(ms.Method) + " <" + string.Join(",", ga) + ">";
                    }
                default: return AnyType(h);
            }
        }
        catch (Exception e) { return h.Kind + "?" + e.Message; }
    }
    static void Dis(MethodBodyBlock body)
    {
        if (ops == null) { ops = new(); foreach (var f in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)) { var o = (OpCode)f.GetValue(null); ops[o.Value] = o; } }
        if (!body.LocalSignature.IsNil)
        {
            var ls = md.GetStandaloneSignature(body.LocalSignature).DecodeLocalSignature(sp, null);
            Console.WriteLine("     locals: " + string.Join(", ", ls.Select((x, i) => $"{i}:{x}")));
        }
        var r = body.GetILReader();
        while (r.RemainingBytes > 0)
        {
            int off = r.Offset; short v = r.ReadByte(); if (v == 0xFE) v = (short)(0xFE00 | r.ReadByte());
            var op = ops[v]; string arg = "";
            switch (op.OperandType)
            {
                case OperandType.InlineNone: break;
                case OperandType.ShortInlineBrTarget: { var d = r.ReadSByte(); arg = "IL_" + (r.Offset + d).ToString("x4"); break; }
                case OperandType.InlineBrTarget: { var d = r.ReadInt32(); arg = "IL_" + (r.Offset + d).ToString("x4"); break; }
                case OperandType.ShortInlineI: arg = op == OpCodes.Ldc_I4_S ? r.ReadSByte().ToString() : r.ReadByte().ToString(); break;
                case OperandType.ShortInlineVar: arg = r.ReadByte().ToString(); break;
                case OperandType.InlineVar: arg = r.ReadUInt16().ToString(); break;
                case OperandType.InlineI: arg = r.ReadInt32().ToString(); break;
                case OperandType.InlineI8: arg = r.ReadInt64().ToString(); break;
                case OperandType.ShortInlineR: arg = r.ReadSingle().ToString("R"); break;
                case OperandType.InlineR: arg = r.ReadDouble().ToString("R"); break;
                case OperandType.InlineString: arg = "\"" + md.GetUserString(MetadataTokens.UserStringHandle(r.ReadInt32() & 0xFFFFFF)).Replace("\n", "\\n") + "\""; break;
                case OperandType.InlineSwitch: { int n = r.ReadInt32(); var t = new int[n]; for (int i = 0; i < n; i++) t[i] = r.ReadInt32(); int b = r.Offset; arg = string.Join(",", t.Select(x => "IL_" + (b + x).ToString("x4"))); break; }
                case OperandType.InlineSig: arg = "sig " + r.ReadInt32().ToString("x"); break;
                default: { int tok = r.ReadInt32(); arg = Tok(MetadataTokens.EntityHandle(tok)); break; }
            }
            Console.WriteLine($"       IL_{off:x4}: {op.Name} {arg}");
        }
        foreach (var e in body.ExceptionRegions) Console.WriteLine($"     .try IL_{e.TryOffset:x4}-IL_{e.TryOffset + e.TryLength:x4} {e.Kind} handler IL_{e.HandlerOffset:x4} {(e.CatchType.IsNil ? "" : AnyType(e.CatchType))}");
    }
}
class AttrProv : ICustomAttributeTypeProvider<string>
{
    public string GetPrimitiveType(PrimitiveTypeCode t) => t.ToString();
    public string GetSystemType() => "Type";
    public string GetSZArrayType(string e) => e + "[]";
    public string GetTypeFromDefinition(MetadataReader r, TypeDefinitionHandle h, byte k) => r.GetString(r.GetTypeDefinition(h).Name);
    public string GetTypeFromReference(MetadataReader r, TypeReferenceHandle h, byte k) => r.GetString(r.GetTypeReference(h).Name);
    public string GetTypeFromSerializedName(string n) => n;
    public PrimitiveTypeCode GetUnderlyingEnumType(string t) => PrimitiveTypeCode.Int32;
    public bool IsSystemType(string t) => t == "Type";
}
class SigProv : ISignatureTypeProvider<string, object>
{
    public MetadataReader md;
    public string GetArrayType(string e, ArrayShape s) => e + "[" + new string(',', s.Rank - 1) + "]";
    public string GetByReferenceType(string e) => e + "&";
    public string GetFunctionPointerType(MethodSignature<string> s) => "fnptr";
    public string GetGenericInstantiation(string g, ImmutableArray<string> a) => g + "<" + string.Join(",", a) + ">";
    public string GetGenericMethodParameter(object c, int i) => "!!" + i;
    public string GetGenericTypeParameter(object c, int i) => "!" + i;
    public string GetModifiedType(string m, string u, bool r) => u;
    public string GetPinnedType(string e) => e + " pinned";
    public string GetPointerType(string e) => e + "*";
    public string GetPrimitiveType(PrimitiveTypeCode t) => t.ToString();
    public string GetSZArrayType(string e) => e + "[]";
    public string GetTypeFromDefinition(MetadataReader r, TypeDefinitionHandle h, byte k) => P.AnyType(h);
    public string GetTypeFromReference(MetadataReader r, TypeReferenceHandle h, byte k) => P.TRef(h);
    public string GetTypeFromSpecification(MetadataReader r, object c, TypeSpecificationHandle h, byte k) => r.GetTypeSpecification(h).DecodeSignature(this, c);
}
