using System.Globalization;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using CsvHelper;
using DeltaZulu.Pipeline.Core.Abstractions;
using DeltaZulu.Pipeline.Core.Events;

namespace DeltaZulu.Pipeline.Inputs.Files;

public sealed class CsvFileInput : ISourceInput
{
    private readonly string _path;

    public CsvFileInput(string path, string name = "csv-file")
    {
        _path = path;
        Name = name;
    }

    public string Name { get; }

    public IObservable<SourceEvent> Open(CancellationToken cancellationToken = default) => Observable.Create<SourceEvent>(observer => {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _ = Task.Run(() => ReadAsync(observer, cts.Token), cts.Token);
        return Disposable.Create(() => cts.Cancel());
    });

    private static object? Coerce(string? value)
    {
        if (value is null)
        {
            return null;
        }

        if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l))
        {
            return l;
        }

        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
        {
            return d;
        }

        if (bool.TryParse(value, out var b))
        {
            return b;
        }

        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto))
        {
            return dto;
        }

        return value;
    }

    private async Task ReadAsync(IObserver<SourceEvent> observer, CancellationToken cancellationToken)
    {
        try
        {
            // Release the file before notifying observers of completion.
            {
                await using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(stream);
                using var csv = CsvReader.Create(reader, new CsvReaderOptions {
                    Separator = ',',
                    MalformedData = CsvMalformedDataHandling.Throw,
                    MissingField = CsvMissingFieldHandling.Throw
                }, leaveOpen: true);

                await csv.ReadHeaderAsync(cancellationToken).ConfigureAwait(false);
                var headers = csv.Headers;
                while (await csv.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var fields = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                    foreach (var header in headers)
                    {
                        fields[header] = Coerce(csv.GetString(header));
                    }

                    var metadata = new ResourceMetadata {
                        SourceType = "Csv",
                        SourceName = Name,
                        Platform = "portable",
                        Hostname = Environment.MachineName,
                        ParserName = nameof(CsvFileInput),
                        RawPreserved = false
                    };

                    observer.OnNext(new SourceEvent(metadata, fields));
                }
            }

            observer.OnCompleted();
        }
        catch (OperationCanceledException)
        {
            observer.OnCompleted();
        }
        catch (Exception ex)
        {
            observer.OnError(ex);
        }
    }
}
