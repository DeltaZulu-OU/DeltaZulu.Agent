using System.Globalization;
using DeltaZulu.Forward;
using DeltaZulu.Pipeline.Core.Events;

namespace DeltaZulu.Pipeline.Core.Delivery;

public static class ResourceOutputRecordForwardMapper
{
    public static ForwardLogRecord ToForwardLogRecord(ResourceOutputRecord record)
    {
        var sourceType = GetString(record.Metadata, "sourceType") ?? "unknown";
        var sourceName = GetString(record.Metadata, "sourceName") ?? "unknown";
        var recordId = GetString(record.Event, "RecordId")
            ?? GetString(record.Event, "ID")
            ?? Guid.NewGuid().ToString("N");

        return new ForwardLogRecord {
            DeliveryId = Guid.NewGuid().ToString("N"),
            AgentId = GetString(record.Metadata, "collectorId") ?? GetString(record.Metadata, "hostname") ?? Environment.MachineName,
            SourceType = sourceType,
            SourceName = sourceName,
            ProfileId = GetString(record.Metadata, "profileId"),
            ProfileVersion = GetString(record.Metadata, "profileVersion"),
            Platform = GetString(record.Metadata, "platform"),
            Hostname = GetString(record.Metadata, "hostname"),
            RecordId = recordId,
            CreatedAt = DateTimeOffset.UtcNow,
            Fields = BuildFields(record),
            DeclaredFieldTypes = RetainUnmodifiedDeclarations(record),
            SchemaConflicts = record.SchemaConflicts,
            ConversionLosses = RetainUnmodifiedLosses(record),
            NullReasons = RetainUnmodifiedNullReasons(record)
        };
    }

    private static IReadOnlyDictionary<string, string>? RetainUnmodifiedDeclarations(ResourceOutputRecord record)
    {
        if (record.DeclaredFieldTypes is null || record.Enrichment is null)
            return record.DeclaredFieldTypes;

        var overwritten = new HashSet<string>(record.Enrichment.Keys, StringComparer.Ordinal);
        return record.DeclaredFieldTypes.Where(pair => !overwritten.Contains(pair.Key))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
    }

    private static IReadOnlyDictionary<string, ForwardConversionLoss>? RetainUnmodifiedLosses(ResourceOutputRecord record)
    {
        if (record.ConversionLosses is null || record.Enrichment is null)
            return record.ConversionLosses;

        // Enrichment replaces fields; source conversion evidence must not
        // be attached to a replacement value.
        var overwritten = new HashSet<string>(record.Enrichment.Keys, StringComparer.Ordinal);
        return record.ConversionLosses
            .Where(pair => !overwritten.Contains(pair.Key))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
    }

    private static IReadOnlyDictionary<string, ForwardNullReason>? RetainUnmodifiedNullReasons(ResourceOutputRecord record)
    {
        if (record.NullReasons is null || record.Enrichment is null)
            return record.NullReasons;

        var overwritten = new HashSet<string>(record.Enrichment.Keys, StringComparer.Ordinal);
        return record.NullReasons
            .Where(pair => !overwritten.Contains(pair.Key))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
    }

    private static IReadOnlyDictionary<string, object?> BuildFields(ResourceOutputRecord record)
    {
        var fields = new Dictionary<string, object?>(record.Event, StringComparer.Ordinal);
        if (record.Enrichment is not null)
        {
            foreach (var pair in record.Enrichment)
            {
                fields[pair.Key] = pair.Value;
            }
        }

        return fields;
    }

    private static string? GetString(IReadOnlyDictionary<string, object?> fields, string key)
    {
        if (!fields.TryGetValue(key, out var value) || value is null)
        {
            return null;
        }

        return value switch {
            string text when !string.IsNullOrWhiteSpace(text) => text,
            DateTimeOffset timestamp => timestamp.ToString("O", CultureInfo.InvariantCulture),
            DateTime timestamp => timestamp.ToString("O", CultureInfo.InvariantCulture),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture)
        };
    }
}
