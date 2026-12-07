using System.Globalization;
using DeltaZulu.Forward;
using DeltaZulu.Pipeline.Core.Events;

namespace DeltaZulu.Pipeline.Core.Delivery;

public static class ResourceOutputRecordForwardMapper
{
    public static ForwardLogRecord ToForwardLogRecord(ResourceOutputRecord record, string? senderAgentId = null)
    {
        var sourceType = GetString(record.Metadata, "sourceType") ?? "unknown";
        var sourceName = GetString(record.Metadata, "sourceName") ?? "unknown";
        var upstream = record.ForwardContext;
        var recordId = upstream?.RecordId ?? GetString(record.Event, "RecordId")
            ?? GetString(record.Event, "ID")
            ?? Guid.NewGuid().ToString("N");
        var sender = senderAgentId ?? (upstream is null
            ? GetString(record.Metadata, "collectorId") ?? GetString(record.Metadata, "hostname") ?? Environment.MachineName
            : Environment.MachineName);

        return new ForwardLogRecord {
            DeliveryId = Guid.NewGuid().ToString("N"),
            AgentId = sender,
            SourceType = sourceType,
            SourceName = sourceName,
            ProfileId = GetString(record.Metadata, "profileId"),
            ProfileVersion = GetString(record.Metadata, "profileVersion"),
            Platform = GetString(record.Metadata, "platform"),
            Hostname = GetString(record.Metadata, "hostname"),
            RecordId = recordId,
            CreatedAt = DateTimeOffset.UtcNow,
            Fields = record.Event,
            Enrichment = record.Enrichment,
            AcquisitionId = record.AcquisitionId,
            QueryResultId = record.QueryResultId,
            DerivedFieldSources = record.DerivedFieldSources,
            RawPreserved = record.OriginalRepresentationPreserved,
            QueryFailure = record.QueryFailure,
            DeclaredFieldTypes = record.DeclaredFieldTypes,
            SchemaConflicts = record.SchemaConflicts,
            ConversionLosses = record.ConversionLosses,
            NullReasons = record.NullReasons,
            CollectionTier = upstream?.CollectionTier,
            MatrixVersion = upstream?.MatrixVersion,
            TimestampOrigin = upstream?.TimestampOrigin,
            ParserId = upstream is null ? GetString(record.Metadata, "parserName") : upstream.ParserId,
            ParserVersion = upstream?.ParserVersion,
            RulebaseHash = upstream?.RulebaseHash,
            ParserLocationAgentId = upstream?.ParserLocationAgentId,
            OriginAgentId = upstream is null ? (record.AcquisitionId is null ? null : sender) : upstream.OriginAgentId,
            // The outgoing wire count includes this transmission. A relay
            // increments a reported count exactly once before durable enqueue.
            HopCount = upstream is null ? 1 : upstream.HopCount is int hops ? checked(hops + 1) : null
        };
    }

    private static string? GetString(IReadOnlyDictionary<string, object?> fields, string key)
    {
        if (!fields.TryGetValue(key, out var value) || value is null)
        {
            return null;
        }

        return value switch {
            string text => string.IsNullOrWhiteSpace(text) ? null : text,
            DateTimeOffset timestamp => timestamp.ToString("O", CultureInfo.InvariantCulture),
            DateTime timestamp => timestamp.ToString("O", CultureInfo.InvariantCulture),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture)
        };
    }
}
