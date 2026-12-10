using System.IO;
using System.Text;

namespace EvoManager.Services;

/// <summary>
/// Minimal, schema-less protobuf wire-format reader/writer. It is only meant to
/// rewrite the game's own session files (taken as templates): parse every field,
/// replace some length-delimited strings, then re-serialise with recomputed lengths.
/// Unknown fields and scalar values are kept byte-for-byte, so the rewritten file
/// stays identical to the template everywhere except where we explicitly changed it.
/// </summary>
public sealed class ProtoField
{
    public int Number { get; init; }
    public int WireType { get; init; }

    /// <summary>Raw bytes of a varint (as read), fixed32 or fixed64 value.</summary>
    public byte[] Scalar { get; set; } = [];

    /// <summary>Raw payload of a length-delimited field (when <see cref="Children"/> is null).</summary>
    public byte[] Payload { get; set; } = [];

    /// <summary>Parsed sub-message when the payload is a valid, non-textual message.</summary>
    public List<ProtoField>? Children { get; set; }

    public bool IsText { get; set; }
    public string Text => Encoding.UTF8.GetString(Payload);
}

public static class ProtobufWire
{
    private const int MaximumDepth = 24;

    /// <summary>Parses <paramref name="data"/> as a message. Throws <see cref="InvalidDataException"/> when it is not valid wire format.</summary>
    public static List<ProtoField> Parse(ReadOnlySpan<byte> data) => ParseMessage(data, 0)
        ?? throw new InvalidDataException("Le fichier n’est pas un message protobuf valide.");

    public static byte[] Serialize(IReadOnlyList<ProtoField> fields)
    {
        using var stream = new MemoryStream();
        Write(stream, fields);
        return stream.ToArray();
    }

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

    /// <summary>First text field with the given number at the given nesting path (e.g. [3, 5] then field 2).</summary>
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
