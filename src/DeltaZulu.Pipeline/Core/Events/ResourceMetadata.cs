namespace DeltaZulu.Pipeline.Core.Events;

public sealed record ResourceMetadata
{
    public int SchemaVersion { get; init; } = 1;
    public string CollectorId { get; init; } = Environment.MachineName;
    public string? ProfileId { get; init; }
    public string? ProfileVersion { get; init; }
    public string? TenantId { get; init; }
    public string? DeviceId { get; init; }
    public string SourceType { get; init; } = string.Empty;
    public string SourceName { get; init; } = string.Empty;
    public string Platform { get; init; } = string.Empty;
    public string Hostname { get; init; } = Environment.MachineName;
    public DateTimeOffset IngestedAt { get; init; } = DateTimeOffset.UtcNow;
    public string ParserName { get; init; } = string.Empty;
    public string ParserVersion { get; init; } = "1.0.0";
    public string ResolverVersion { get; init; } = string.Empty;
    public string EventUid { get; init; } = Guid.NewGuid().ToString("N");
    public DateTimeOffset? OriginalTimestamp { get; init; }
    public bool RawPreserved { get; init; }
    public IReadOnlyDictionary<string, object?> Properties { get; init; } = new Dictionary<string, object?>();

    public Dictionary<string, object?> ToDictionary()
    {
        var dict = new Dictionary<string, object?>(12 + Properties.Count, StringComparer.OrdinalIgnoreCase) {
            ["schemaVersion"] = SchemaVersion,
            ["collectorId"] = CollectorId,
            ["profileId"] = ProfileId,
            ["profileVersion"] = ProfileVersion,
            ["tenantId"] = TenantId,
            ["deviceId"] = DeviceId,
            ["sourceType"] = SourceType,
            ["sourceName"] = SourceName,
            ["platform"] = Platform,
            ["hostname"] = Hostname,
            ["ingestedAt"] = IngestedAt,
            ["parserName"] = ParserName,
            ["parserVersion"] = ParserVersion,
            ["resolverVersion"] = ResolverVersion,
            ["eventUid"] = EventUid,
            ["originalTimestamp"] = OriginalTimestamp,
            ["rawPreserved"] = RawPreserved
        };

        Dictionary<string, object?>? collisions = null;
        foreach (var property in Properties)
        {
            if (property.Key.Equals("propertyCollisions", StringComparison.OrdinalIgnoreCase) ||
                !dict.TryAdd(property.Key, property.Value))
                (collisions ??= new Dictionary<string, object?>(StringComparer.Ordinal)).Add(property.Key, property.Value);
        }
        if (collisions is not null)
            dict["propertyCollisions"] = collisions;

        return dict;
    }
}
