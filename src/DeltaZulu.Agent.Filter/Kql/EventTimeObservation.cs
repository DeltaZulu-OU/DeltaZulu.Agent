using System.Text.RegularExpressions;
using DeltaZulu.Forward;
using DeltaZulu.Pipeline.Core.Events;

namespace DeltaZulu.Agent.Filter.Kql;

// Local qualification states, not replacements for collection-null or
// scalar conversion-loss contracts and not new Forward wire values.
internal enum EventTimeAvailability
{
    BoundaryNotReached,
    SourceAbsent,
    SourceNull,
    EmptyText,
    ConversionFailed,
    InsufficientClockContext,
    RelayAuthorityUnqualified,
    CandidateEstablished
}

/// <summary>Local evidence of a single temporal evaluation. No wire or storage
/// contract is implied. A candidate instant is not yet a production assertion of
/// source authority or detection eligibility.</summary>
internal sealed partial record EventTimeObservation(
    SourceEvent Original,
    EventTimeBinding Binding,
    bool BoundaryReached,
    DateTime? PreparedTime,
    DateTime? OriginalAcquisitionTime,
    EventTimeAvailability Availability,
    ForwardNullReason? CollectionNullReason,
    ForwardConversionLoss? ConversionLoss,
    string? QueryFailure)
{
    internal DateTime? CandidateObservedTime =>
        Availability == EventTimeAvailability.CandidateEstablished ? PreparedTime : null;

    internal DateTime? CandidateEffectiveTime => CandidateObservedTime ?? OriginalAcquisitionTime;

    internal static EventTimeObservation Create(SourceEvent original, SourceEvent normalized,
        EventTimeBinding binding, bool reached, DateTime? prepared, string? failure)
    {
        var field = binding.SourceField;
        var present = original.Fields.TryGetValue(field, out var raw);
        ForwardConversionLoss? loss = null;
        ForwardNullReason? nullReason = null;
        if (normalized.ConversionLosses?.TryGetValue(field, out var diagnostic) == true)
            loss = diagnostic;
        if (normalized.NullReasons?.TryGetValue(field, out var collectionReason) == true)
            nullReason = collectionReason;

        // Forward receipt metadata does not establish original Agent acquisition.
        // Leave relay authority/fallback unknown until the cross-hop contract is qualified.
        DateTime? acquisition = original.ForwardContext is null ? original.Metadata.IngestedAt.UtcDateTime : null;
        var availability = !reached ? EventTimeAvailability.BoundaryNotReached
            : original.ForwardContext is not null ? EventTimeAvailability.RelayAuthorityUnqualified
            : loss is not null ? EventTimeAvailability.ConversionFailed
            : !present ? EventTimeAvailability.SourceAbsent
            : raw is null ? EventTimeAvailability.SourceNull
            : raw is string { Length: 0 } ? EventTimeAvailability.EmptyText
            : prepared is null ? EventTimeAvailability.ConversionFailed
            : !HasExplicitClockContext(raw) ? EventTimeAvailability.InsufficientClockContext
            : EventTimeAvailability.CandidateEstablished;

        return new EventTimeObservation(original, binding, reached, prepared, acquisition,
            availability, nullReason, loss, failure);
    }

    private static bool HasExplicitClockContext(object value) => value switch {
        DateTime { Kind: DateTimeKind.Utc } => true,
        DateTimeOffset => true,
        // A deliberately narrow lexical qualification of explicit ISO offsets.
        // The existing scalar engine owns timestamp interpretation. Do not parse
        // or evaluate the time twice, or infer a zone from the collector clock.
        string text => ExplicitOffsetTimestamp().IsMatch(text),
        _ => false
    };

    [GeneratedRegex(@"\A[0-9]{4}-[0-9]{2}-[0-9]{2}[T ][0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]{1,7})?(?:Z|[+-][0-9]{2}:[0-9]{2})\z", RegexOptions.CultureInvariant)]
    private static partial Regex ExplicitOffsetTimestamp();
}
