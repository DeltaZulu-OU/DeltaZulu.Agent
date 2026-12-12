using System.Globalization;
using DeltaZulu.Pipeline.Core.Events;

namespace DeltaZulu.Pipeline.Inputs.Auditd;

public sealed class AuditdEventAssembler
{
    private static readonly HashSet<string> CompletionRecordTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "EOE", "PROCTITLE"
    };

    private static readonly HashSet<string> MultiInstanceRecordTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "PATH", "SOCKADDR", "OBJ_PID", "FD_PAIR", "BPRM_FCAPS"
    };

    private readonly Dictionary<string, List<AuditdRecord>> _pending = new(StringComparer.OrdinalIgnoreCase);

    public int PendingCount => _pending.Count;

    public SourceEvent? Accept(AuditdRecord record, bool flushImmediately = false)
    {
        if (record.Type.Equals("EOE", StringComparison.OrdinalIgnoreCase))
        {
            return Flush(record.Id);
        }

        if (!_pending.TryGetValue(record.Id, out var records))
        {
            records = [];
            _pending[record.Id] = records;
        }

        records.Add(record);

        if (flushImmediately || CompletionRecordTypes.Contains(record.Type))
        {
            return Flush(record.Id);
        }

        return null;
    }

    public SourceEvent? Flush(string id)
    {
        if (!_pending.Remove(id, out var records) || records.Count == 0)
        {
            return null;
        }

        return BuildEvent(id, records);
    }

    public IEnumerable<SourceEvent> FlushAll()
    {
        foreach (var id in _pending.Keys.ToList())
        {
            var evt = Flush(id);
            if (evt is not null)
            {
                yield return evt;
            }
        }
    }

    private static SourceEvent BuildEvent(string id, IReadOnlyList<AuditdRecord> records)
    {
        var timestamp = ParseOriginalTimestamp(id);
        // Native Timestamp is an exact-case scalar. Audit record types are
        // uppercase and remain independently addressable (e.g. TIMESTAMP).
        var eventFields = new Dictionary<string, object?>(StringComparer.Ordinal) {
            ["ID"] = id,
            ["Timestamp"] = timestamp?.UtcDateTime,
            ["RawEvent"] = records.Select(r => r.RawLine).ToArray()
        };

        var declarations = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var group in records.GroupBy(r => r.Type, StringComparer.OrdinalIgnoreCase))
        {
            var values = group.Select(NormalizeRecord).ToList();
            // The assembler owns the top-level group representation, regardless
            // of the scalar shapes of the group's individual payload members.
            declarations[group.Key] = "dynamic";
            if (MultiInstanceRecordTypes.Contains(group.Key))
            {
                eventFields[group.Key] = values;
            }
            else if (values.Count == 1)
            {
                eventFields[group.Key] = values[0];
            }
            else
            {
                eventFields[group.Key] = values;
            }
        }

        var metadata = new ResourceMetadata {
            SourceType = "LinuxAuditd",
            SourceName = "auditd",
            Platform = "linux",
            Hostname = Environment.MachineName,
            ParserName = nameof(AuditdEventAssembler),
            OriginalTimestamp = timestamp,
            RawPreserved = true
        };

        return new SourceEvent(metadata, eventFields) {
            NativeSchema = "LinuxAuditd.AssembledEvent", DeclaredFieldTypes = declarations
        };
    }

    private static DateTimeOffset? ParseOriginalTimestamp(string id)
    {
        // Linux audit IDs carry Unix epoch seconds, a decimal fraction and
        // a serial. Never consult the acquisition clock or local timezone.
        var value = id.AsSpan();
        var colon = value.IndexOf(':');
        var dot = value.IndexOf('.');
        if (dot <= 0 || colon <= dot + 1 ||
            !ulong.TryParse(value[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out _) ||
            !long.TryParse(value[..dot], NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) ||
            seconds > DateTimeOffset.MaxValue.ToUnixTimeSeconds())
        {
            return null;
        }

        var fraction = value[(dot + 1)..colon];
        if (fraction.Length > 7 ||
            !long.TryParse(fraction, NumberStyles.None, CultureInfo.InvariantCulture, out var ticks))
        {
            return null;
        }

        // Scale the decimal fraction exactly to the existing 100 ns carrier.
        // Unrepresentable precision is not silently rounded into an instant.
        for (var i = fraction.Length; i < 7; i++)
            ticks *= 10;

        return DateTimeOffset.FromUnixTimeSeconds(seconds).AddTicks(ticks);
    }

    private static Dictionary<string, object?> NormalizeRecord(AuditdRecord record)
    {
        var fields = new Dictionary<string, object?>(record.Fields, StringComparer.OrdinalIgnoreCase);

        if (record.Type.Equals("EXECVE", StringComparison.OrdinalIgnoreCase))
        {
            var args = fields
                .Where(k => k.Key.StartsWith("a", StringComparison.OrdinalIgnoreCase) && int.TryParse(k.Key[1..], out _))
                .OrderBy(k => int.Parse(k.Key[1..]))
                .Select(k => k.Value)
                .ToArray();
            fields["ARGV"] = args;
        }

        if (record.Type.Equals("PROCTITLE", StringComparison.OrdinalIgnoreCase) && fields.TryGetValue("proctitle", out var proctitle) && proctitle is string s)
        {
            fields["ARGV"] = s.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        }

        if (record.Type.Equals("PATH", StringComparison.OrdinalIgnoreCase) && fields.TryGetValue("name", out var nameVal) && nameVal is string name)
        {
            var decoded = TryDecodeHexPath(name);
            if (decoded is not null)
            {
                fields["name"] = decoded;
            }
        }

        return fields;
    }

    private static string? TryDecodeHexPath(string value)
    {
        if (value.Length == 0 || value.Length % 2 != 0)
        {
            return null;
        }

        for (var i = 0; i < value.Length; i++)
        {
            if (!Uri.IsHexDigit(value[i]))
            {
                return null;
            }
        }

        try
        {
            var bytes = Convert.FromHexString(value);
            return System.Text.Encoding.UTF8.GetString(bytes);
        }
        catch
        {
            return null;
        }
    }
}
