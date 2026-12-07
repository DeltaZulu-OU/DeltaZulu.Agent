using DeltaZulu.Forward;

namespace DeltaZulu.Pipeline.Core.Events;

/// <summary>Known upstream provenance without copying the acquired field payload.
/// Unknown values remain unknown across relays.</summary>
public sealed record ForwardSourceContext
{
    public string? AcquisitionId { get; init; }
    public string? QueryResultId { get; init; }
    public IReadOnlyDictionary<string, string?>? DerivedFieldSources { get; init; }
    public bool? RawPreserved { get; init; }
    public string? RecordId { get; init; }
    public ForwardCollectionTier? CollectionTier { get; init; }
    public int? MatrixVersion { get; init; }
    public ForwardTimestampOrigin? TimestampOrigin { get; init; }
    public string? ParserId { get; init; }
    public int? ParserVersion { get; init; }
    public string? RulebaseHash { get; init; }
    public string? ParserLocationAgentId { get; init; }
    public string? OriginAgentId { get; init; }
    public int? HopCount { get; init; }

    public static ForwardSourceContext FromRecord(ForwardLogRecord record) => new() {
        AcquisitionId = record.AcquisitionId,
        QueryResultId = record.QueryResultId,
        DerivedFieldSources = record.DerivedFieldSources,
        RawPreserved = record.RawPreserved,
        RecordId = record.RecordId,
        CollectionTier = record.CollectionTier,
        MatrixVersion = record.MatrixVersion,
        TimestampOrigin = record.TimestampOrigin,
        ParserId = record.ParserId,
        ParserVersion = record.ParserVersion,
        RulebaseHash = record.RulebaseHash,
        ParserLocationAgentId = record.ParserLocationAgentId,
        OriginAgentId = record.OriginAgentId,
        HopCount = record.HopCount
    };
}
