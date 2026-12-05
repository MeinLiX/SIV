using SIV.Infrastructure.Protos;
using System.Text;

namespace SIV.Infrastructure.Steam.GC;

/// <summary>
/// Zero-reflection wire-format protobuf decoder for CS2 <see cref="CSOEconItem"/> SO cache payloads.
/// </summary>
public static class CS2EconItemProtoReader
{
    public static CSOEconItem ParseEconItem(byte[] payload)
        => ParseEconItem(payload.AsSpan());

    public static CSOEconItem ParseEconItem(ReadOnlySpan<byte> span)
    {
        var item = new CSOEconItem();
        var offset = 0;

        while (offset < span.Length)
        {
            var tag = ReadVarint(span, ref offset);
            var field = (int)(tag >> 3);
            var wireType = (int)(tag & 0x7);

            switch (field)
            {
                case 1 when wireType == 0:
                    item.Id = ReadVarint(span, ref offset);
                    break;
                case 2 when wireType == 0:
                    item.AccountId = (uint)ReadVarint(span, ref offset);
                    break;
                case 3 when wireType == 0:
                    item.Inventory = (uint)ReadVarint(span, ref offset);
                    break;
                case 4 when wireType == 0:
                    item.DefIndex = (int)ReadVarint(span, ref offset);
                    break;
                case 5 when wireType == 0:
                    item.Quantity = (uint)ReadVarint(span, ref offset);
                    break;
                case 6 when wireType == 0:
                    item.Level = (uint)ReadVarint(span, ref offset);
                    break;
                case 7 when wireType == 0:
                    item.Quality = (int)ReadVarint(span, ref offset);
                    break;
                case 8 when wireType == 0:
                    item.Flags = (uint)ReadVarint(span, ref offset);
                    break;
                case 9 when wireType == 0:
                    item.Origin = (uint)ReadVarint(span, ref offset);
                    break;
                case 10 when wireType == 2:
                    item.CustomName = Encoding.UTF8.GetString(ReadLengthDelimited(span, ref offset));
                    break;
                case 11 when wireType == 2:
                    item.CustomDesc = Encoding.UTF8.GetString(ReadLengthDelimited(span, ref offset));
                    break;
                case 12 when wireType == 2:
                    item.Attribute.Add(ParseEconItemAttribute(ReadLengthDelimited(span, ref offset)));
                    break;
                case 14 when wireType == 0:
                    item.InUse = ReadVarint(span, ref offset) != 0;
                    break;
                case 15 when wireType == 0:
                    item.Style = (uint)ReadVarint(span, ref offset);
                    break;
                case 16 when wireType == 0:
                    item.OriginalId = ReadVarint(span, ref offset);
                    break;
                case 18 when wireType == 2:
                    item.EquippedState.Add(ParseEquippedState(ReadLengthDelimited(span, ref offset)));
                    break;
                case 19 when wireType == 0:
                    item.Rarity = (byte)ReadVarint(span, ref offset);
                    break;
                default:
                    SkipField(span, ref offset, wireType);
                    break;
            }
        }

        return item;
    }

    private static CSOEconItemAttribute ParseEconItemAttribute(ReadOnlySpan<byte> payload)
    {
        var attr = new CSOEconItemAttribute();
        var offset = 0;

        while (offset < payload.Length)
        {
            var tag = ReadVarint(payload, ref offset);
            var field = (int)(tag >> 3);
            var wireType = (int)(tag & 0x7);

            switch (field)
            {
                case 1 when wireType == 0:
                    attr.DefIndex = (uint)ReadVarint(payload, ref offset);
                    break;
                case 2 when wireType == 0:
                    attr.Value = (uint)ReadVarint(payload, ref offset);
                    break;
                case 3 when wireType == 2:
                    attr.ValueBytes = ReadLengthDelimited(payload, ref offset).ToArray();
                    break;
                default:
                    SkipField(payload, ref offset, wireType);
                    break;
            }
        }

        return attr;
    }

    private static CSOEconItemEquipped ParseEquippedState(ReadOnlySpan<byte> payload)
    {
        var equipped = new CSOEconItemEquipped();
        var offset = 0;

        while (offset < payload.Length)
        {
            var tag = ReadVarint(payload, ref offset);
            var field = (int)(tag >> 3);
            var wireType = (int)(tag & 0x7);

            switch (field)
            {
                case 1 when wireType == 0:
                    equipped.NewClass = (uint)ReadVarint(payload, ref offset);
                    break;
                case 2 when wireType == 0:
                    equipped.NewSlot = (uint)ReadVarint(payload, ref offset);
                    break;
                default:
                    SkipField(payload, ref offset, wireType);
                    break;
            }
        }

        return equipped;
    }

    private static ulong ReadVarint(ReadOnlySpan<byte> span, ref int offset)
    {
        ulong value = 0;
        var shift = 0;

        while (offset < span.Length)
        {
            var b = span[offset++];
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
                return value;

            shift += 7;
            if (shift >= 64)
                throw new InvalidOperationException("Invalid varint in protobuf payload.");
        }

        throw new InvalidOperationException("Unexpected end of protobuf payload while reading varint.");
    }

    private static ReadOnlySpan<byte> ReadLengthDelimited(ReadOnlySpan<byte> span, ref int offset)
    {
        var length = checked((int)ReadVarint(span, ref offset));
        if (length < 0 || offset + length > span.Length)
            throw new InvalidOperationException("Invalid length-delimited field in protobuf payload.");

        var slice = span.Slice(offset, length);
        offset += length;
        return slice;
    }

    private static void SkipField(ReadOnlySpan<byte> span, ref int offset, int wireType)
    {
        switch (wireType)
        {
            case 0:
                _ = ReadVarint(span, ref offset);
                break;
            case 1:
                offset += 8;
                break;
            case 2:
                _ = ReadLengthDelimited(span, ref offset);
                break;
            case 5:
                offset += 4;
                break;
            default:
                throw new InvalidOperationException($"Unsupported protobuf wire type: {wireType}.");
        }

        if (offset > span.Length)
            throw new InvalidOperationException("Unexpected end of protobuf payload while skipping field.");
    }
}
