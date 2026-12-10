using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace EvoManager.Services;

/// <summary>
/// Minimal, schema-less protobuf wire-format reader/writer. It supports both rewriting
/// the game's own session files (preserving untouched scalar wire bytes) and manipulating
/// EVO asset files (cars, materials, textures, presets) by field number without generated schemas.
/// </summary>
public sealed class ProtoField
{
    public int Number { get; init; }
    public int WireType { get; set; }

    /// <summary>Raw bytes of a varint (as read or encoded), fixed32 or fixed64 value.</summary>
    public byte[] Scalar { get; set; } = [];

    /// <summary>Raw payload of a length-delimited field (when <see cref="Children"/> is null).</summary>
    public byte[] Payload { get; set; } = [];

    /// <summary>Parsed sub-message when the payload is a nested message.</summary>
    public List<ProtoField>? Children { get; set; }

    public bool IsText { get; set; }
    public string Text => Encoding.UTF8.GetString(Payload);

    public ulong AsUInt64() => WireType == 0
        ? ProtobufWire.DecodeVarint(Scalar)
        : throw new InvalidOperationException($"Le champ {Number} n’est pas un varint (wire={WireType}).");

    public float AsFloat() => WireType == 5 && Scalar.Length == 4
        ? BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(Scalar))
        : throw new InvalidOperationException($"Le champ {Number} n’est pas un fixed32 (wire={WireType}).");

    public double AsDouble() => WireType == 1 && Scalar.Length == 8
        ? BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(Scalar))
        : throw new InvalidOperationException($"Le champ {Number} n’est pas un fixed64 (wire={WireType}).");

    public void SetVarint(ulong value)
    {
        WireType = 0;
        Scalar = ProtobufWire.EncodeVarint(value);
        Payload = [];
        Children = null;
        IsText = false;
    }

    public void SetFloat(float value)
    {
        WireType = 5;
        var bytes = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, BitConverter.SingleToInt32Bits(value));
        Scalar = bytes;
        Payload = [];
        Children = null;
        IsText = false;
    }

    public void SetDouble(double value)
    {
        WireType = 1;
        var bytes = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, BitConverter.DoubleToInt64Bits(value));
        Scalar = bytes;
        Payload = [];
        Children = null;
        IsText = false;
    }

    public void SetString(string value)
    {
        WireType = 2;
        Scalar = [];
        Payload = Encoding.UTF8.GetBytes(value);
        Children = null;
        IsText = true;
    }

    public void SetBytes(byte[] value)
    {
        WireType = 2;
        Scalar = [];
        Payload = (byte[])value.Clone();
        Children = null;
        IsText = false;
    }

    public ProtoField Clone() => new()
    {
        Number = Number,
        WireType = WireType,
        Scalar = Scalar.Length == 0 ? [] : (byte[])Scalar.Clone(),
        Payload = Payload.Length == 0 ? [] : (byte[])Payload.Clone(),
        Children = Children is null ? null : ProtobufWire.CloneTree(Children),
        IsText = IsText
    };

    public static ProtoField Varint(int number, ulong value) => new()
    {
        Number = number,
        WireType = 0,
        Scalar = ProtobufWire.EncodeVarint(value)
    };

    public static ProtoField Fixed32(int number, float value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, BitConverter.SingleToInt32Bits(value));
        return new ProtoField { Number = number, WireType = 5, Scalar = bytes };
    }

    public static ProtoField Fixed64(int number, double value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, BitConverter.DoubleToInt64Bits(value));
        return new ProtoField { Number = number, WireType = 1, Scalar = bytes };
    }

    public static ProtoField String(int number, string value) => new()
    {
        Number = number,
        WireType = 2,
        IsText = true,
        Payload = Encoding.UTF8.GetBytes(value)
    };

    public static ProtoField Bytes(int number, ReadOnlySpan<byte> value) => new()
    {
        Number = number,
        WireType = 2,
        IsText = false,
        Payload = value.ToArray()
    };

    public static ProtoField Message(int number, List<ProtoField> children) => new()
    {
        Number = number,
        WireType = 2,
        Children = children
    };
}

