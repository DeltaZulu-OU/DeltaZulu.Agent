using DeltaZulu.Pipeline.Core.Events;

namespace DeltaZulu.Pipeline.Inputs.Windows;

internal static class WindowsSourceEventMapper
{
    public static SourceEvent FromDictionary(
        IReadOnlyDictionary<string, object?> fields,
        string sourceType,
        string sourceName,
        string parserName,
        bool rawPreserved = false)
    {
        var hostname = TryGet(fields, "MachineName") ?? TryGet(fields, "Computer") ?? Environment.MachineName;
        var timestampField = sourceType switch {
            "WindowsEventLog" => "TimeCreated",
            "WindowsEtw" => "TimeStamp",
            _ => null
        };
        // Only a UTC timestamp already established by the native collector is
        // authoritative here; do not infer time from an arbitrary payload.
        var timestamp = timestampField is not null &&
            fields.TryGetValue(timestampField, out var value) &&
            value is DateTime { Kind: DateTimeKind.Utc } utc
            ? new DateTimeOffset(utc) : (DateTimeOffset?)null;
        var metadata = new ResourceMetadata
        {
            SourceType = sourceType,
            SourceName = sourceName,
            Platform = "windows",
            Hostname = hostname,
            ParserName = parserName,
            OriginalTimestamp = timestamp,
            RawPreserved = rawPreserved
        };

        return new SourceEvent(metadata, fields);
    }

    // The pinned EventLog API uses FromFileTime and TraceEvent uses ToLocalTime
    // on a known UTC instant. Reverse that presentation at acquisition only.
    // Unspecified values do not carry the required clock context.
    internal static DateTime? NormalizeNativeTimestamp(DateTime? value) => value switch {
        DateTime { Kind: DateTimeKind.Utc } utc => utc,
        DateTime { Kind: DateTimeKind.Local } local => local.ToUniversalTime(),
        _ => null
    };

    private static string? TryGet(IReadOnlyDictionary<string, object?> fields, string key)
        => fields.TryGetValue(key, out var value) ? value?.ToString() : null;
}