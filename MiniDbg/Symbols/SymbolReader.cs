using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Reflection.Metadata.Ecma335;

namespace MiniDbg.Symbols;

// reads a portable pdb sitting next to a managed module. two jobs:
//   file:line  -> (method token, il offset)   so we can place a breakpoint
//   method+ip  -> local slot names            so we can label locals
public sealed class SymbolReader : IDisposable
{
    readonly MetadataReaderProvider? _provider;
    readonly MetadataReader? _pdb;
    // the pe metadata is a separate file from the pdb; parameter names live there
    readonly PEReader? _pe;
    readonly MetadataReader? _md;

    public string ModulePath { get; }
    public string PdbPath { get; }
    public bool HasSymbols => _pdb != null;

    SymbolReader(string modulePath, string pdbPath, MetadataReaderProvider? provider)
    {
        ModulePath = modulePath;
        PdbPath = pdbPath;
        _provider = provider;
        _pdb = provider?.GetMetadataReader();

        try
        {
            // read a copy so we never hold a lock on a dll the debuggee has loaded
            _pe = new PEReader(new MemoryStream(File.ReadAllBytes(modulePath)));
            _md = _pe.GetMetadataReader();
        }
        catch { _pe = null; _md = null; }
    }

    // maps il argument index -> name. index 0 is 'this' for instance methods.
    public Dictionary<int, string> GetParameterNames(uint methodToken)
    {
        var result = new Dictionary<int, string>();
        if (_md == null) return result;

        try
        {
            var handle = (MethodDefinitionHandle)MetadataTokens.Handle((int)methodToken);
            var def = _md.GetMethodDefinition(handle);
            var isStatic = (def.Attributes & MethodAttributes.Static) != 0;
            if (!isStatic) result[0] = "this";

            foreach (var ph in def.GetParameters())
            {
                var prm = _md.GetParameter(ph);
                if (prm.SequenceNumber == 0) continue; // that slot is the return value
                var index = isStatic ? prm.SequenceNumber - 1 : prm.SequenceNumber;
                result[index] = _md.GetString(prm.Name);
            }
        }
        catch { }

        return result;
    }

    public bool KnowsMethod(uint methodToken)
    {
        if (_pdb == null) return false;
        try
        {
            var handle = (MethodDefinitionHandle)MetadataTokens.Handle((int)methodToken);
            var info = _pdb.GetMethodDebugInformation(handle.ToDebugInformationHandle());
            return !info.SequencePointsBlob.IsNil;
        }
        catch { return false; }
    }

    /// "Type.Method" for a method token, used to label stack frames.
    /// this comes from the pe metadata, not the pdb, so it works even for frames whose
    /// source we cannot show.
    public string? GetMethodName(uint methodToken)
    {
        if (_md == null) return null;

        try
        {
            var handle = (MethodDefinitionHandle)MetadataTokens.Handle((int)methodToken);
            var method = _md.GetMethodDefinition(handle);
            var type = _md.GetTypeDefinition(method.GetDeclaringType());
            return $"{_md.GetString(type.Name)}.{_md.GetString(method.Name)}";
        }
        catch { return null; }
    }

    public string? GetTypeName(uint typeDefToken)
    {
        if (_md == null) return null;

        try
        {
            var handle = (TypeDefinitionHandle)MetadataTokens.Handle((int)typeDefToken);
            var type = _md.GetTypeDefinition(handle);
            var ns = _md.GetString(type.Namespace);
            var name = _md.GetString(type.Name);
            return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
        }
        catch { return null; }
    }

    /// the named values of an enum, or null when the type is not an enum
    public (List<(string Name, long Value)> Members, bool Flags)? GetEnumMembers(uint typeDefToken)
    {
        if (_md == null) return null;

        try
        {
            var type = _md.GetTypeDefinition((TypeDefinitionHandle)MetadataTokens.Handle((int)typeDefToken));
            if (type.BaseType.Kind != HandleKind.TypeReference) return null;
            var baseType = _md.GetTypeReference((TypeReferenceHandle)type.BaseType);
            if (_md.GetString(baseType.Name) != "Enum" || _md.GetString(baseType.Namespace) != "System") return null;

            var members = new List<(string, long)>();
            foreach (var handle in type.GetFields())
            {
                var field = _md.GetFieldDefinition(handle);
                if ((field.Attributes & FieldAttributes.Literal) == 0) continue;
                var constant = _md.GetConstant(field.GetDefaultValue());
                var raw = _md.GetBlobReader(constant.Value).ReadConstant(constant.TypeCode);
                members.Add((_md.GetString(field.Name), raw is ulong u ? unchecked((long)u) : Convert.ToInt64(raw)));
            }

            var flags = false;
            foreach (var handle in type.GetCustomAttributes())
            {
                var attribute = _md.GetCustomAttribute(handle);
                if (attribute.Constructor.Kind != HandleKind.MemberReference) continue;
                var ctor = _md.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
                if (ctor.Parent.Kind == HandleKind.TypeReference
                    && _md.GetString(_md.GetTypeReference((TypeReferenceHandle)ctor.Parent).Name) == "FlagsAttribute")
                    flags = true;
            }

            return (members, flags);
        }
        catch { return null; }
    }

