using DeltaZulu.DurableBuffer.Abstractions;
using DeltaZulu.Forward;
using DeltaZulu.Pipeline.Core.Delivery;

namespace DeltaZulu.Pipeline.Outputs.Forwarder;

/// <summary>
/// Agent-owned V0 envelope around one Forward tagged MessagePack record.
/// DurableBuffer owns its chunk framing and treats the payload as opaque.
/// </summary>
public sealed class ForwarderDeliveryRecordSerializer : IRecordSerializer<ForwardLogRecord>
{
    private static ReadOnlySpan<byte> Magic => "DZFR"u8;
    private const byte Version = 0;
    private const int HeaderSize = 5;

    public ReadOnlyMemory<byte> Serialize(ForwardLogRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        // Existing source JSON value materialization precedes persistence. It is
        // not schema-aware KQL normalization and never infers a timestamp.
        var encoded = ForwardLogRecordCodec.Encode(ForwardFieldValueNormalizer.NormalizeRecord(record));
        var payload = new byte[checked(HeaderSize + encoded.Length)];
        Magic.CopyTo(payload);
        payload[HeaderSize - 1] = Version;
        encoded.AsSpan().CopyTo(payload.AsSpan(HeaderSize));
        return payload;
    }

    internal static ForwardLogRecord Deserialize(ReadOnlyMemory<byte> payload)
    {
        if (payload.Length < HeaderSize || !payload.Span[..Magic.Length].SequenceEqual(Magic))
        {
            throw new InvalidDataException("Unsupported Agent persisted-record format.");
        }

        if (payload.Span[HeaderSize - 1] != Version)
        {
            throw new InvalidDataException("Unsupported Agent persisted-record version.");
        }

        return ForwardLogRecordCodec.Decode(payload[HeaderSize..]);
    }
}
