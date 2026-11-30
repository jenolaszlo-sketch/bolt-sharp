using System.Collections.Immutable;
using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AssemblyInspector;

internal sealed class TypeNameProvider : ISignatureTypeProvider<string, object>, ICustomAttributeTypeProvider<string>
{
    private readonly MetadataReader _reader;
    public TypeNameProvider(MetadataReader reader) => _reader = reader;

    public string GetPrimitiveType(PrimitiveTypeCode code) => code switch
    {
        PrimitiveTypeCode.Boolean => "bool",
        PrimitiveTypeCode.Byte => "byte",
        PrimitiveTypeCode.Char => "char",
        PrimitiveTypeCode.Double => "double",
        PrimitiveTypeCode.Int16 => "short",
        PrimitiveTypeCode.Int32 => "int",
        PrimitiveTypeCode.Int64 => "long",
        PrimitiveTypeCode.IntPtr => "nint",
        PrimitiveTypeCode.Object => "object",
        PrimitiveTypeCode.SByte => "sbyte",
        PrimitiveTypeCode.Single => "float",
        PrimitiveTypeCode.String => "string",
        PrimitiveTypeCode.TypedReference => "typedref",
        PrimitiveTypeCode.UInt16 => "ushort",
        PrimitiveTypeCode.UInt32 => "uint",
        PrimitiveTypeCode.UInt64 => "ulong",
        PrimitiveTypeCode.UIntPtr => "nuint",
        PrimitiveTypeCode.Void => "void",
        _ => code.ToString()
    };

    private string TypeDefName(TypeDefinitionHandle handle)
    {
        var td = _reader.GetTypeDefinition(handle);
        var name = _reader.GetString(td.Name);
        var ns = td.Namespace.IsNil ? "" : _reader.GetString(td.Namespace);
        var decl = td.GetDeclaringType();
        if (!decl.IsNil) return TypeDefName(decl) + "+" + name;
        return string.IsNullOrEmpty(ns) ? name : ns + "." + name;
    }

    private string TypeRefName(TypeReferenceHandle handle)
    {
        var tr = _reader.GetTypeReference(handle);
        var name = _reader.GetString(tr.Name);
        var ns = tr.Namespace.IsNil ? "" : _reader.GetString(tr.Namespace);
        var scope = tr.ResolutionScope;
        if (scope.Kind == HandleKind.TypeReference) return TypeRefName((TypeReferenceHandle)scope) + "+" + name;
        return string.IsNullOrEmpty(ns) ? name : ns + "." + name;
    }

    public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) => TypeDefName(handle);
    public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) => TypeRefName(handle);
    public string GetTypeFromSpecification(MetadataReader reader, object genericContext, TypeSpecificationHandle handle, byte rawTypeKind)
        => reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);
    public string GetSZArrayType(string elementType) => elementType + "[]";
    public string GetArrayType(string elementType, ArrayShape shape) => elementType + "[" + new string(',', shape.Rank - 1) + "]";
    public string GetByReferenceType(string elementType) => elementType + "&";
    public string GetPointerType(string elementType) => elementType + "*";
    public string GetPinnedType(string elementType) => elementType + " pinned";
    public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments)
        => genericType + "<" + string.Join(",", typeArguments) + ">";
    public string GetGenericMethodParameter(object genericContext, int index) => "!!" + index;
    public string GetGenericTypeParameter(object genericContext, int index) => "!" + index;
    public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => unmodifiedType + (isRequired ? " modreq(" : " modopt(") + modifier + ")";
    public string GetFunctionPointerType(MethodSignature<string> signature) => "fnptr";
    public string GetUnsupportedSignatureTypeKind(byte rawTypeKind) => "unsupported:" + rawTypeKind;
    public string GetSystemType() => "System.Type";
    public bool IsSystemType(string type) => type == "System.Type";
    public string GetTypeFromSerializedName(string name) => name;
    public PrimitiveTypeCode GetUnderlyingEnumType(string type) => PrimitiveTypeCode.Int32;
}

internal static class Program
{
    private static readonly Guid EmbeddedSourceKind = new("0E8A571B-6926-466E-B4AD-8AB04611F5FE");
    private static readonly Guid SourceLinkKind = new("CC110556-A091-4D38-9FEC-25AB9A351A6A");
    private static readonly Guid CompilationOptionsKind = new("B5FEEC05-8CD0-4A83-96DA-466284BB4BD8");
    private static readonly Guid CompilationMetadataReferencesKind = new("7E4D4708-096E-4C5C-AEDA-CB10BA6A740D");