public static class ProtobufWire
{
    private const int MaximumDepth = 24;
    private const int LooseMaximumDepth = 40;
    private const int LooseMaxFieldNumber = 100_000;

    /// <summary>Parses <paramref name="data"/> as a message. Throws <see cref="InvalidDataException"/> when it is not valid wire format.</summary>
    public static List<ProtoField> Parse(ReadOnlySpan<byte> data) => ParseMessage(data, 0)
        ?? throw new InvalidDataException("Le fichier n’est pas un message protobuf valide.");

    /// <summary>
    /// Attempts to parse <paramref name="data"/> as an EVO asset protobuf tree (matching ACECM's schema-less rules:
    /// field numbers in <c>1..100000</c>, depth up to 40, and printable payloads that hold length-delimited sub-fields
    /// unpacked as sub-messages so string length prefixes are always recomputed).
    /// </summary>
    public static bool TryParseAssetTree(ReadOnlySpan<byte> data, out List<ProtoField> fields)
    {
        var parsed = ParseAssetMessage(data, 0);
        if (parsed is null)
        {
            fields = [];
            return false;
        }
        fields = parsed;
        return true;
    }

    public static List<ProtoField> ParseAssetTree(ReadOnlySpan<byte> data) =>
        TryParseAssetTree(data, out var fields)
            ? fields
            : throw new InvalidDataException("Le fichier d’asset n’est pas un message protobuf valide.");

    public static byte[] Serialize(IReadOnlyList<ProtoField> fields)
    {
        using var stream = new MemoryStream();
        Write(stream, fields);
        return stream.ToArray();
    }

    public static List<ProtoField> CloneTree(IEnumerable<ProtoField> fields) =>
        fields.Select(static field => field.Clone()).ToList();

    /// <summary>
    /// Applies <paramref name="replace"/> to every text field (at any depth, including text embedded in
    /// nested messages) and returns the number of fields that changed. Lengths of every enclosing
    /// message are recomputed when the tree is serialised.
    /// </summary>
    public static int ReplaceText(IList<ProtoField> fields, Func<string, string> replace)
    {
        var changed = 0;
        foreach (var field in fields)
        {
            if (field.Children is not null)
            {
                changed += ReplaceText(field.Children, replace);
            }
            else if (field.WireType == 2 && field.IsText)
            {
                var current = field.Text;
                var updated = replace(current);
                if (!string.Equals(current, updated, StringComparison.Ordinal))
                {
                    field.Payload = Encoding.UTF8.GetBytes(updated);
                    changed++;
                }
            }
        }
        return changed;
    }

    /// <summary>
    /// Applies <paramref name="transform"/> to every leaf length-delimited payload (both printable strings
    /// and opaque byte slices) at any depth, recomputing enclosing message lengths upon serialisation.
    /// </summary>
    public static void MapLeafPayloads(IList<ProtoField> fields, Func<byte[], byte[]> transform)
    {
        foreach (var field in fields)
        {
            if (field.Children is not null)
            {
                MapLeafPayloads(field.Children, transform);
            }
            else if (field.WireType == 2)
            {
                field.Payload = transform(field.Payload);
            }
        }
    }

    /// <summary>Every text value in the tree (depth-first), in file order.</summary>
    public static IEnumerable<string> EnumerateText(IEnumerable<ProtoField> fields)
    {
        foreach (var field in fields)
        {
            if (field.Children is not null)
            {
                foreach (var text in EnumerateText(field.Children)) yield return text;
            }
            else if (field.WireType == 2 && field.IsText)
            {
                yield return field.Text;
            }
        }
    }

    /// <summary>First field with the given number at the given nesting path (e.g. [3, 5] then field 2).</summary>
    public static ProtoField? Find(IEnumerable<ProtoField> fields, params int[] path)
    {
        var current = fields;
        for (var depth = 0; depth < path.Length; depth++)
        {
            var match = current.FirstOrDefault(field => field.Number == path[depth]);
            if (match is null) return null;
            if (depth == path.Length - 1) return match;
            if (match.Children is null) return null;
            current = match.Children;
        }
        return null;
    }

