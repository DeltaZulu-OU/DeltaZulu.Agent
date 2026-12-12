using System.Collections.Concurrent;
using System.Reflection;
using DeltaZulu.Pipeline.Inputs.Etw;
using Microsoft.Diagnostics.Tracing;

namespace DeltaZulu.Pipeline.Inputs.Windows;

internal static class TraceEventSourceEventMapper
{
    private static readonly IEtwPayloadMaterializer PayloadMaterializer = new TraceEventPayloadMaterializer();

    // Keep this mapper limited to the ETW envelope and provider payload fields.
    // Resolver, enrichment, and normalized DeltaZulu fields must be added by an
    // explicit schema extension with provenance metadata.
    public static IReadOnlyDictionary<string, object?> ToDictionary(
        TraceEvent data,
        IReadOnlySet<string>? selectedPayloadFields = null) => ToDictionary(data, selectedPayloadFields, out _);

    public static IReadOnlyDictionary<string, object?> ToDictionary(
        TraceEvent data,
        IReadOnlySet<string>? selectedPayloadFields,
        out EtwPayloadMaterializationResult payloadMaterialization)
    {
        var envelope = ToEnvelope(data);
        var payloadNames = SafePayloadNames(data);
        var fields = new Dictionary<string, object?>(EstimateFieldCapacity(payloadNames, selectedPayloadFields), StringComparer.Ordinal);
        envelope.AddTo(fields);
        fields["EventName"] = data.EventName;

        var payload = new Dictionary<string, object?>(StringComparer.Ordinal);
        payloadMaterialization = PayloadMaterializer.AddSelected(data, payloadNames, selectedPayloadFields, payload);
        MergePayload(fields, payload);
        EtwSourceContractNormalizer.AddTraceEventProvenance(fields);

        return fields;
    }

    internal const string PayloadCollisionsField = "EtwPayloadCollisions";

    internal static void MergePayload(Dictionary<string, object?> fields, IReadOnlyDictionary<string, object?> payload)
    {
        var reserved = new HashSet<string>(fields.Keys, StringComparer.OrdinalIgnoreCase) {
            EtwSourceContractNormalizer.ReaderField, PayloadCollisionsField
        };
        Dictionary<string, object?>? collisions = null;
        foreach (var field in payload)
        {
            if (reserved.Contains(field.Key))
                (collisions ??= new Dictionary<string, object?>(StringComparer.Ordinal)).Add(field.Key, field.Value);
            else
                fields.Add(field.Key, field.Value);
        }
        if (collisions is not null)
            fields.Add(PayloadCollisionsField, collisions);
    }

    private static int EstimateFieldCapacity(string[] payloadNames, IReadOnlySet<string>? selectedPayloadFields)
    {
        const int EnvelopeFieldCount = 21;
        var payloadFieldCount = selectedPayloadFields is { Count: > 0 }
            ? selectedPayloadFields.Count
            : payloadNames.Length;

        return EnvelopeFieldCount + payloadFieldCount;
    }

    internal static NativeEtwEnvelope ToEnvelope(TraceEvent data) => new()
    {
        ProviderGuid = data.ProviderGuid,
        ProviderName = data.ProviderName,
        EventId = (int)data.ID,
        Opcode = (int)data.Opcode,
        OpcodeName = data.OpcodeName,
        Version = data.Version,
        Task = (int)data.Task,
        TaskName = data.TaskName,
        Level = (int)data.Level,
        LevelName = data.Level.ToString(),
        Keywords = (long)data.Keywords,
        // TraceEvent 4.0.2 returns a local presentation of its QPC-derived UTC instant.
        TimestampUtc = data.TimeStamp.ToUniversalTime(),
        ProcessId = data.ProcessID,
        ThreadId = data.ThreadID,
        ActivityId = data.ActivityID,
        RelatedActivityId = GetOptional<Guid?>(data, "RelatedActivityID", "RelatedActivityId"),
        Channel = GetOptional<int?>(data, "Channel"),
        ProcessorId = GetOptional<int?>(data, "ProcessorNumber", "ProcessorId"),
        TimestampRaw = GetOptional<long?>(data, "TimeStampQPC", "TimeStampRaw"),
        PayloadLength = GetOptional<int?>(data, "EventDataLength", "PayloadLength")
    };

    internal static string[] SafePayloadNames(TraceEvent data)
    {
        try
        {
            return data.PayloadNames;
        }
        catch
        {
            return [];
        }
    }

    // TraceEvent hands back one of a small, session-bounded set of concrete runtime
    // types (one per distinct provider/event/version template), so caching PropertyInfo
    // by (Type, name) turns what would otherwise be a reflection metadata scan on every
    // single event into a one-time lookup per distinct event template.
    private static readonly ConcurrentDictionary<(Type Type, string PropertyName), PropertyInfo?> OptionalPropertyCache = new();

    private static T? GetOptional<T>(TraceEvent data, params string[] propertyNames)
    {
        var type = data.GetType();
        foreach (var propertyName in propertyNames)
        {
            var property = OptionalPropertyCache.GetOrAdd(
                (type, propertyName),
                static key => key.Type.GetProperty(key.PropertyName, BindingFlags.Instance | BindingFlags.Public));
            if (property is null)
            {
                continue;
            }

            object? value;
            try
            {
                value = property.GetValue(data);
            }
            catch
            {
                continue;
            }

            if (value is null)
            {
                return default;
            }

            if (value is T typed)
            {
                return typed;
            }

            try
            {
                var targetType = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
                return (T)Convert.ChangeType(value, targetType);
            }
            catch
            {
                continue;
            }
        }

        return default;
    }
}