    /// instance fields of a type *and its base types*, with the tokens
    /// ICorDebugObjectValue.GetFieldValue needs and the type that declares each one.
    /// an exception object, for example, keeps its text in Exception._message, several
    /// levels above the concrete type.
    public List<(uint Token, string Name, uint DeclaringType)> GetFields(uint typeDefToken)
    {
        var fields = new List<(uint, string, uint)>();
        if (_md == null) return fields;

        var current = typeDefToken;

        for (var depth = 0; depth < 16 && current != 0; depth++)
        {
            try
            {
                var handle = (TypeDefinitionHandle)MetadataTokens.Handle((int)current);
                var type = _md.GetTypeDefinition(handle);

                foreach (var fh in type.GetFields())
                {
                    var field = _md.GetFieldDefinition(fh);
                    if ((field.Attributes & FieldAttributes.Static) != 0) continue;
                    fields.Add(((uint)MetadataTokens.GetToken(fh), _md.GetString(field.Name), current));
                }

                // only follow the chain while it stays inside this module
                current = type.BaseType.Kind == HandleKind.TypeDefinition
                    ? (uint)MetadataTokens.GetToken(type.BaseType)
                    : 0;
            }
            catch { break; }
        }

        return fields;
    }

    /// loads a module even when it has no pdb. framework assemblies ship without one,
    /// but their *metadata* is what gives exception and field types their names, so a
    /// metadata-only reader is still worth having.
    public static SymbolReader? TryLoad(string modulePath)
    {
        if (!File.Exists(modulePath)) return null;

        MetadataReaderProvider? provider = null;
        var pdbPath = Path.ChangeExtension(modulePath, ".pdb");

        if (File.Exists(pdbPath))
        {
            try
            {
                provider = MetadataReaderProvider.FromPortablePdbStream(
                    new MemoryStream(File.ReadAllBytes(pdbPath)));
                _ = provider.GetMetadataReader();
            }
            catch
            {
                // windows pdb or unreadable: fall back to metadata only
                provider = null;
            }
        }

        try { return new SymbolReader(modulePath, pdbPath, provider); }
        catch { return null; }
    }

    /// finds a method by "Type.Method" or bare "Method" and returns the first real
    /// statement in it, skipping the prologue. needs both halves: metadata to match the
    /// name, the pdb to find where the body actually starts.
    public List<(uint Token, uint IlOffset, int Line)> ResolveMethod(string spec)
    {
        var results = new List<(uint, uint, int)>();
        if (_md == null || _pdb == null) return results;

        var dot = spec.LastIndexOf('.');
        var wantType = dot > 0 ? spec[..dot] : null;
        var wantMethod = dot > 0 ? spec[(dot + 1)..] : spec;

        foreach (var handle in _md.MethodDefinitions)
        {
            try
            {
                var method = _md.GetMethodDefinition(handle);
                if (!string.Equals(_md.GetString(method.Name), wantMethod, StringComparison.Ordinal)) continue;

                if (wantType != null)
                {
                    var type = _md.GetTypeDefinition(method.GetDeclaringType());
                    var typeName = _md.GetString(type.Name);
                    var ns = _md.GetString(type.Namespace);
                    var full = string.IsNullOrEmpty(ns) ? typeName : ns + "." + typeName;
                    if (!string.Equals(typeName, wantType, StringComparison.Ordinal) &&
                        !string.Equals(full, wantType, StringComparison.Ordinal)) continue;
                }

                var token = (uint)MetadataTokens.GetToken(handle);
                var info = _pdb.GetMethodDebugInformation(handle.ToDebugInformationHandle());
                if (info.SequencePointsBlob.IsNil) continue;

                // the first point is the opening brace; the second is the first statement
                var points = info.GetSequencePoints().Where(sp => !sp.IsHidden).Take(2).ToList();
                if (points.Count == 0) continue;

                var chosen = points.Count > 1 ? points[1] : points[0];
                results.Add((token, (uint)chosen.Offset, chosen.StartLine));
            }
            catch { }
        }

        return results;
    }

    // a single source line can compile to several il offsets. "for (int i = 1; i <= 3; i++)"
    // emits the initializer, the increment and the condition all on the same line, so
    // binding only the lowest offset means the breakpoint fires once and never again.
    // consecutive sequence points on the same line are one contiguous chunk of codegen,
    // so collapse those runs and return one offset per distinct chunk.
    public List<(uint Token, uint IlOffset, int Line)> ResolveLineAll(string fileSpec, int line)
    {
        // metadata-only modules (framework assemblies) have no line table at all
        if (_pdb == null) return [];

        var bestLine = int.MaxValue;
        foreach (var handle in _pdb.MethodDebugInformation)
        {
            var info = _pdb.GetMethodDebugInformation(handle);
            if (info.SequencePointsBlob.IsNil) continue;
            foreach (var sp in info.GetSequencePoints())
            {
                if (sp.IsHidden || !DocumentMatches(sp.Document, fileSpec)) continue;
                if (sp.StartLine >= line && sp.StartLine < bestLine) bestLine = sp.StartLine;
            }
        }
        if (bestLine == int.MaxValue) return new();

        var results = new List<(uint, uint, int)>();
        foreach (var handle in _pdb.MethodDebugInformation)
        {
            var info = _pdb.GetMethodDebugInformation(handle);
            if (info.SequencePointsBlob.IsNil) continue;

            var token = (uint)MetadataTokens.GetToken(handle.ToDefinitionHandle());
            var previousWasMatch = false;

            foreach (var sp in info.GetSequencePoints())
            {
                if (sp.IsHidden) continue;
                var match = DocumentMatches(sp.Document, fileSpec) && sp.StartLine == bestLine;
                if (match && !previousWasMatch) results.Add((token, (uint)sp.Offset, bestLine));
                previousWasMatch = match;
            }
        }
        return results;
    }

