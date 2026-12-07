using System.Globalization;
using System.Runtime.InteropServices;
using MiniDbg.Interop;

namespace MiniDbg.Session;

// turns an ICorDebugValue into something readable. handles primitives and strings;
// anything else is reported by type so the output stays honest about what it knows.
public static class ValuePrinter
{
    public static string Format(ICorDebugValue value)
    {
        try
        {
            value.GetElementType(out var type);

            switch (type)
            {
                case CorElementType.Class:
                case CorElementType.Object:
                case CorElementType.String:
                case CorElementType.SzArray:
                case CorElementType.Array:
                    return FormatReference(value, type);
                default:
                    return FormatPrimitive(value, type);
            }
        }
        catch (Exception ex)
        {
            return $"<error: {ex.Message}>";
        }
    }

    static string FormatReference(ICorDebugValue value, CorElementType type)
    {
        if (value is not ICorDebugReferenceValue reference) return $"<{type}>";

        reference.IsNull(out var isNull);
        if (isNull != 0) return "null";

        if (reference.Dereference(out var target) < 0 || target == null) return $"<{type}>";

        target.GetElementType(out var targetType);
        if (targetType == CorElementType.String && target is ICorDebugStringValue str)
        {
            str.GetLength(out var len);
            if (len == 0) return "\"\"";
            var buf = new char[len + 1];
            str.GetString(len + 1, out var written, buf);
            return $"\"{new string(buf, 0, (int)Math.Min(len, written))}\"";
        }

        reference.GetValue(out var addr);
        return $"<{targetType} @ 0x{addr:X}>";
    }

    static string FormatPrimitive(ICorDebugValue value, CorElementType type)
    {
        if (value is not ICorDebugGenericValue generic) return $"<{type}>";

        value.GetSize(out var size);
        if (size == 0 || size > 8) return $"<{type}>";

        var buf = Marshal.AllocHGlobal((int)size);
        try
        {
            generic.GetValue(buf);
            return type switch
            {
                CorElementType.Boolean => (Marshal.ReadByte(buf) != 0).ToString(),
                CorElementType.Char => $"'{(char)Marshal.ReadInt16(buf)}'",
                CorElementType.I1 => ((sbyte)Marshal.ReadByte(buf)).ToString(),
                CorElementType.U1 => Marshal.ReadByte(buf).ToString(),
                CorElementType.I2 => Marshal.ReadInt16(buf).ToString(),
                CorElementType.U2 => ((ushort)Marshal.ReadInt16(buf)).ToString(),
                CorElementType.I4 => Marshal.ReadInt32(buf).ToString(),
                CorElementType.U4 => ((uint)Marshal.ReadInt32(buf)).ToString(),
                CorElementType.I8 => Marshal.ReadInt64(buf).ToString(),
                CorElementType.U8 => ((ulong)Marshal.ReadInt64(buf)).ToString(),
                CorElementType.R4 => BitConverter.Int32BitsToSingle(Marshal.ReadInt32(buf)).ToString(CultureInfo.InvariantCulture),
                CorElementType.R8 => BitConverter.Int64BitsToDouble(Marshal.ReadInt64(buf)).ToString(CultureInfo.InvariantCulture),
                CorElementType.I or CorElementType.U => $"0x{Marshal.ReadInt64(buf):X}",
                _ => $"<{type}>",
            };
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }
}