    // ------------------------------------------- field accessors & mutators --

    public static ProtoField? GetFirst(IEnumerable<ProtoField> fields, int number) =>
        fields.FirstOrDefault(field => field.Number == number);

    public static IEnumerable<ProtoField> GetAll(IEnumerable<ProtoField> fields, int number) =>
        fields.Where(field => field.Number == number);

    public static IEnumerable<List<ProtoField>> GetMessages(IEnumerable<ProtoField> fields, int number)
    {
        foreach (var field in fields)
        {
            if (field.Number == number && field.Children is not null)
                yield return field.Children;
        }
    }

    public static string? GetString(IEnumerable<ProtoField> fields, int number)
    {
        var field = fields.FirstOrDefault(item => item.Number == number && item.WireType == 2 && item.Children is null);
        return field is null ? null : Encoding.UTF8.GetString(field.Payload);
    }

    public static ulong? GetUInt64(IEnumerable<ProtoField> fields, int number)
    {
        var field = fields.FirstOrDefault(item => item.Number == number && item.WireType == 0);
        return field is null ? null : DecodeVarint(field.Scalar);
    }

    public static float? GetFloat(IEnumerable<ProtoField> fields, int number)
    {
        var field = fields.FirstOrDefault(item => item.Number == number && item.WireType == 5 && item.Scalar.Length == 4);
        return field?.AsFloat();
    }

    /// <summary>Replaces the first field matching <c>value.Number</c> in place, or appends <paramref name="value"/> if absent.</summary>
    public static void Set(IList<ProtoField> fields, ProtoField value)
    {
        for (var i = 0; i < fields.Count; i++)
        {
            if (fields[i].Number == value.Number)
            {
                fields[i] = value;
                return;
            }
        }
        fields.Add(value);
    }

    public static void SetVarint(IList<ProtoField> fields, int number, ulong value) =>
        Set(fields, ProtoField.Varint(number, value));

    public static void SetString(IList<ProtoField> fields, int number, string value) =>
        Set(fields, ProtoField.String(number, value));

    public static void SetBytes(IList<ProtoField> fields, int number, ReadOnlySpan<byte> value) =>
        Set(fields, ProtoField.Bytes(number, value));

    public static void SetFloat(IList<ProtoField> fields, int number, float value) =>
        Set(fields, ProtoField.Fixed32(number, value));

    public static void SetDouble(IList<ProtoField> fields, int number, double value) =>
        Set(fields, ProtoField.Fixed64(number, value));

    /// <summary>Removes every occurrence of <paramref name="number"/> and returns the number of removed fields.</summary>
    public static int Remove(List<ProtoField> fields, int number) =>
        fields.RemoveAll(field => field.Number == number);

    /// <summary>Replaces every occurrence of <paramref name="number"/> with a single <paramref name="replacement"/> at the first matching slot (or appends it).</summary>
    public static void Replace(List<ProtoField> fields, int number, ProtoField replacement)
    {
        var firstIndex = fields.FindIndex(field => field.Number == number);
        if (firstIndex < 0)
        {
            fields.Add(replacement);
            return;
        }
        fields[firstIndex] = replacement;
        for (var i = fields.Count - 1; i > firstIndex; i--)
        {
            if (fields[i].Number == number)
                fields.RemoveAt(i);
        }
    }

    public static byte[] EncodeVarint(ulong value)
    {
        Span<byte> buffer = stackalloc byte[10];
        var index = 0;
        while (value >= 0x80)
        {
            buffer[index++] = (byte)(value | 0x80);
            value >>= 7;
        }
        buffer[index++] = (byte)value;
        return buffer[..index].ToArray();
    }

    public static ulong DecodeVarint(ReadOnlySpan<byte> data)
    {
        var pos = 0;
        if (!TryReadVarint(data, ref pos, out var value, out _))
            throw new InvalidDataException("Varint protobuf invalide.");
        return value;
    }