    private static string Sha256(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static string Sha256Hex(ImmutableArray<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes.ToArray())).ToLowerInvariant();

    private static int Main(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("usage: assembly-inspector inspect <dll> [--sources <dir>] | diff <jsonA> <jsonB>");
            return 2;
        }
        try
        {
            if (args[0] == "inspect") return Inspect(args);
            if (args[0] == "diff") return Diff(args[1], args[2]);
            if (args[0] == "fingerprint") return Fingerprint(args[1]);
            Console.Error.WriteLine("unknown command");
            return 2;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.ToString());
            return 1;
        }
    }

    private static int Inspect(string[] args)
    {
        var dll = args[1];
        string sourcesDir = null;
        for (int i = 2; i < args.Length - 1; i++)
            if (args[i] == "--sources") sourcesDir = args[i + 1];

        var fileBytes = File.ReadAllBytes(dll);
        using var peStream = new MemoryStream(fileBytes);
        using var peReader = new PEReader(peStream);
        var md = peReader.GetMetadataReader();
        var provider = new TypeNameProvider(md);

        var root = new JsonObject
        {
            ["path"] = dll,
            ["sha256"] = Sha256(fileBytes),
            ["size"] = fileBytes.Length
        };

        // ---- Assembly identity ----
        var ad = md.GetAssemblyDefinition();
        var asm = new JsonObject
        {
            ["name"] = md.GetString(ad.Name),
            ["version"] = ad.Version.ToString(),
            ["culture"] = ad.Culture.IsNil ? "" : md.GetString(ad.Culture),
            ["publicKeyToken"] = ad.PublicKey.IsNil ? "" : Convert.ToHexString(md.GetBlobBytes(ad.PublicKey)),
            ["flags"] = ad.Flags.ToString(),
            ["hashAlgorithm"] = ad.HashAlgorithm.ToString(),
            ["mvid"] = md.GetGuid(md.GetModuleDefinition().Mvid).ToString()
        };

        var attributes = new JsonArray();
        foreach (var handle in ad.GetCustomAttributes())
        {
            var ca = md.GetCustomAttribute(handle);
            var ctor = ca.Constructor;
            string typeName;
            if (ctor.Kind == HandleKind.MemberReference)
            {
                var mr = md.GetMemberReference((MemberReferenceHandle)ctor);
                typeName = mr.Parent.Kind == HandleKind.TypeReference
                    ? provider.GetTypeFromReference(md, (TypeReferenceHandle)mr.Parent, 0)
                    : provider.GetTypeFromDefinition(md, (TypeDefinitionHandle)mr.Parent, 0);
            }
            else
            {
                var mdd = md.GetMethodDefinition((MethodDefinitionHandle)ctor);
                typeName = provider.GetTypeFromDefinition(md, mdd.GetDeclaringType(), 0);
            }
            var value = DecodeAttributeValue(md, ca, provider);
            attributes.Add(new JsonObject { ["type"] = typeName, ["value"] = value });
        }
        asm["assemblyAttributes"] = attributes;

        var refs = new JsonArray();
        foreach (var handle in md.AssemblyReferences)
        {
            var ar = md.GetAssemblyReference(handle);
            refs.Add(new JsonObject
            {
                ["name"] = md.GetString(ar.Name),
                ["version"] = ar.Version.ToString(),
                ["publicKeyToken"] = ar.PublicKeyOrToken.IsNil ? "" : Convert.ToHexString(md.GetBlobBytes(ar.PublicKeyOrToken)),
                ["flags"] = ar.Flags.ToString()
            });
        }
        asm["assemblyReferences"] = refs;
        root["assembly"] = asm;

        // ---- Module references ----
        // Module references are not present in this managed assembly; the module MVID is
        // reported above as part of the assembly identity.

        // ---- Public API surface ----
        var api = new JsonArray();
        foreach (var handle in md.TypeDefinitions)
        {
            var td = md.GetTypeDefinition(handle);
            var visibility = td.Attributes & TypeAttributes.VisibilityMask;
            bool visible = visibility == TypeAttributes.Public || visibility == TypeAttributes.NestedPublic ||
                           visibility == TypeAttributes.NestedFamily || visibility == TypeAttributes.NestedFamORAssem;
            if (!visible) continue;
            var typeName = provider.GetTypeFromDefinition(md, handle, 0);
            var baseName = td.BaseType.IsNil ? "" : DecodeTypeHandle(md, provider, td.BaseType);
            var ifaces = new JsonArray();
            foreach (var ih in td.GetInterfaceImplementations())
            {
                var ii = md.GetInterfaceImplementation(ih);
                ifaces.Add(DecodeTypeHandle(md, provider, ii.Interface));
            }
            var flags = new List<string>();
            if ((td.Attributes & TypeAttributes.Interface) != 0) flags.Add("interface");
            if ((td.Attributes & TypeAttributes.Abstract) != 0) flags.Add("abstract");
            if ((td.Attributes & TypeAttributes.Sealed) != 0) flags.Add("sealed");
            api.Add(new JsonObject
            {
                ["kind"] = "type",
                ["name"] = typeName,
                ["visibility"] = visibility.ToString(),
                ["flags"] = string.Join("|", flags),
                ["base"] = baseName,
                ["interfaces"] = ifaces
            });

            foreach (var mh in td.GetMethods())
            {
                var mdef = md.GetMethodDefinition(mh);
                var acc = mdef.Attributes & MethodAttributes.MemberAccessMask;
                if (acc != MethodAttributes.Public && acc != MethodAttributes.Family && acc != MethodAttributes.FamORAssem) continue;
                var sig = mdef.DecodeSignature(provider, null);
                var ps = new JsonArray();
                foreach (var p in sig.ParameterTypes) ps.Add(p);
                api.Add(new JsonObject
                {
                    ["kind"] = "method",
                    ["type"] = typeName,
                    ["name"] = md.GetString(mdef.Name),
                    ["visibility"] = acc.ToString(),
                    ["static"] = (mdef.Attributes & MethodAttributes.Static) != 0,
                    ["virtual"] = (mdef.Attributes & MethodAttributes.Virtual) != 0,
                    ["abstract"] = (mdef.Attributes & MethodAttributes.Abstract) != 0,
                    ["returnType"] = sig.ReturnType,
                    ["parameters"] = ps,
                    ["genericParameterCount"] = mdef.GetGenericParameters().Count
                });
            }
            foreach (var fh in td.GetFields())
            {
                var fd = md.GetFieldDefinition(fh);
                var acc = fd.Attributes & FieldAttributes.FieldAccessMask;
                if (acc != FieldAttributes.Public && acc != FieldAttributes.Family && acc != FieldAttributes.FamORAssem) continue;
                api.Add(new JsonObject
                {
                    ["kind"] = "field",
                    ["type"] = typeName,
                    ["name"] = md.GetString(fd.Name),
                    ["visibility"] = acc.ToString(),
                    ["static"] = (fd.Attributes & FieldAttributes.Static) != 0,
                    ["signature"] = fd.DecodeSignature(provider, null)
                });
            }
            foreach (var ph in td.GetProperties())
            {
                var pd = md.GetPropertyDefinition(ph);
                var acc = pd.GetAccessors();
                bool vis = false;
                if (!acc.Getter.IsNil) vis |= IsVisibleMethod(md, acc.Getter, provider);
                if (!acc.Setter.IsNil) vis |= IsVisibleMethod(md, acc.Setter, provider);
                if (!vis) continue;
                api.Add(new JsonObject
                {
                    ["kind"] = "property",
                    ["type"] = typeName,
                    ["name"] = md.GetString(pd.Name),
                    ["signature"] = pd.DecodeSignature(provider, null).ReturnType
                });
            }
            foreach (var eh in td.GetEvents())
            {
                var ed = md.GetEventDefinition(eh);
                var acc = ed.GetAccessors();
                bool vis = false;
                if (!acc.Adder.IsNil) vis |= IsVisibleMethod(md, acc.Adder, provider);
                if (!acc.Remover.IsNil) vis |= IsVisibleMethod(md, acc.Remover, provider);
                if (!vis) continue;
                api.Add(new JsonObject
                {
                    ["kind"] = "event",
                    ["type"] = typeName,
                    ["name"] = md.GetString(ed.Name),
                    ["typeOfEvent"] = DecodeTypeHandle(md, provider, ed.Type)
                });
            }
        }
        root["publicApi"] = api;

        // ---- Method bodies (IL) ----
        var bodies = new JsonArray();
        foreach (var handle in md.MethodDefinitions)
        {
            var mdef = md.GetMethodDefinition(handle);
            if (mdef.RelativeVirtualAddress == 0) continue;
            var body = peReader.GetMethodBody(mdef.RelativeVirtualAddress);
            var il = body.GetILBytes();
            bodies.Add(new JsonObject
            {
                ["token"] = "0x" + MetadataTokens.GetToken(handle).ToString("x8"),
                ["name"] = md.GetString(mdef.Name),
                ["ilLength"] = il.Length,
                ["ilSha256"] = Sha256(il),
                ["maxStack"] = body.MaxStack,
                ["localVariableCount"] = body.LocalSignature.IsNil ? 0 : 1,
                ["hasExceptionRegions"] = body.ExceptionRegions.Length > 0,
                ["exceptionRegionCount"] = body.ExceptionRegions.Length
            });
        }
        root["methodBodies"] = bodies;

        // ---- Embedded portable PDB ----
        var pdb = new JsonObject();
        pdb["embedded"] = false;
        byte[] pdbBytes = null;
        foreach (var entry in peReader.ReadDebugDirectory())
        {
            if (entry.Type != DebugDirectoryEntryType.EmbeddedPortablePdb) continue;

            // The PE stores the portable PDB as [uint32 size][PDB bytes]; the PDB metadata root
            // starts at the "BSJB" signature, preceded by that size field.
            int bsjb = -1;
            for (int i = 4; i + 4 <= fileBytes.Length; i++)
            {
                if (fileBytes[i] == 0x42 && fileBytes[i + 1] == 0x53 && fileBytes[i + 2] == 0x4A && fileBytes[i + 3] == 0x42) { bsjb = i; break; }
            }
            if (bsjb < 0) { throw new InvalidOperationException("No portable PDB metadata root signature found in the PE image."); }
            int pdbSize = BitConverter.ToInt32(fileBytes, bsjb - 4);
            pdbBytes = new byte[pdbSize];
            Array.Copy(fileBytes, bsjb, pdbBytes, 0, pdbSize);
            pdb["embedded"] = true;
            pdb["embeddedPdbSha256"] = Sha256(pdbBytes);
            pdb["embeddedPdbSize"] = pdbBytes.Length;
            pdb["embeddedPdbFileOffset"] = bsjb;

            using var pdbProvider = peReader.ReadEmbeddedPortablePdbDebugDirectoryData(entry);
            var pdbMd = pdbProvider.GetMetadataReader();
            var documents = new JsonArray();
            foreach (var dh in pdbMd.Documents)
            {
                var doc = pdbMd.GetDocument(dh);
                documents.Add(new JsonObject
                {
                    ["name"] = pdbMd.GetString(doc.Name),
                    ["hashAlgorithm"] = doc.HashAlgorithm.ToString(),
                    ["hash"] = doc.Hash.IsNil ? "" : Convert.ToHexString(pdbMd.GetBlobBytes(doc.Hash)).ToLowerInvariant(),
                    ["language"] = doc.Language.IsNil ? "" : pdbMd.GetGuid(doc.Language).ToString()
                });
            }
            pdb["documents"] = documents;

            var embedded = new JsonArray();
            string sourceLinkJson = null;
            string compilationOptions = null;
            var metadataReferences = new JsonArray();
            foreach (var cdiHandle in pdbMd.CustomDebugInformation)
            {
                var cdi = pdbMd.GetCustomDebugInformation(cdiHandle);
                var kind = pdbMd.GetGuid(cdi.Kind);
                var blob = pdbMd.GetBlobBytes(cdi.Value);
                if (kind == EmbeddedSourceKind)
                {
                    var docName = cdi.Parent.IsNil ? "" : DocumentNameFor(pdbMd, cdi.Parent);
                    int size = BitConverter.ToInt32(blob, 0);
                    byte[] content;
                    int deflateLength = 0;
                    if (size == 0)
                    {
                        content = blob.Skip(4).ToArray();
                    }
                    else
                    {
                        deflateLength = blob.Length - 4;
                        using var ms = new MemoryStream(blob, 4, blob.Length - 4);
                        using var ds = new DeflateStream(ms, CompressionMode.Decompress);
                        using var outMs = new MemoryStream();
                        ds.CopyTo(outMs);
                        content = outMs.ToArray();
                    }
                    embedded.Add(new JsonObject
                    {
                        ["document"] = docName,
                        ["uncompressedLength"] = content.Length,
                        ["contentSha256"] = Sha256(content),
                        ["deflateLength"] = deflateLength,
                        ["crlfCount"] = CountCrLf(content),
                        ["lfOnlyCount"] = CountLfOnly(content)
                    });
                    if (sourcesDir != null)
                    {
                        var safe = docName.Replace('\\', '/').TrimStart('/').Replace(":", "_");
                        var outPath = Path.Combine(sourcesDir, safe);
                        Directory.CreateDirectory(Path.GetDirectoryName(outPath));
                        File.WriteAllBytes(outPath, content);
                    }
                }
                else if (kind == SourceLinkKind)
                {
                    sourceLinkJson = Encoding.UTF8.GetString(blob);
                }
                else if (kind == CompilationOptionsKind)
                {
                    compilationOptions = Encoding.UTF8.GetString(blob).TrimEnd('\0');
                }
                else if (kind == CompilationMetadataReferencesKind)
                {
                    var text = Encoding.UTF8.GetString(blob).TrimEnd('\0');
                    foreach (var line in text.Split('\n'))
                    {
                        var parts = line.Split('\t');
                        metadataReferences.Add(new JsonObject
                        {
                            ["fileName"] = parts.Length > 0 ? parts[0] : "",
                            ["aliases"] = parts.Length > 1 ? parts[1] : "",
                            ["version"] = parts.Length > 2 ? parts[2] : "",
                            ["mvid"] = parts.Length > 3 ? parts[3] : "",
                            ["embedInteropTypes"] = parts.Length > 4 ? parts[4] : ""
                        });
                    }
                }
            }
            pdb["embeddedSources"] = embedded;
            pdb["sourceLink"] = sourceLinkJson;
            pdb["compilationOptions"] = compilationOptions;
            pdb["compilationMetadataReferences"] = metadataReferences;
            break;
        }
        root["pdb"] = pdb;

        var opts = new JsonSerializerOptions { WriteIndented = true };
        Console.Out.WriteLine(root.ToJsonString(opts));
        return 0;
    }

    private static bool IsVisibleMethod(MetadataReader md, MethodDefinitionHandle handle, TypeNameProvider provider)
    {
        var mdef = md.GetMethodDefinition(handle);
        var acc = mdef.Attributes & MethodAttributes.MemberAccessMask;
        return acc == MethodAttributes.Public || acc == MethodAttributes.Family || acc == MethodAttributes.FamORAssem;
    }

    private static string DocumentNameFor(MetadataReader md, EntityHandle handle)
    {
        if (handle.Kind == HandleKind.Document)
        {
            var doc = md.GetDocument((DocumentHandle)handle);
            return md.GetString(doc.Name);
        }
        return handle.Kind.ToString();
    }

    private static int CountCrLf(byte[] content)
    {
        int n = 0;
        for (int i = 1; i < content.Length; i++) if (content[i] == 10 && content[i - 1] == 13) n++;
        return n;
    }

    private static int CountLfOnly(byte[] content)
    {
        int n = 0;
        for (int i = 0; i < content.Length; i++) if (content[i] == 10 && (i == 0 || content[i - 1] != 13)) n++;
        return n;
    }

    private static string DecodeTypeHandle(MetadataReader md, TypeNameProvider provider, EntityHandle handle)
    {
        switch (handle.Kind)
        {
            case HandleKind.TypeDefinition: return provider.GetTypeFromDefinition(md, (TypeDefinitionHandle)handle, 0);
            case HandleKind.TypeReference: return provider.GetTypeFromReference(md, (TypeReferenceHandle)handle, 0);
            case HandleKind.TypeSpecification:
                return md.GetTypeSpecification((TypeSpecificationHandle)handle).DecodeSignature(provider, null);
            default: return handle.Kind.ToString();
        }
    }

    private static string DecodeAttributeValue(MetadataReader md, CustomAttribute ca, TypeNameProvider provider)
    {
        try
        {
            var value = ca.DecodeValue(provider);
            var fixedArgs = new JsonArray();
            foreach (var a in value.FixedArguments) fixedArgs.Add(FormatValue(a.Value));
            var named = new JsonArray();
            foreach (var a in value.NamedArguments) named.Add(new JsonObject { ["name"] = a.Name, ["value"] = FormatValue(a.Value) });
            return new JsonObject { ["fixed"] = fixedArgs, ["named"] = named }.ToJsonString();
        }
        catch (Exception ex)
        {
            return "<undecodable:" + ex.GetType().Name + ">";
        }
    }

    private static JsonNode FormatValue(object v)
    {
        if (v == null) return null;
        if (v is string s) return JsonValue.Create(s);
        if (v is bool b) return JsonValue.Create(b);
        if (v is ImmutableArray<CustomAttributeTypedArgument<string>> arr)
        {
            var a = new JsonArray();
            foreach (var x in arr) a.Add(FormatValue(x.Value));
            return a;
        }
        return JsonValue.Create(v.ToString());
    }

    private static int Fingerprint(string dll)
    {
        var fileBytes = File.ReadAllBytes(dll);
        using var peStream = new MemoryStream(fileBytes);
        using var peReader = new PEReader(peStream);
        var md = peReader.GetMetadataReader();
        var provider = new TypeNameProvider(md);

        var api = new List<string>();
        foreach (var handle in md.TypeDefinitions)
        {
            var td = md.GetTypeDefinition(handle);
            var visibility = td.Attributes & TypeAttributes.VisibilityMask;
            bool visible = visibility == TypeAttributes.Public || visibility == TypeAttributes.NestedPublic ||
                           visibility == TypeAttributes.NestedFamily || visibility == TypeAttributes.NestedFamORAssem;
            if (!visible) continue;
            var typeName = provider.GetTypeFromDefinition(md, handle, 0);
            api.Add($"T {typeName} {visibility} {(td.Attributes & TypeAttributes.Interface) != 0}");
            foreach (var mh in td.GetMethods())
            {
                var mdef = md.GetMethodDefinition(mh);
                var acc = mdef.Attributes & MethodAttributes.MemberAccessMask;
                if (acc != MethodAttributes.Public && acc != MethodAttributes.Family && acc != MethodAttributes.FamORAssem) continue;
                var sig = mdef.DecodeSignature(provider, null);
                api.Add($"M {typeName}.{md.GetString(mdef.Name)}({string.Join(",", sig.ParameterTypes)})->{sig.ReturnType} {acc}");
            }
        }
        api.Sort(StringComparer.Ordinal);

        var il = new List<string>();
        foreach (var handle in md.MethodDefinitions)
        {
            var mdef = md.GetMethodDefinition(handle);
            if (mdef.RelativeVirtualAddress == 0) continue;
            var ilBytes = peReader.GetMethodBody(mdef.RelativeVirtualAddress).GetILBytes();
            il.Add($"{md.GetString(mdef.Name)}|0x{MetadataTokens.GetToken(handle):x8}|{Sha256(ilBytes)}");
        }
        il.Sort(StringComparer.Ordinal);

        var refs = new List<string>();
        foreach (var handle in md.AssemblyReferences)
        {
            var ar = md.GetAssemblyReference(handle);
            refs.Add($"{md.GetString(ar.Name)},{ar.Version},{ar.Flags}");
        }
        refs.Sort(StringComparer.Ordinal);

        string infoVersion = "";
        var ad = md.GetAssemblyDefinition();
        foreach (var handle in ad.GetCustomAttributes())
        {
            var ca = md.GetCustomAttribute(handle);
            var ctor = ca.Constructor;
            if (ctor.Kind != HandleKind.MemberReference) continue;
            var mr = md.GetMemberReference((MemberReferenceHandle)ctor);
            string tn = mr.Parent.Kind == HandleKind.TypeReference
                ? provider.GetTypeFromReference(md, (TypeReferenceHandle)mr.Parent, 0)
                : provider.GetTypeFromDefinition(md, (TypeDefinitionHandle)mr.Parent, 0);
            if (!tn.EndsWith("AssemblyInformationalVersionAttribute", StringComparison.Ordinal)) continue;
            var value = ca.DecodeValue(provider);
            if (value.FixedArguments.Length > 0) infoVersion = value.FixedArguments[0].Value?.ToString() ?? "";
        }

        string HashLines(IEnumerable<string> lines) => Sha256(Encoding.UTF8.GetBytes(string.Join("\n", lines)));
        var apiHash = HashLines(api);
        var ilHash = HashLines(il);
        var refsHash = HashLines(refs);
        var combined = Sha256(Encoding.UTF8.GetBytes(apiHash + "\n" + ilHash + "\n" + refsHash));

        var fp = new JsonObject
        {
            ["path"] = dll,
            ["sha256"] = Sha256(fileBytes),
            ["size"] = fileBytes.Length,
            ["assemblyName"] = md.GetString(ad.Name),
            ["assemblyVersion"] = ad.Version.ToString(),
            ["informationalVersion"] = infoVersion,
            ["mvid"] = md.GetGuid(md.GetModuleDefinition().Mvid).ToString(),
            ["publicApiEntryCount"] = api.Count,
            ["methodBodyCount"] = il.Count,
            ["assemblyReferenceCount"] = refs.Count,
            ["publicApiSha256"] = apiHash,
            ["methodBodyIlSha256"] = ilHash,
            ["assemblyReferencesSha256"] = refsHash,
            ["combinedSha256"] = combined
        };
        Console.Out.WriteLine(fp.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    private static int Diff(string pathA, string pathB)
    {
        var a = JsonNode.Parse(File.ReadAllText(pathA)).AsObject();
        var b = JsonNode.Parse(File.ReadAllText(pathB)).AsObject();
        var result = new JsonObject();

        result["sha256"] = new JsonObject { ["a"] = a["sha256"].GetValue<string>(), ["b"] = b["sha256"].GetValue<string>(), ["equal"] = a["sha256"].GetValue<string>() == b["sha256"].GetValue<string>() };
        result["size"] = new JsonObject { ["a"] = a["size"].GetValue<int>(), ["b"] = b["size"].GetValue<int>(), ["equal"] = a["size"].GetValue<int>() == b["size"].GetValue<int>() };

        // API diff (normalized textual keys)
        var apiA = ApiKeys(a["publicApi"].AsArray());
        var apiB = ApiKeys(b["publicApi"].AsArray());
        var removed = apiA.Except(apiB).OrderBy(x => x).ToList();
        var added = apiB.Except(apiA).OrderBy(x => x).ToList();
        result["api"] = new JsonObject
        {
            ["countA"] = apiA.Count,
            ["countB"] = apiB.Count,
            ["removed"] = new JsonArray(removed.Select(x => (JsonNode)x).ToArray()),
            ["added"] = new JsonArray(added.Select(x => (JsonNode)x).ToArray()),
            ["identical"] = removed.Count == 0 && added.Count == 0
        };

        // Method body diff
        var mbA = MethodMap(a["methodBodies"].AsArray());
        var mbB = MethodMap(b["methodBodies"].AsArray());
        var changed = new JsonArray();
        var ilIdentical = true;
        foreach (var key in mbA.Keys.Intersect(mbB.Keys).OrderBy(x => x))
        {
            if (mbA[key] != mbB[key])
            {
                ilIdentical = false;
                changed.Add(new JsonObject { ["method"] = key, ["a"] = mbA[key], ["b"] = mbB[key] });
            }
        }
        result["methodBodies"] = new JsonObject
        {
            ["countA"] = mbA.Count,
            ["countB"] = mbB.Count,
            ["onlyInA"] = new JsonArray(mbA.Keys.Except(mbB.Keys).OrderBy(x => x).Select(x => (JsonNode)x).ToArray()),
            ["onlyInB"] = new JsonArray(mbB.Keys.Except(mbA.Keys).OrderBy(x => x).Select(x => (JsonNode)x).ToArray()),
            ["changed"] = changed,
            ["identical"] = ilIdentical && !mbA.Keys.Except(mbB.Keys).Any() && !mbB.Keys.Except(mbA.Keys).Any()
        };

        // PDB diff
        var pdbA = a["pdb"].AsObject();
        var pdbB = b["pdb"].AsObject();
        var srcA = EmbeddedMap(pdbA["embeddedSources"].AsArray());
        var srcB = EmbeddedMap(pdbB["embeddedSources"].AsArray());
        var srcChanged = new JsonArray();
        foreach (var key in srcA.Keys.Intersect(srcB.Keys).OrderBy(x => x))
        {
            if (srcA[key] != srcB[key]) srcChanged.Add(new JsonObject { ["document"] = key, ["a"] = srcA[key], ["b"] = srcB[key] });
        }
        result["pdb"] = new JsonObject
        {
            ["embeddedA"] = pdbA["embedded"].GetValue<bool>(),
            ["embeddedB"] = pdbB["embedded"].GetValue<bool>(),
            ["embeddedPdbSha256A"] = pdbA["embeddedPdbSha256"]?.ToString(),
            ["embeddedPdbSha256B"] = pdbB["embeddedPdbSha256"]?.ToString(),
            ["sourceLinkA"] = pdbA["sourceLink"]?.ToString(),
            ["sourceLinkB"] = pdbB["sourceLink"]?.ToString(),
            ["compilationOptionsA"] = pdbA["compilationOptions"]?.ToString(),
            ["compilationOptionsB"] = pdbB["compilationOptions"]?.ToString(),
            ["metadataReferencesEqual"] = JsonNode.DeepEquals(pdbA["compilationMetadataReferences"], pdbB["compilationMetadataReferences"]),
            ["embeddedSourceCountA"] = srcA.Count,
            ["embeddedSourceCountB"] = srcB.Count,
            ["embeddedSourcesChanged"] = srcChanged,
            ["embeddedSourcesOnlyInA"] = new JsonArray(srcA.Keys.Except(srcB.Keys).OrderBy(x => x).Select(x => (JsonNode)x).ToArray()),
            ["embeddedSourcesOnlyInB"] = new JsonArray(srcB.Keys.Except(srcA.Keys).OrderBy(x => x).Select(x => (JsonNode)x).ToArray())
        };

        // Assembly attributes diff
        var attrA = AttrMap(a["assembly"]["assemblyAttributes"].AsArray());
        var attrB = AttrMap(b["assembly"]["assemblyAttributes"].AsArray());
        var attrDiff = new JsonArray();
        foreach (var key in attrA.Keys.Union(attrB.Keys).OrderBy(x => x))
        {
            string va = attrA.TryGetValue(key, out var x1) ? x1 : "<absent>";
            string vb = attrB.TryGetValue(key, out var x2) ? x2 : "<absent>";
            if (va != vb) attrDiff.Add(new JsonObject { ["attribute"] = key, ["a"] = va, ["b"] = vb });
        }
        result["assemblyAttributesDiffering"] = attrDiff;

        var opts = new JsonSerializerOptions { WriteIndented = true };
        Console.Out.WriteLine(result.ToJsonString(opts));
        return 0;
    }

    private static HashSet<string> ApiKeys(JsonArray arr)
    {
        var set = new HashSet<string>();
        foreach (var node in arr)
        {
            var o = node.AsObject();
            string kind = o["kind"].GetValue<string>();
            switch (kind)
            {
                case "type":
                    set.Add($"T {o["name"]} : {o["base"]} [{string.Join(",", o["interfaces"].AsArray().Select(x => x.GetValue<string>()))}] {o["flags"]} {o["visibility"]}");
                    break;
                case "method":
                    set.Add($"M {o["type"]}.{o["name"]}({string.Join(",", o["parameters"].AsArray().Select(x => x.GetValue<string>()))}) -> {o["returnType"]} [{o["visibility"]}{(o["static"].GetValue<bool>() ? ",static" : "")}{(o["virtual"].GetValue<bool>() ? ",virtual" : "")}{(o["abstract"].GetValue<bool>() ? ",abstract" : "")}] gp={o["genericParameterCount"]}");
                    break;
                case "field":
                    set.Add($"F {o["type"]}.{o["name"]} : {o["signature"]} [{o["visibility"]}{(o["static"].GetValue<bool>() ? ",static" : "")}]");
                    break;
                case "property":
                    set.Add($"P {o["type"]}.{o["name"]} : {o["signature"]}");
                    break;
                case "event":
                    set.Add($"E {o["type"]}.{o["name"]} : {o["typeOfEvent"]}");
                    break;
            }
        }
        return set;
    }

    private static Dictionary<string, string> MethodMap(JsonArray arr)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var node in arr)
        {
            var o = node.AsObject();
            d[o["name"].GetValue<string>() + "|" + o["token"].GetValue<string>()] = o["ilSha256"].GetValue<string>() + "|" + o["ilLength"].GetValue<int>();
        }
        return d;
    }

    private static Dictionary<string, string> EmbeddedMap(JsonArray arr)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var node in arr)
        {
            var o = node.AsObject();
            d[o["document"].GetValue<string>()] = $"len={o["uncompressedLength"]} sha={o["contentSha256"]} crlf={o["crlfCount"]} lf={o["lfOnlyCount"]}";
        }
        return d;
    }

    private static Dictionary<string, string> AttrMap(JsonArray arr)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var node in arr)
        {
            var o = node.AsObject();
            d[o["type"].GetValue<string>()] = o["value"].ToString();
        }
        return d;
    }
}
