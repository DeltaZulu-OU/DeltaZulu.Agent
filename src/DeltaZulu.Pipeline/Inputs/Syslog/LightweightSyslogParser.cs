using System.Text.RegularExpressions;
using DeltaZulu.Parse;
using DeltaZulu.Pipeline.Core.Events;
using DeltaZulu.Pipeline.Inputs.Common;

namespace DeltaZulu.Pipeline.Inputs.Syslog;

/// <summary>
/// Maps the RFC 3164 and RFC 5424 envelopes decoded by DeltaZulu.Parse into
/// the agent's source-event contract while preserving RawMessage for recovery.
/// </summary>
public sealed partial class LightweightSyslogParser
{
    public SourceEvent Parse(string rawMessage, string sourceName, string? sourceAddress = null)
    {
        var receivedAt = DateTimeOffset.UtcNow;
        var fields = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) {
            ["RawMessage"] = rawMessage,
            ["ReceivedAt"] = receivedAt
        };

        if (!string.IsNullOrWhiteSpace(sourceAddress))
        {
            fields["SourceIpAddress"] = sourceAddress;
        }

        if (SyslogDecoder.TryDecode(rawMessage, out var envelope))
        {
            // The decoder also accepts incomplete or permissively parsed
            // timestamps. Only a source-supplied RFC 5424 instant qualifies.
            var sourceTime = envelope.Framing == SyslogFraming.Rfc5424 &&
                envelope.Timestamp.HasValue && SourceTimestampPrefix().IsMatch(rawMessage)
                ? envelope.Timestamp : null;
            ApplyEnvelope(envelope, fields, sourceTime);
            ExtractKeyValues(fields);
            return CreateEvent(fields, sourceName, sourceTime?.ToUniversalTime());
        }

        fields["Message"] = rawMessage;
        ExtractKeyValues(fields);
        return CreateEvent(fields, sourceName);
    }

    private static SourceEvent CreateEvent(IReadOnlyDictionary<string, object?> fields, string sourceName,
        DateTimeOffset? originalTimestamp = null)
    {
        var hostname = fields.TryGetValue("Hostname", out var host) ? host?.ToString() : Environment.MachineName;
        var metadata = new ResourceMetadata {
            SourceType = "LinuxSyslog",
            SourceName = sourceName,
            Platform = "linux",
            Hostname = string.IsNullOrWhiteSpace(hostname) ? Environment.MachineName : hostname!,
            ParserName = nameof(LightweightSyslogParser),
            OriginalTimestamp = originalTimestamp,
            RawPreserved = true
        };

        return new SourceEvent(metadata, fields) { NativeSchema = "LinuxSyslog.Native" };
    }

    private static void ApplyEnvelope(SyslogEnvelope envelope, IDictionary<string, object?> fields,
        DateTimeOffset? sourceTime)
    {
        if (envelope.Facility is int facility && envelope.Severity is int severity)
        {
            var priority = (facility * 8) + severity;
            var decoded = SyslogPriority.Decode(priority);
            fields["Priority"] = priority;
            fields["Facility"] = decoded.Facility;
            fields["Severity"] = decoded.Severity;
        }

        fields["Message"] = envelope.Msg;
        fields["Timestamp"] = sourceTime;
        fields["Hostname"] = envelope.Host;
        fields["AppName"] = envelope.AppName;
        fields["ProcessName"] = envelope.AppName;

        if (envelope.Framing == SyslogFraming.Rfc5424)
        {
            fields["SyslogVersion"] = "1";
            fields["MsgId"] = envelope.MsgId;
            fields["StructuredData"] = envelope.StructuredData;
            fields["ProcId"] = envelope.ProcId;
        }

        if (int.TryParse(envelope.ProcId, out var processId))
        {
            fields["ProcessId"] = processId;
        }
    }

    // RFC 5424 sections 6 and 6.2.3. Validate only the source token's
    // lexical shape; the existing decoder owns calendar/offset conversion.
    // RFC 3164 inference is not an authoritative observed instant.
    [GeneratedRegex(@"\A<[0-9]{1,3}>1 [0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-5][0-9](?:\.[0-9]{1,6})?(?:Z|[+-][0-9]{2}:[0-9]{2}) ", RegexOptions.CultureInvariant)]
    private static partial Regex SourceTimestampPrefix();

    private static void ExtractKeyValues(IDictionary<string, object?> fields)
    {
        if (!fields.TryGetValue("Message", out var messageObject) || messageObject is not string message)
        {
            return;
        }

        var extracted = LogFieldNormalizer.ParseKeyValueFields(message, static (_, value, _) => value);

        if (extracted.Count > 0)
        {
            fields["ExtractedData"] = extracted;
        }
    }
}