    // every il range belonging to the line the given ip sits on. a line like
    // "for (int i = 1; i <= 3; i++)" owns several disjoint chunks, and StepRange takes
    // an array precisely so one line step can cover all of them at once. passing only
    // the chunk under the ip makes "next" land back on the same line.
    public List<(uint Start, uint End)> GetLineRanges(uint methodToken, uint ilOffset)
    {
        var ranges = new List<(uint, uint)>();
        if (_pdb == null) return ranges;

        try
        {
            var handle = (MethodDefinitionHandle)MetadataTokens.Handle((int)methodToken);
            var info = _pdb.GetMethodDebugInformation(handle.ToDebugInformationHandle());
            if (info.SequencePointsBlob.IsNil) return ranges;

            var points = info.GetSequencePoints().Where(sp => !sp.IsHidden).ToList();
            if (points.Count == 0) return ranges;

            var index = -1;
            for (var i = 0; i < points.Count; i++)
                if ((uint)points[i].Offset <= ilOffset) index = i;
            if (index < 0) return ranges;

            var line = points[index].StartLine;

            for (var i = 0; i < points.Count; i++)
            {
                if (points[i].StartLine != line) continue;
                var runStart = (uint)points[i].Offset;
                while (i + 1 < points.Count && points[i + 1].StartLine == line) i++;
                var runEnd = i + 1 < points.Count ? (uint)points[i + 1].Offset : uint.MaxValue;
                ranges.Add((runStart, runEnd));
            }
        }
        catch { }

        return ranges;
    }

    /// every source file the compiler recorded, as the paths it saw at build time
    public IEnumerable<string> Documents()
    {
        if (_pdb == null) yield break;
        foreach (var handle in _pdb.Documents)
            yield return _pdb.GetString(_pdb.GetDocument(handle).Name);
    }

    /// the source file holding Main, so the tui has something to show before the first stop
    public string? EntryPointDocument()
    {
        var token = _pe?.PEHeaders.CorHeader?.EntryPointTokenOrRelativeVirtualAddress ?? 0;
        return token != 0 && TryGetLineForOffset((uint)token, uint.MaxValue, out var file, out _) ? file : null;
    }

    public bool TryGetLineForOffset(uint methodToken, uint ilOffset, out string file, out int line)
    {
        file = "";
        line = 0;
        if (_pdb == null) return false;

        try
        {
            var mdHandle = (MethodDefinitionHandle)MetadataTokens.Handle((int)methodToken);
            var info = _pdb.GetMethodDebugInformation(mdHandle.ToDebugInformationHandle());
            if (info.SequencePointsBlob.IsNil) return false;

            var found = false;
            foreach (var sp in info.GetSequencePoints())
            {
                if (sp.IsHidden) continue;
                if ((uint)sp.Offset > ilOffset) continue;
                file = _pdb.GetString(_pdb.GetDocument(sp.Document).Name);
                line = sp.StartLine;
                found = true;
            }
            return found;
        }
        catch
        {
            // a token from another module: not ours to resolve
            return false;
        }
    }

    // slot index -> name, for scopes covering the current ip
    public Dictionary<int, string> GetLocalNames(uint methodToken, uint ilOffset)
    {
        var names = new Dictionary<int, string>();
        if (_pdb == null) return names;

        var mdHandle = (MethodDefinitionHandle)MetadataTokens.Handle((int)methodToken);

        foreach (var scopeHandle in _pdb.GetLocalScopes(mdHandle))
        {
            var scope = _pdb.GetLocalScope(scopeHandle);
            if (ilOffset < (uint)scope.StartOffset || ilOffset >= (uint)scope.EndOffset) continue;

            foreach (var varHandle in scope.GetLocalVariables())
            {
                var v = _pdb.GetLocalVariable(varHandle);
                names[v.Index] = _pdb.GetString(v.Name);
            }
        }
        return names;
    }

    bool DocumentMatches(DocumentHandle handle, string fileSpec)
    {
        if (_pdb == null) return false;

        var full = _pdb.GetString(_pdb.GetDocument(handle).Name);
        if (full.Equals(fileSpec, StringComparison.OrdinalIgnoreCase)) return true;
        // let the user type just "Program.cs"
        return Path.GetFileName(full).Equals(Path.GetFileName(fileSpec), StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        _provider?.Dispose();
        _pe?.Dispose();
    }
}