    public static bool TryReadVarint(ReadOnlySpan<byte> data, ref int position, out ulong value) =>
        TryReadVarint(data, ref position, out value, out _);

    public static void WriteVarintTo(Stream stream, ulong value) => WriteVarint(stream, value);

    // ------------------------------------------------------ internal codecs --

    private static List<ProtoField>? ParseMessage(ReadOnlySpan<byte> data, int depth)
    {
        if (depth > MaximumDepth) return null;
        var fields = new List<ProtoField>();
        var position = 0;
        while (position < data.Length)
        {
            if (!TryReadVarint(data, ref position, out var key, out _)) return null;
            var number = (int)(key >> 3);
            var wireType = (int)(key & 7);
            if (number <= 0) return null;

            switch (wireType)
            {
                case 0:
                {
                    var start = position;
                    if (!TryReadVarint(data, ref position, out _, out _)) return null;
                    fields.Add(new ProtoField { Number = number, WireType = 0, Scalar = data[start..position].ToArray() });
                    break;
                }
                case 1:
                case 5:
                {
                    var size = wireType == 1 ? 8 : 4;
                    if (position + size > data.Length) return null;
                    fields.Add(new ProtoField { Number = number, WireType = wireType, Scalar = data.Slice(position, size).ToArray() });
                    position += size;
                    break;
                }
                case 2:
                {
                    if (!TryReadVarint(data, ref position, out var length, out _)) return null;
                    if (length > (ulong)(data.Length - position)) return null;
                    var payload = data.Slice(position, (int)length);
                    position += (int)length;
                    fields.Add(ClassifyLengthDelimited(number, payload, depth));
                    break;
                }
                default:
                    return null;
            }
        }
        return fields;
    }

    private static List<ProtoField>? ParseAssetMessage(ReadOnlySpan<byte> data, int depth)
    {
        if (depth > LooseMaximumDepth) return null;
        var fields = new List<ProtoField>();
        var position = 0;
        while (position < data.Length)
        {
            if (!TryReadVarint(data, ref position, out var key, out _)) return null;
            var fullNum = key >> 3;
            var wireType = (int)(key & 7);
            if (fullNum == 0 || fullNum > LooseMaxFieldNumber) return null;
            var number = (int)fullNum;

            switch (wireType)
            {
                case 0:
                {
                    if (!TryReadVarint(data, ref position, out var value, out _)) return null;
                    fields.Add(ProtoField.Varint(number, value));
                    break;
                }
                case 1:
                case 5:
                {
                    var size = wireType == 1 ? 8 : 4;
                    if (position + size > data.Length) return null;
                    fields.Add(new ProtoField { Number = number, WireType = wireType, Scalar = data.Slice(position, size).ToArray() });
                    position += size;
                    break;
                }
                case 2:
                {
                    if (!TryReadVarint(data, ref position, out var length, out _)) return null;
                    if (length > (ulong)(data.Length - position)) return null;
                    var payload = data.Slice(position, (int)length);
                    position += (int)length;

                    List<ProtoField>? sub = null;
                    if (depth < LooseMaximumDepth && !payload.IsEmpty && IsAssetMsgish(payload))
                        sub = ParseAssetMessage(payload, depth + 1);

                    if (sub is not null)
                    {
                        fields.Add(ProtoField.Message(number, sub));
                    }
                    else if (IsAsciiPrintableString(payload))
                    {
                        fields.Add(new ProtoField { Number = number, WireType = 2, IsText = true, Payload = payload.ToArray() });
                    }
                    else
                    {
                        fields.Add(new ProtoField { Number = number, WireType = 2, IsText = false, Payload = payload.ToArray() });
                    }
                    break;
                }
                default:
                    return null;
            }
        }
        return fields;
    }

    private static bool IsAsciiPrintableString(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return false;
        foreach (var c in bytes)
        {
            if ((c < 0x20 || c > 0x7e) && c != (byte)'\t' && c != (byte)'\r' && c != (byte)'\n')
                return false;
        }
        return true;
    }

