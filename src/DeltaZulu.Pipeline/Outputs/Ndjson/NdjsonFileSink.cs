using System.Text.Json;
using DeltaZulu.Pipeline.Core.Abstractions;
using DeltaZulu.Pipeline.Core.Events;
using DeltaZulu.Pipeline.Core.Ndjson;

namespace DeltaZulu.Pipeline.Outputs.Ndjson;

public sealed class NdjsonFileSink : IOutputWriter
{
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly Lock _lock = new();
    private readonly FileStream _stream;
    private bool _disposed;

    public NdjsonFileSink(string path, string name = "ndjson-file", bool prettyPrint = false)
    {
        Name = name;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".");
        _stream = new FileStream(path, new FileStreamOptions {
            Mode = FileMode.Append,
            Access = FileAccess.Write,
            Share = FileShare.Read,
            BufferSize = 64 * 1024,
            Options = FileOptions.SequentialScan
        });
        _jsonOptions = NdjsonSerializerOptions.CreateDefault();
        _jsonOptions.WriteIndented = prettyPrint;
    }

    public string Name { get; }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _stream.Dispose();
        }
    }

    public void OnCompleted() => Dispose();

    public void OnError(Exception error)
    {
        var errorRecord = NdjsonErrorRecord.FromException(error);
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            JsonSerializer.Serialize(_stream, errorRecord, _jsonOptions);
            _stream.WriteByte((byte)'\n');
            _stream.Flush();
        }
    }

    public void OnNext(ResourceOutputRecord value) => Write(value, null);

    public void Write(ResourceOutputRecord value, Action<ResourceOutputRecord, OutputWriteOutcome>? report)
    {
        bool accepted;
        try
        {
            lock (_lock)
            {
                accepted = !_disposed;
                if (accepted)
                {
                    JsonSerializer.Serialize(_stream, value, _jsonOptions);
                    _stream.WriteByte((byte)'\n');
                }
            }
        }
        catch
        {
            // Serialization or I/O may fail after some bytes have been written.
            report?.Invoke(value, OutputWriteOutcome.Unresolved);
            throw;
        }

        report?.Invoke(value, accepted ? OutputWriteOutcome.Accepted : OutputWriteOutcome.Rejected);
    }
}
