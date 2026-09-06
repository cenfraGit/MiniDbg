using MiniDbg.Interop;
using MiniDbg.Symbols;

namespace MiniDbg.Session;

/// turns an ICorDebugValue into something readable, and walks into it.
///
/// field names come from the pe metadata we already have open for each module, which is
/// why there is no IMetaDataImport interop anywhere in this project.
public sealed class ValueExplorer
{
    readonly Func<string, SymbolReader?> _symbolsFor;

    public ValueExplorer(Func<string, SymbolReader?> symbolsFor) => _symbolsFor = symbolsFor;

    /// follows references and unboxes until we reach something with content
    public ICorDebugValue? Unwrap(ICorDebugValue? value)
    {
        for (var guard = 0; value != null && guard < 8; guard++)
        {
            if (value is ICorDebugReferenceValue reference)
            {
                reference.IsNull(out var isNull);
                if (isNull != 0) return null;
                if (reference.Dereference(out var target) < 0 || target == null) return null;
                value = target;
                continue;
            }

            if (value is ICorDebugBoxValue box)
            {
                if (box.GetObject(out var unboxed) < 0 || unboxed == null) return value;
                value = (ICorDebugValue)unboxed;
                continue;
            }

            return value;
        }

        return value;
    }

    public string Format(ICorDebugValue? value)
    {
        if (value == null) return "null";

        try
        {
            value.GetElementType(out var elementType);

            if (elementType is CorElementType.Class or CorElementType.Object
                or CorElementType.String or CorElementType.SzArray or CorElementType.Array)
            {
                if (value is ICorDebugReferenceValue reference)
                {
                    reference.IsNull(out var isNull);
                    if (isNull != 0) return "null";
                }

                var target = Unwrap(value);
                if (target == null) return "null";
                if (!ReferenceEquals(target, value)) return Format(target);
            }

            if (value is ICorDebugStringValue str)
            {
                str.GetLength(out var length);
                if (length == 0) return "\"\"";
                var buffer = new char[length + 1];
                str.GetString(length + 1, out var written, buffer);
                return "\"" + new string(buffer, 0, (int)Math.Min(length, written)) + "\"";
            }

            if (value is ICorDebugArrayValue array)
            {
                array.GetCount(out var count);
                array.GetElementTypeOfArray(out var elem);
                return $"{elem}[{count}]";
            }

            if (value is ICorDebugObjectValue obj)
                return "{" + (TypeNameOf(obj) ?? "object") + "}";

            return ValuePrinter.Format(value);
        }
        catch (Exception ex)
        {
            return $"<error: {ex.Message}>";
        }
    }

    /// GetFieldValue wants the class that declares the field, which for an inherited
    /// field is a base type, not the object's own class
    static ICorDebugClass? ClassFor(ICorDebugModule module, ICorDebugClass own, uint ownToken, uint declaringToken)
    {
        if (declaringToken == ownToken) return own;
        try
        {
            return module.GetClassFromToken(declaringToken, out var resolved) >= 0 ? resolved : null;
        }
        catch { return null; }
    }

    string? TypeNameOf(ICorDebugObjectValue obj)
    {
        try
        {
            obj.GetClass(out var klass);
            klass.GetToken(out var typeDef);
            klass.GetModule(out var module);
            return _symbolsFor(DebugSession.GetModuleName(module))?.GetTypeName(typeDef);
        }
        catch { return null; }
    }

    /// the fields of an object, or the elements of an array
    public IReadOnlyList<LocalVariable> Children(ICorDebugValue? value)
    {
        var children = new List<LocalVariable>();
        var target = Unwrap(value);
        if (target == null) return children;

        try
        {
            if (target is ICorDebugArrayValue array)
            {
                array.GetCount(out var count);
                for (uint i = 0; i < Math.Min(count, 200); i++)
                {
                    if (array.GetElementAtPosition(i, out var element) < 0 || element == null) continue;
                    children.Add(new LocalVariable($"[{i}]", Format(element), IsArgument: false));
                }
                return children;
            }

            if (target is ICorDebugObjectValue obj)
            {
                obj.GetClass(out var klass);
                klass.GetToken(out var typeDef);
                klass.GetModule(out var module);

                var symbols = _symbolsFor(DebugSession.GetModuleName(module));
                if (symbols == null) return children;

                foreach (var (token, name, declaring) in symbols.GetFields(typeDef))
                {
                    var owner = ClassFor(module, klass, typeDef, declaring);
                    if (owner == null) continue;
                    if (obj.GetFieldValue(owner, token, out var field) < 0 || field == null) continue;
                    children.Add(new LocalVariable(name, Format(field), IsArgument: false));
                }
            }
        }
        catch { }

        return children;
    }

    /// walks "Home.City" or "[2].Name" from a starting value.
    /// deliberately a path navigator, not an expression evaluator: no method calls, no
    /// arithmetic, nothing that could run code inside the debuggee.
    public ICorDebugValue? Resolve(ICorDebugValue? root, string path, out string error)
    {
        error = "";
        var current = root;

        foreach (var step in SplitPath(path))
        {
            current = Unwrap(current);
            if (current == null) { error = "null reference along the path"; return null; }

            if (step.StartsWith('['))
            {
                if (!int.TryParse(step.Trim('[', ']'), out var index))
                {
                    error = $"bad index {step}";
                    return null;
                }
                if (current is not ICorDebugArrayValue array) { error = "not an array"; return null; }

                array.GetCount(out var count);
                if (index < 0 || index >= count)
                {
                    error = $"index {index} out of range (count {count})";
                    return null;
                }
                if (array.GetElementAtPosition((uint)index, out var element) < 0 || element == null)
                {
                    error = $"could not read element {index}";
                    return null;
                }
                current = element;
                continue;
            }

            if (current is not ICorDebugObjectValue obj)
            {
                error = $"{step} is not a field of that value";
                return null;
            }

            obj.GetClass(out var klass);
            klass.GetToken(out var typeDef);
            klass.GetModule(out var module);

            var symbols = _symbolsFor(DebugSession.GetModuleName(module));
            var fields = symbols?.GetFields(typeDef) ?? [];
            var match = fields.FirstOrDefault(f => string.Equals(f.Name, step, StringComparison.Ordinal));

            if (match.Token == 0) { error = $"no field named {step}"; return null; }

            var owner = ClassFor(module, klass, typeDef, match.DeclaringType);
            if (owner == null || obj.GetFieldValue(owner, match.Token, out var value) < 0 || value == null)
            {
                error = $"could not read field {step}";
                return null;
            }
            current = value;
        }

        return current;
    }

    static IEnumerable<string> SplitPath(string path)
    {
        var token = new System.Text.StringBuilder();

        foreach (var c in path)
        {
            switch (c)
            {
                case '.':
                    if (token.Length > 0) { yield return token.ToString(); token.Clear(); }
                    break;
                case '[':
                    if (token.Length > 0) { yield return token.ToString(); token.Clear(); }
                    token.Append(c);
                    break;
                case ']':
                    token.Append(c);
                    yield return token.ToString();
                    token.Clear();
                    break;
                default:
                    token.Append(c);
                    break;
            }
        }

        if (token.Length > 0) yield return token.ToString();
    }
}