    /// <summary>
    /// Printable ASCII bytes only qualify as a sub-message when they scan cleanly as protobuf
    /// AND contain at least one length-delimited sub-field (preventing accidental parsing of plain strings).
    /// </summary>
    private static bool IsAssetMsgish(ReadOnlySpan<byte> payload)
    {
        if (!IsAsciiPrintableString(payload)) return true;

        var pos = 0;
        var hasLengthDelimited = false;
        while (pos < payload.Length)
        {
            if (!TryReadVarint(payload, ref pos, out var key, out _)) return false;
            var num = key >> 3;
            if (num == 0 || num > LooseMaxFieldNumber) return false;

            switch (key & 7)
            {
                case 0:
                    if (!TryReadVarint(payload, ref pos, out _, out _)) return false;
                    break;
                case 1:
                    if (pos + 8 > payload.Length) return false;
                    pos += 8;
                    break;
                case 5:
                    if (pos + 4 > payload.Length) return false;
                    pos += 4;
                    break;
                case 2:
                    if (!TryReadVarint(payload, ref pos, out var len, out _)) return false;
                    if (len > (ulong)(payload.Length - pos)) return false;
                    pos += (int)len;
                    hasLengthDelimited = true;
                    break;
                default:
                    return false;
            }
        }
        return hasLengthDelimited;
    }

    private static ProtoField ClassifyLengthDelimited(int number, ReadOnlySpan<byte> payload, int depth)
    {
        var field = new ProtoField { Number = number, WireType = 2, Payload = payload.ToArray() };
        if (payload.Length == 0)
        {
            field.IsText = true; // empty string / empty message are byte-identical
            return field;
        }

        // Plain printable UTF-8 wins over "looks like a message": strings such as paths or names
        // must never be re-interpreted as nested messages.
        if (IsPrintableText(payload))
        {
            field.IsText = true;
            return field;
        }

        var children = ParseMessage(payload, depth + 1);
        if (children is not null)
        {
            field.Children = children;
            field.Payload = [];
            return field;
        }

        // Opaque binary (floats, GUID bytes…) : keep as is, but still look for UTF-8 paths inside is not needed.
        return field;
    }

    private static bool IsPrintableText(ReadOnlySpan<byte> payload)
    {
        foreach (var value in payload)
        {
            if (value < 0x20 && value != (byte)'\t') return false;
            if (value == 0x7f) return false;
        }
        try
        {
            _ = new UTF8Encoding(false, true).GetCharCount(payload);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static void Write(Stream stream, IReadOnlyList<ProtoField> fields)
    {
        foreach (var field in fields)
        {
            WriteVarint(stream, ((ulong)field.Number << 3) | (uint)field.WireType);
            switch (field.WireType)
            {
                case 0:
                case 1:
                case 5:
                    stream.Write(field.Scalar);
                    break;
                case 2:
                    if (field.Children is not null)
                    {
                        var inner = Serialize(field.Children);
                        WriteVarint(stream, (ulong)inner.Length);
                        stream.Write(inner);
                    }
                    else
                    {
                        WriteVarint(stream, (ulong)field.Payload.Length);
                        stream.Write(field.Payload);
                    }
                    break;
            }
        }
    }

    private static bool TryReadVarint(ReadOnlySpan<byte> data, ref int position, out ulong value, out int length)
    {
        value = 0;
        length = 0;
        var shift = 0;
        while (position < data.Length && shift < 70)
        {
            var current = data[position++];
            length++;
            value |= (ulong)(current & 0x7f) << shift;
            if ((current & 0x80) == 0) return true;
            shift += 7;
        }
        return false;
    }

    private static void WriteVarint(Stream stream, ulong value)
    {
        while (value >= 0x80)
        {
            stream.WriteByte((byte)(value | 0x80));
            value >>= 7;
        }
        stream.WriteByte((byte)value);
    }
}
