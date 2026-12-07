using System.Globalization;
using System.Runtime.InteropServices;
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
                return ArrayTypeName(array, withSizes: true);

            if (value is ICorDebugObjectValue obj)
                return FormatObject(obj);

            return ValuePrinter.Format(value);
        }
        catch (Exception ex)
        {
            return $"<error: {ex.Message}>";
        }
    }

    static readonly HashSet<string> PrimitiveWrappers =
    [
        "System.Boolean", "System.Char", "System.SByte", "System.Byte", "System.Int16", "System.UInt16",
        "System.Int32", "System.UInt32", "System.Int64", "System.UInt64", "System.Single", "System.Double",
        "System.IntPtr", "System.UIntPtr",
    ];

    /// structs and objects. the common framework value types are shown as the value they
    /// hold; everything else is shown by type name and can be expanded.
    string FormatObject(ICorDebugObjectValue obj)
    {
        var name = TypeNameOf(obj) ?? "object";
        var shown = GenericName(obj) ?? name;

        if (PrimitiveWrappers.Contains(name)) return Format(Field(obj, "m_value"));

        switch (name)
        {
            case "System.Decimal":
                if (Number(Field(obj, "_flags")) is { } flags && Number(Field(obj, "_hi32")) is { } hi
                    && Number(Field(obj, "_lo64")) is { } lo)
                    return new decimal((int)lo, (int)(lo >> 32), (int)hi, flags < 0, (byte)((flags >> 16) & 0xFF))
                        .ToString(CultureInfo.InvariantCulture);
                break;

            case "System.DateTime":
                if (Number(Field(obj, "_dateData")) is { } data)
                {
                    // the top two bits are the kind, the rest are ticks
                    var text = DateText(data & 0x3FFFFFFFFFFFFFFFL);
                    return ((data >> 62) & 3) == 1 ? text + "Z" : text;
                }
                break;

            case "System.DateTimeOffset":
                // stored as utc ticks plus an offset in minutes
                if (Field(obj, "_dateTime") is ICorDebugObjectValue utc && Number(Field(utc, "_dateData")) is { } utcData
                    && Number(Field(obj, "_offsetMinutes")) is { } minutes)
                {
                    var local = (utcData & 0x3FFFFFFFFFFFFFFFL) + minutes * TimeSpan.TicksPerMinute;
                    return $"{DateText(local)} {(minutes < 0 ? "-" : "+")}{Math.Abs(minutes) / 60:00}:{Math.Abs(minutes) % 60:00}";
                }
                break;

            case "System.TimeSpan":
                if (Number(Field(obj, "_ticks")) is { } span) return new TimeSpan(span).ToString("c", CultureInfo.InvariantCulture);
                break;

            case "System.Guid":
                var g = "_a _b _c _d _e _f _g _h _i _j _k".Split(' ').Select(f => Number(Field(obj, f))).ToArray();
                if (g.All(v => v != null))
                    return new Guid((int)g[0]!.Value, (short)g[1]!.Value, (short)g[2]!.Value, (byte)g[3]!.Value, (byte)g[4]!.Value,
                        (byte)g[5]!.Value, (byte)g[6]!.Value, (byte)g[7]!.Value, (byte)g[8]!.Value, (byte)g[9]!.Value,
                        (byte)g[10]!.Value).ToString();
                break;

            case "System.Collections.Generic.KeyValuePair`2":
                if (Field(obj, "key") is { } key && Field(obj, "value") is { } val) return $"[{Format(key)}, {Format(val)}]";
                break;

            case "System.Nullable`1":
                if (Field(obj, "hasValue") is { } has)
                    return Format(has) == "True" ? Format(Field(obj, "value")) : "null";
                break;

            case "System.Collections.Generic.List`1" or "System.Collections.Generic.Queue`1"
                or "System.Collections.Generic.Stack`1" or "System.Collections.Generic.Dictionary`2"
                or "System.Collections.Generic.HashSet`1":
                if (CountOfObject(obj) is { } items) return $"{{{shown}}} Count = {items}";
                break;
        }

        if (name.StartsWith("System.ValueTuple`"))
        {
            var items = new List<string>();
            for (var i = 1; i <= 7 && Field(obj, "Item" + i) is { } item; i++) items.Add(Format(item));
            if (items.Count > 0) return "(" + string.Join(", ", items) + ")";
        }

        if (EnumText(obj) is { } enumText) return enumText;

        // an exception is mostly its message
        if (name.EndsWith("Exception") && Field(obj, "_message") is { } message && Format(message) != "null")
            return $"{{{shown}}} {Format(message)}";

        return "{" + shown + "}";
    }

    static string DateText(long ticks)
    {
        var text = new DateTime(ticks).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        var fraction = ticks % TimeSpan.TicksPerSecond;
        return fraction == 0 ? text : text + "." + fraction.ToString("D7").TrimEnd('0');
    }

    /// "List<int>" for an instance of a generic type, null for any other type. the type
    /// arguments are only known from the runtime's exact type, not from metadata.
    string? GenericName(ICorDebugObjectValue obj)
    {
        try
        {
            if (obj is not ICorDebugValue2 v2) return null;
            v2.GetExactType(out var type);
            var text = TypeText(type);
            return text != null && text.Contains('<') ? text : null;
        }
        catch { return null; }
    }

    string? TypeText(ICorDebugType type)
    {
        type.GetType(out var kind);
        if (ElementName(kind) is { Length: > 0 } primitive) return primitive;

        var arguments = new List<string>();
        type.EnumerateTypeParameters(out var parameters);
        var slot = new ICorDebugType[1];
        while (parameters.Next(1, slot, out var got) == 0 && got == 1)
            arguments.Add(TypeText(slot[0]) ?? "?");

        if (kind == CorElementType.SzArray) return (arguments.Count > 0 ? arguments[0] : "object") + "[]";

        type.GetClass(out var klass);
        klass.GetToken(out var typeDef);
        klass.GetModule(out var module);
        var name = _symbolsFor(DebugSession.GetModuleName(module))?.GetTypeName(typeDef);
        if (name == null) return null;
        if (arguments.Count == 0) return name;

        // List`1 -> List<int>; the namespace is noise once there are type arguments to read
        var tick = name.IndexOf('`');
        if (tick >= 0) name = name[..tick];
        name = name[(name.LastIndexOf('.') + 1)..];
        return $"{name}<{string.Join(", ", arguments)}>";
    }

    /// the enum member name, "A | B" for flags, or the plain number when nothing matches.
    /// null when the value is not an enum at all.
    string? EnumText(ICorDebugObjectValue obj)
    {
        try
        {
            obj.GetClass(out var klass);
            klass.GetToken(out var typeDef);
            klass.GetModule(out var module);
            if (_symbolsFor(DebugSession.GetModuleName(module))?.GetEnumMembers(typeDef) is not { } info) return null;
            if (Number(Field(obj, "value__")) is not { } value) return null;

            foreach (var (name, member) in info.Members)
                if (member == value) return name;

            if (info.Flags && value != 0)
            {
                var parts = new List<string>();
                var rest = value;
                foreach (var (name, member) in info.Members)
                {
                    if (member == 0 || (rest & member) != member) continue;
                    parts.Add(name);
                    rest &= ~member;
                }
                if (parts.Count > 0) return string.Join(" | ", parts) + (rest != 0 ? $" | {rest}" : "");
            }

            return value.ToString();
        }
        catch { return null; }
    }

    /// how many items an array or one of the common collections holds, or null
    public long? CountOf(ICorDebugValue? value)
    {
        var target = Unwrap(value);
        if (target is ICorDebugArrayValue array)
        {
            array.GetCount(out var length);
            return length;
        }

        return target is ICorDebugObjectValue obj ? CountOfObject(obj) : null;
    }

    long? CountOfObject(ICorDebugObjectValue obj)
    {
        switch (TypeNameOf(obj))
        {
            case "System.Collections.Generic.List`1" or "System.Collections.Generic.Queue`1"
                or "System.Collections.Generic.Stack`1":
                return Number(Field(obj, "_size"));
            case "System.Collections.Generic.Dictionary`2" or "System.Collections.Generic.HashSet`1":
                return Number(Field(obj, "_count")) - Number(Field(obj, "_freeCount"));
            default:
                return null;
        }
    }

    /// a program value as a plain .net value: bool, char, long, double, string or null.
    /// false when it is an object with no single value (use its fields instead).
    public bool TryScalar(ICorDebugValue? value, out object? scalar)
    {
        scalar = null;
        if (value == null) return false;

        try
        {
            if (value is ICorDebugReferenceValue reference)
            {
                reference.IsNull(out var isNull);
                if (isNull != 0) return true;
            }

            var target = Unwrap(value);
            if (target == null) return false;

            if (target is ICorDebugStringValue)
            {
                var text = Format(target);
                scalar = text.Length >= 2 ? text[1..^1] : "";
                return true;
            }

            if (target is ICorDebugObjectValue obj)
            {
                var name = TypeNameOf(obj) ?? "";
                if (PrimitiveWrappers.Contains(name)) return TryScalar(Field(obj, "m_value"), out scalar);

                if (name == "System.Nullable`1")
                {
                    if (Field(obj, "hasValue") is { } has && Format(has) == "True") return TryScalar(Field(obj, "value"), out scalar);
                    return Field(obj, "hasValue") != null;
                }

                // an enum is its number
                if (EnumText(obj) != null && Number(Field(obj, "value__")) is { } enumValue)
                {
                    scalar = enumValue;
                    return true;
                }
                return false;
            }

            if (target is ICorDebugArrayValue) return false;

            target.GetElementType(out var type);
            var shown = ValuePrinter.Format(target);
            switch (type)
            {
                case CorElementType.Boolean: scalar = shown == "True"; return true;
                case CorElementType.Char: scalar = shown[1]; return true;
                case CorElementType.R4 or CorElementType.R8:
                    scalar = double.Parse(shown, System.Globalization.CultureInfo.InvariantCulture);
                    return true;
                case CorElementType.U8:
                    // too big for a long: a double is the closest thing we can compare with
                    scalar = long.TryParse(shown, out var small) ? small : (double)ulong.Parse(shown);
                    return true;
                case CorElementType.I1 or CorElementType.U1 or CorElementType.I2 or CorElementType.U2
                    or CorElementType.I4 or CorElementType.U4 or CorElementType.I8:
                    scalar = long.Parse(shown);
                    return true;
                default:
                    return false;
            }
        }
        catch { return false; }
    }

    /// the local variable a bare name means when it is not a local of the frame itself:
    /// a variable a closure captured, a local of an async method, or a field of `this`
    public ICorDebugValue? FindHoisted(string name, IEnumerable<ICorDebugValue> containers)
    {
        foreach (var container in containers)
        {
            if (Unwrap(container) is not ICorDebugObjectValue obj) continue;
            var field = Field(obj, f => f == name) ?? Field(obj, f => f.StartsWith($"<{name}>5__", StringComparison.Ordinal));
            if (field != null) return field;
        }
        return null;
    }

    /// a field of an object by name, or null
    ICorDebugValue? Field(ICorDebugObjectValue obj, string name) => Field(obj, f => f == name);

    ICorDebugValue? Field(ICorDebugObjectValue obj, Func<string, bool> matches)
    {
        try
        {
            obj.GetClass(out var klass);
            klass.GetToken(out var typeDef);
            klass.GetModule(out var module);

            var fields = _symbolsFor(DebugSession.GetModuleName(module))?.GetFields(typeDef);
            var match = fields?.FirstOrDefault(f => matches(f.Name)) ?? default;
            if (match.Token == 0) return null;

            var owner = ClassFor(module, klass, typeDef, match.DeclaringType);
            return owner != null && obj.GetFieldValue(owner, match.Token, out var value) >= 0 ? value : null;
        }
        catch { return null; }
    }

    /// an integer value as a long (unsigned 64-bit values wrap), or null if it is not one
    long? Number(ICorDebugValue? value)
    {
        if (value == null) return null;
        var text = Format(value);
        if (long.TryParse(text, out var n)) return n;
        return ulong.TryParse(text, out var u) ? unchecked((long)u) : null;
    }

    static string ElementName(CorElementType type) => type switch
    {
        CorElementType.Boolean => "bool", CorElementType.Char => "char",
        CorElementType.I1 => "sbyte", CorElementType.U1 => "byte",
        CorElementType.I2 => "short", CorElementType.U2 => "ushort",
        CorElementType.I4 => "int", CorElementType.U4 => "uint",
        CorElementType.I8 => "long", CorElementType.U8 => "ulong",
        CorElementType.R4 => "float", CorElementType.R8 => "double",
        CorElementType.I => "nint", CorElementType.U => "nuint",
        CorElementType.String => "string",
        _ => "",
    };

    /// "int[3]", "int[2,2]", "Node[2]" or, with sizes off, the bare type "int[]". the
    /// runtime only tells us the element kind, so for objects the name comes from the first
    /// element and an empty array of objects is just "object".
    string ArrayTypeName(ICorDebugArrayValue array, bool withSizes)
    {
        array.GetRank(out var rank);
        array.GetCount(out var count);
        array.GetElementTypeOfArray(out var elem);

        var element = ElementName(elem);
        if (element.Length == 0)
        {
            element = "object";
            if (count > 0 && array.GetElementAtPosition(0, out var first) >= 0 && first != null)
            {
                var inner = Unwrap(first);
                if (inner is ICorDebugArrayValue nested) element = ArrayTypeName(nested, withSizes: false);
                else if (inner is ICorDebugStringValue) element = "string";
                else if (inner is ICorDebugObjectValue o && TypeNameOf(o) is { } n)
                    element = GenericName(o) ?? n[(n.LastIndexOf('.') + 1)..];
            }
        }

        string sizes;
        if (!withSizes) sizes = new string(',', (int)rank - 1);
        else if (rank <= 1) sizes = count.ToString();
        else
        {
            var buffer = Marshal.AllocHGlobal((int)rank * 4);
            try
            {
                array.GetDimensions(rank, buffer);
                sizes = string.Join(",", Enumerable.Range(0, (int)rank).Select(i => (uint)Marshal.ReadInt32(buffer, i * 4)));
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }

        return $"{element}[{sizes}]";
    }

    /// the elements of a list or the entries of a dictionary, or null for any other type
    IReadOnlyList<LocalVariable>? CollectionChildren(ICorDebugObjectValue obj)
    {
        var name = TypeNameOf(obj);
        var result = new List<LocalVariable>();

        if (name == "System.Collections.Generic.List`1")
        {
            if (Number(Field(obj, "_size")) is not { } size || Unwrap(Field(obj, "_items")) is not ICorDebugArrayValue items)
                return null;
            for (uint i = 0; i < Math.Min(size, 200); i++)
                if (items.GetElementAtPosition(i, out var element) >= 0 && element != null)
                    result.Add(new LocalVariable($"[{i}]", Format(element), IsArgument: false));
            return result;
        }

        if (name == "System.Collections.Generic.HashSet`1")
        {
            if (Number(Field(obj, "_count")) is not { } used || Unwrap(Field(obj, "_entries")) is not ICorDebugArrayValue slots)
                return null;
            for (uint i = 0; i < used && result.Count < 200; i++)
            {
                if (slots.GetElementAtPosition(i, out var slot) < 0 || slot is not ICorDebugObjectValue entry) continue;
                if (Number(Field(entry, "Next")) is < -1) continue;
                result.Add(new LocalVariable($"[{result.Count}]", Format(Field(entry, "Value")), IsArgument: false));
            }
            return result;
        }

        if (name is "System.Collections.Generic.Queue`1" or "System.Collections.Generic.Stack`1")
        {
            if (Number(Field(obj, "_size")) is not { } size || Unwrap(Field(obj, "_array")) is not ICorDebugArrayValue ring)
                return null;
            ring.GetCount(out var capacity);
            var isQueue = name.EndsWith("Queue`1");
            var head = isQueue ? Number(Field(obj, "_head")) ?? 0 : 0;
            for (long i = 0; i < Math.Min(size, 200) && capacity > 0; i++)
            {
                // a queue is a ring starting at its head. a stack lists its top first.
                var index = isQueue ? (head + i) % capacity : size - 1 - i;
                if (ring.GetElementAtPosition((uint)index, out var element) >= 0 && element != null)
                    result.Add(new LocalVariable($"[{i}]", Format(element), IsArgument: false));
            }
            return result;
        }

        if (name == "System.Collections.Generic.Dictionary`2")
        {
            if (Number(Field(obj, "_count")) is not { } count || Unwrap(Field(obj, "_entries")) is not ICorDebugArrayValue entries)
                return null;
            for (uint i = 0; i < count && result.Count < 200; i++)
            {
                if (entries.GetElementAtPosition(i, out var entry) < 0 || entry is not ICorDebugObjectValue e) continue;
                // a free entry has a "next" below -1
                if (Number(Field(e, "next")) is < -1) continue;
                result.Add(new LocalVariable($"[{Format(Field(e, "key"))}]", Format(Field(e, "value")), IsArgument: false));
            }
            return result;
        }

        return null;
    }

    /// closures and async methods keep their locals as fields of a hidden object. show
    /// those fields as the locals they really are.
    public IEnumerable<LocalVariable> Hoisted(string name, ICorDebugValue value, string formatted)
    {
        var isClosure = name.StartsWith("CS$<>8__locals", StringComparison.Ordinal);
        var isStateMachine = name == "this" && formatted.StartsWith("{<") && formatted.Contains(">d__");
        if (!isClosure && !isStateMachine) yield break;

        foreach (var child in Children(value))
        {
            if (isClosure) { yield return child with { IsArgument = false }; continue; }

            // "<before>5__1" is the local "before"; anything starting "<>" is compiler plumbing
            if (child.Name.StartsWith('<') && !child.Name.StartsWith("<>") && child.Name.IndexOf('>') is > 1 and var end)
                yield return child with { Name = child.Name[1..end] };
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
                // a value shown as itself (decimal, a date, an enum, a nullable) has no parts worth listing
                if (!FormatObject(obj).StartsWith('{')) return children;

                if (CollectionChildren(obj) is { } items) return items;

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
                    children.Add(new LocalVariable(PropertyName(name), Format(field), IsArgument: false));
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
                // a list is indexed through its backing array
                if (current is ICorDebugObjectValue listObj && TypeNameOf(listObj) == "System.Collections.Generic.List`1")
                {
                    if (Number(Field(listObj, "_size")) is { } size && index >= size)
                    {
                        error = $"index {index} out of range (count {size})";
                        return null;
                    }
                    current = Unwrap(Field(listObj, "_items"));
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
            // an auto-property keeps its value in a hidden field, which a path should reach by the property's name
            var match = fields.FirstOrDefault(f => string.Equals(f.Name, step, StringComparison.Ordinal));
            if (match.Token == 0) match = fields.FirstOrDefault(f => f.Name == $"<{step}>k__BackingField");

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

    /// "<Name>k__BackingField" is how the compiler names the hidden field behind an auto-property
    static string PropertyName(string field) =>
        field.StartsWith('<') && field.EndsWith(">k__BackingField") ? field[1..^">k__BackingField".Length] : field;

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
