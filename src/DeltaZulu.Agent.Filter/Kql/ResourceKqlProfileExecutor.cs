using System.Reactive.Disposables;
using System.Reactive.Kql;
using System.Reactive.Kql.CustomTypes;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text;
using DeltaZulu.Forward;
using DeltaZulu.Pipeline.Core.Abstractions;
using DeltaZulu.Pipeline.Core.Events;
using DeltaZulu.Pipeline.Core.Profiles;
using DeltaZulu.Pipeline.Core.Observability;

namespace DeltaZulu.Agent.Filter.Kql;

/// <summary>
/// Executes resource profile KQL over SourceEvent rows.
/// This class intentionally keeps KQL as the profile language while preserving source-native fields in NDJSON output.
/// </summary>
public sealed class ResourceKqlProfileExecutor : IProfileExecutor
{
    private static readonly Lazy<bool> ScalarFunctionsRegistered = new(RegisterScalarFunctions, LazyThreadSafetyMode.ExecutionAndPublication);

    private readonly bool _interactive;
    private readonly bool _requireEventTime;
    private readonly Lock _gate = new();
    private readonly List<IDisposable> _subscriptions = [];
    private readonly List<string> _temporaryQueryFiles = [];
    private int _disposed;

    public ResourceKqlProfileExecutor(bool interactive = false) : this(interactive, requireEventTime: false) { }

    // Qualification mode uses the real runtime entry points without changing
    // the default production behaviour before bundled profile migration.
    internal ResourceKqlProfileExecutor(bool interactive, bool requireEventTime)
    {
        if (interactive && requireEventTime)
            throw new ArgumentException("EventTime requires production query admission.", nameof(requireEventTime));
        _interactive = interactive;
        _requireEventTime = requireEventTime;
    }

    public void ValidateProfile(ResourceProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (!profile.Enabled || _interactive)
            return;

        const string observableName = "Source";
        var table = string.IsNullOrWhiteSpace(profile.Input.Table) ? observableName : profile.Input.Table;
        var query = string.IsNullOrWhiteSpace(profile.Filter.Query) ? table : profile.Filter.Query;
        string? normalized = null;
        try
        {
            var normalizer = DeclaredFieldNormalizer.ForProfile(table, profile);
            normalized = NormalizeQueryForRxKql(query, table, observableName);
            if (_requireEventTime)
                _ = ProductionQueryAdmission.CompileEventTime(normalized, observableName, normalizer);
            else
                _ = ProductionQueryAdmission.Compile(normalized, observableName, normalizer);
        }
        catch (Exception ex)
        {
            throw CreateQueryException(profile.Id, KqlQueryFailureStage.ProductionAdmission, query, normalized, ex);
        }
    }

    /// <summary>
    /// Normalizes Kusto syntax aliases that are not accepted by Microsoft.Rx.Kql.
    /// </summary>
    public static string NormalizeQueryForRxKql(string query) => NormalizeQueryForRxKql(query, inputTableName: null, observableName: null);

    public static string NormalizeQueryForRxKql(string query, string? inputTableName, string? observableName)
    {
        ArgumentNullException.ThrowIfNull(query);

        const string notInAlias = "notin";
        var normalized = new StringBuilder(query.Length);
        var inSingleQuotedString = false;
        var inDoubleQuotedString = false;

        for (var i = 0; i < query.Length; i++)
        {
            var current = query[i];

            if (current == '\'' && !inDoubleQuotedString)
            {
                normalized.Append(current);
                if (inSingleQuotedString && i + 1 < query.Length && query[i + 1] == '\'')
                {
                    normalized.Append(query[++i]);
                    continue;
                }

                inSingleQuotedString = !inSingleQuotedString;
                continue;
            }

            if (current == '"' && !inSingleQuotedString)
            {
                normalized.Append(current);
                if (inDoubleQuotedString && i + 1 < query.Length && query[i + 1] == '"')
                {
                    normalized.Append(query[++i]);
                    continue;
                }

                inDoubleQuotedString = !inDoubleQuotedString;
                continue;
            }

            if (!inSingleQuotedString && !inDoubleQuotedString)
            {
                if (!string.IsNullOrWhiteSpace(inputTableName)
                    && !string.IsNullOrWhiteSpace(observableName)
                    && !inputTableName.Equals(observableName, StringComparison.OrdinalIgnoreCase)
                    && IsKeywordAt(query, i, inputTableName))
                {
                    normalized.Append(observableName);
                    i += inputTableName.Length - 1;
                    continue;
                }

                if (IsKeywordAt(query, i, notInAlias))
                {
                    normalized.Append("!in");
                    i += notInAlias.Length - 1;
                    continue;
                }
            }

            normalized.Append(current);
        }

        return RewriteHasAnyExpressions(normalized.ToString());
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        IDisposable[] subscriptions;
        string[] temporaryQueryFiles;
        lock (_gate)
        {
            subscriptions = [.. _subscriptions];
            temporaryQueryFiles = [.. _temporaryQueryFiles];
        }

        foreach (var subscription in subscriptions)
        {
            subscription.Dispose();
        }

        foreach (var temporaryQueryFile in temporaryQueryFiles)
        {
            try { File.Delete(temporaryQueryFile); }
            catch { /* best effort cleanup */ }
        }
    }

    public IObservable<ResourceOutputRecord> Execute(
        IObservable<SourceEvent> source, ResourceProfile profile,
        CancellationToken cancellationToken = default) =>
        Execute(source, profile, cancellationToken, null);

    public IObservable<ResourceOutputRecord> Execute(
        IObservable<SourceEvent> source, ResourceProfile profile,
        CancellationToken cancellationToken, Action<SourceEvent>? onFiltered) =>
        ExecuteCore(source, profile, cancellationToken, onFiltered, null);

    // Explicit qualification path through the production executor. Do not
    // activate the new contract for existing profiles before migration.
    internal IObservable<ResourceOutputRecord> ExecuteWithEventTime(
        IObservable<SourceEvent> source, ResourceProfile profile,
        CancellationToken cancellationToken, Action<SourceEvent>? onFiltered,
        Action<SourceEvent, EventTimeBinding, DateTime?> onPrepared,
        Action<EventTimeObservation>? onTemporal = null)
    {
        ArgumentNullException.ThrowIfNull(onPrepared);
        if (_interactive)
            throw new InvalidOperationException("EventTime capture requires production query admission.");
        return ExecuteCore(source, profile, cancellationToken, onFiltered, onPrepared, onTemporal);
    }

    private IObservable<ResourceOutputRecord> ExecuteCore(
        IObservable<SourceEvent> source, ResourceProfile profile,
        CancellationToken cancellationToken, Action<SourceEvent>? onFiltered,
        Action<SourceEvent, EventTimeBinding, DateTime?>? onPrepared,
        Action<EventTimeObservation>? onTemporal = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(profile);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (!profile.Enabled)
        {
            return Observable.Empty<ResourceOutputRecord>();
        }

        _ = ScalarFunctionsRegistered.Value;

        return Observable.Create<ResourceOutputRecord>(observer => {
            const string observableName = "Source";
            var inputTableName = string.IsNullOrWhiteSpace(profile.Input.Table) ? observableName : profile.Input.Table;
            var originalQuery = string.IsNullOrWhiteSpace(profile.Filter.Query)
                ? inputTableName
                : profile.Filter.Query;
            string normalizedQuery;
            DeclaredFieldNormalizer normalizer;
            QueryFieldLineage lineage;
            try
            {
                normalizer = DeclaredFieldNormalizer.ForProfile(inputTableName, profile);
                normalizedQuery = NormalizeQueryForRxKql(originalQuery, inputTableName, observableName);
                lineage = QueryFieldLineage.Compile(normalizedQuery, observableName);
            }
            catch (Exception ex)
            {
                observer.OnError(CreateQueryException(profile.Id, KqlQueryFailureStage.ShimNormalization, originalQuery, null, ex));
                return Disposable.Empty;
            }

            EventTimeBinding? eventTimeBinding = null;
            if (!_interactive)
            {
                try
                {
                    if (!_requireEventTime && onPrepared is null)
                        lineage = ProductionQueryAdmission.Compile(normalizedQuery, observableName, normalizer);
                    else
                        eventTimeBinding = ProductionQueryAdmission.CompileEventTime(normalizedQuery, observableName, normalizer, out lineage);
                }
                catch (Exception ex)
                {
                    observer.OnError(CreateQueryException(profile.Id, KqlQueryFailureStage.ProductionAdmission, originalQuery, normalizedQuery, ex));
                    return Disposable.Empty;
                }
            }

            var queryPath = CreateTemporaryQueryFile(profile.Id, normalizedQuery);
            var disposables = new CompositeDisposable();

            // Guards every terminal notification sent to `observer` (error, source completion, or
            // cancellation) so exactly one of them wins, regardless of which fires first.
            var terminalSignaled = 0;
            SourceEvent? capturedSource = null;
            SourceEvent? originalForCapture = null;
            bool preparedReached = false;
            DateTime? preparedTime = null;
            ResourceOutputRecord? capturedResult = null;
            string? capturedFailure = null;

            var kqlRows = new Subject<IDictionary<string, object>>();
            disposables.Add(kqlRows);

            try
            {
                // KqlNodeHub must subscribe to kqlRows before the source starts emitting into it.
                // Otherwise synchronous or finite sources can complete the Subject before the hub sees events.
                Action<KqlOutput> handleOutput = kqlOutput => {
                    if (_interactive)
                    {
                        OnKqlOutput(kqlOutput, profile, observer, capturedSource, lineage, normalizer);
                        return;
                    }
                    if (capturedSource is null || capturedResult is not null)
                    {
                        capturedFailure = "output-shape-error";
                        return;
                    }
                    try
                    {
                        capturedResult = PreserveProductionEvidence(
                            kqlOutput.Output.ToDictionary(k => k.Key, v => (object?)v.Value, StringComparer.Ordinal),
                            capturedSource, profile, lineage, normalizer);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                    {
                        capturedFailure = "output-shape-error";
                    }
                };

                KqlNodeHub hub;
                if (eventTimeBinding is { } binding)
                {
                    hub = new KqlNodeHub(handleOutput, (_, row) => {
                        if (Volatile.Read(ref terminalSignaled) != 0 || cancellationToken.IsCancellationRequested)
                            return;
                        if (originalForCapture is null || !row.TryGetValue("EventTime", out var value))
                            throw new InvalidOperationException("Prepared EventTime or source occurrence is missing.");
                        DateTime? timestamp = value switch {
                            null => null,
                            DateTime { Kind: DateTimeKind.Utc } utc => utc,
                            _ => throw new InvalidOperationException("Prepared EventTime is not a UTC datetime.")
                        };
                        preparedReached = true;
                        preparedTime = timestamp;
                        onPrepared?.Invoke(originalForCapture, binding, timestamp);
                    });
                    disposables.Add(hub._node);
                    disposables.Add(hub._outputSubscription);
                    hub._node.AddCslFile(queryPath);
                    hub.AddInput(observableName, kqlRows);
                    disposables.Add(hub._inputSubscriptions[observableName]);
                }
                else
                {
                    hub = KqlNodeHub.FromFiles(kqlRows, handleOutput, observableName, queryPath);
                }

                foreach (var failedQuery in hub._node.FailedKqlQueryList)
                {
                    if (Interlocked.Exchange(ref terminalSignaled, 1) == 0)
                    {
                        observer.OnError(CreateQueryException(profile.Id, KqlQueryFailureStage.RxKqlParsing, originalQuery, normalizedQuery, failedQuery.FailureReason));
                    }
                }

                if (hub._node.FailedKqlQueryList.Count > 0)
                {
                    return disposables;
                }

                hub._node.KqlKqlQueryFailed += (_, args) => {
                    if (!_interactive && capturedSource is not null)
                    {
                        capturedFailure = "evaluation-error";
                        return;
                    }
                    if (Interlocked.Exchange(ref terminalSignaled, 1) == 0)
                    {
                        observer.OnError(CreateQueryException(profile.Id, KqlQueryFailureStage.RxKqlExecution, originalQuery, normalizedQuery, args.Exception));
                    }
                };
                hub._node.EnableFailedKqlQueryEvents = true;

                if (hub._outputSubscription is not null)
                {
                    lock (_gate)
                    {
                        _subscriptions.Add(hub._outputSubscription);
                    }

                    if (eventTimeBinding is null)
                        disposables.Add(hub._outputSubscription);
                }

                var sourceSubscription = source.Synchronize().Select(sourceEvent => {
                    var incoming = DeclaredFieldNormalizer.PrepareIncoming(sourceEvent);
                    var conflicts = normalizer.FindReceivingConflicts(incoming);
                    var collision = !_interactive && conflicts.Count == 0
                        ? lineage.NonIdentityWrites.FirstOrDefault(name => incoming.Fields.ContainsKey(name))
                        : null;
                    if (!_interactive && incoming.Fields.Keys.Any(name => name.Equals("_metadata", StringComparison.OrdinalIgnoreCase)))
                        collision ??= "_metadata";
                    if (eventTimeBinding is not null &&
                        incoming.Fields.Keys.Any(name => name.Equals("EventTime", StringComparison.OrdinalIgnoreCase)))
                        collision ??= "EventTime";
                    var failure = incoming.QueryFailure ?? (collision is null ? null : "output-collision");
                    return (Original: sourceEvent, Source: conflicts.Count == 0 && failure is null ? NormalizeSource(incoming, normalizer) : incoming,
                        Conflicts: conflicts, Failure: failure);
                }).Subscribe(
                    candidate => {
                        EventTimeObservation? ObserveTemporal(bool reached, DateTime? time, string? failure)
                        {
                            if (eventTimeBinding is not { } binding ||
                                Volatile.Read(ref terminalSignaled) != 0 || cancellationToken.IsCancellationRequested)
                                return null;
                            var evidence = EventTimeObservation.Create(candidate.Original, candidate.Source,
                                binding.SourceField, binding.UsesConversion, reached, time, failure);
                            onTemporal?.Invoke(evidence);
                            return evidence;
                        }

                        if (candidate.Conflicts.Count > 0)
                        {
                            var temporal = ObserveTemporal(false, null, "schema-conflict");
                            var retained = ResourceOutputRecord.FromSource(candidate.Source, profile.Id, profile.Version);
                            var metadata = new Dictionary<string, object?>(retained.Metadata, StringComparer.OrdinalIgnoreCase) {
                                ["queryDisposition"] = "schema-conflict"
                            };
                            observer.OnNext(retained with { Metadata = metadata, SchemaConflicts = candidate.Conflicts,
                                ObservationKey = LogTelemetryKey.FromSourceEvent(candidate.Original), TemporalEvidence = temporal });
                            return;
                        }

                        var key = LogTelemetryKey.FromSourceEvent(candidate.Original);
                        if (candidate.Failure is not null)
                        {
                            var temporal = ObserveTemporal(false, null, candidate.Failure);
                            observer.OnNext(RetainQueryFailure(candidate.Source, profile, candidate.Failure) with {
                                ObservationKey = key, TemporalEvidence = temporal });
                            return;
                        }

                        Interlocked.Exchange(ref capturedSource, candidate.Source);
                        capturedResult = null;
                        capturedFailure = null;
                        originalForCapture = eventTimeBinding is null ? null : candidate.Original;
                        preparedReached = false;
                        preparedTime = null;
                        try
                        {
                            TryNotifyKqlRows(kqlRows, rows => rows.OnNext(normalizer.CreateQueryRow(candidate.Source.ToKqlRow(), candidate.Source.DeclaredFieldTypes)));
                        }
                        finally
                        {
                            originalForCapture = null;
                        }
                        if (!_interactive)
                        {
                            // Row-local RxKql execution is synchronous; only this point
                            // classifies a completed evaluation as an intentional drop.
                            var result = capturedResult;
                            var failure = capturedFailure;
                            capturedSource = null;
                            capturedResult = null;
                            capturedFailure = null;
                            var temporal = ObserveTemporal(preparedReached, preparedTime, failure);
                            preparedReached = false;
                            preparedTime = null;
                            if (failure is not null)
                                observer.OnNext(RetainQueryFailure(candidate.Source, profile, failure) with {
                                    ObservationKey = key, TemporalEvidence = temporal });
                            else if (result is not null)
                                observer.OnNext(result with { ObservationKey = key, TemporalEvidence = temporal });
                            else if (Volatile.Read(ref terminalSignaled) == 0 && !cancellationToken.IsCancellationRequested)
                                onFiltered?.Invoke(candidate.Original);
                        }
                    },
                    error => {
                        // Notify `observer` first: Rx's Subscribe(onNext, onError, onCompleted)
                        // auto-detaches (disposes `disposables`, including `kqlRows`) as soon as
                        // OnError is delivered, so by the time we reach TryNotifyKqlRows below,
                        // kqlRows is already disposed and the call is a harmlessly-swallowed
                        // ObjectDisposedException. Notifying kqlRows first would instead forward
                        // the error into a still-live KqlNodeHub, whose internal KqlNode subscribes
                        // without an error handler -- Rx's default unhandled-OnError behavior is to
                        // rethrow, which would escape this callback entirely.
                        if (Interlocked.Exchange(ref terminalSignaled, 1) == 0)
                        {
                            observer.OnError(error);
                        }

                        TryNotifyKqlRows(kqlRows, rows => rows.OnError(error));
                    },
                    () => {
                        TryNotifyKqlRows(kqlRows, rows => rows.OnCompleted());

                        // The KQL hub processes rows synchronously as they're pushed, so once the
                        // source completes and the hub has been told, every resulting output row has
                        // already reached `observer` -- it's safe to complete the outer observer here
                        // rather than only on cancellation, which otherwise never fires for finite
                        // sources (e.g. a single Observable.Return per event) until the whole pipeline
                        // shuts down.
                        if (Interlocked.Exchange(ref terminalSignaled, 1) == 0)
                        {
                            observer.OnCompleted();
                        }
                    });
                disposables.Add(sourceSubscription);

                disposables.Add(cancellationToken.Register(() => {
                    if (Interlocked.Exchange(ref terminalSignaled, 1) == 0)
                    {
                        observer.OnCompleted();
                    }
                }));
            }
            catch (Exception ex)
            {
                if (Interlocked.Exchange(ref terminalSignaled, 1) == 0)
                {
                    observer.OnError(CreateQueryException(profile.Id, KqlQueryFailureStage.RxKqlParsing, originalQuery, normalizedQuery, ex));
                }
            }

            return disposables;
        });
    }


    private static string RewriteHasAnyExpressions(string query)
    {
        const string hasAnyOperator = "has_any";
        var rewritten = new StringBuilder(query.Length);
        var searchStart = 0;

        while (TryFindKeywordOutsideStrings(query, hasAnyOperator, searchStart, out var operatorIndex))
        {
            var leftStart = FindLeftOperandStart(query, operatorIndex);
            var leftOperand = query[leftStart..operatorIndex].Trim();
            var valuesStart = SkipWhitespace(query, operatorIndex + hasAnyOperator.Length);

            if (leftOperand.Length == 0 || valuesStart >= query.Length || query[valuesStart] != '(' || !TryFindMatchingParenthesis(query, valuesStart, out var valuesEnd))
            {
                rewritten.Append(query, searchStart, operatorIndex + hasAnyOperator.Length - searchStart);
                searchStart = operatorIndex + hasAnyOperator.Length;
                continue;
            }

            var values = SplitTopLevelCommaSeparatedValues(query[(valuesStart + 1)..valuesEnd]);
            if (values.Count == 0)
            {
                rewritten.Append(query, searchStart, valuesEnd + 1 - searchStart);
                searchStart = valuesEnd + 1;
                continue;
            }

            rewritten.Append(query, searchStart, leftStart - searchStart);
            rewritten.Append('(');
            for (var i = 0; i < values.Count; i++)
            {
                if (i > 0)
                {
                    rewritten.Append(" or ");
                }

                rewritten.Append(leftOperand);
                rewritten.Append(" has ");
                rewritten.Append(values[i]);
            }

            rewritten.Append(')');
            searchStart = valuesEnd + 1;
        }

        rewritten.Append(query, searchStart, query.Length - searchStart);
        return rewritten.ToString();
    }

    private static bool TryFindKeywordOutsideStrings(string text, string keyword, int startIndex, out int keywordIndex)
    {
        var inSingleQuotedString = false;
        var inDoubleQuotedString = false;

        for (var i = startIndex; i < text.Length; i++)
        {
            var current = text[i];

            if (current == '\'' && !inDoubleQuotedString)
            {
                if (inSingleQuotedString && i + 1 < text.Length && text[i + 1] == '\'')
                {
                    i++;
                    continue;
                }

                inSingleQuotedString = !inSingleQuotedString;
                continue;
            }

            if (current == '"' && !inSingleQuotedString)
            {
                if (inDoubleQuotedString && i + 1 < text.Length && text[i + 1] == '"')
                {
                    i++;
                    continue;
                }

                inDoubleQuotedString = !inDoubleQuotedString;
                continue;
            }

            if (!inSingleQuotedString && !inDoubleQuotedString && IsKeywordAt(text, i, keyword))
            {
                keywordIndex = i;
                return true;
            }
        }

        keywordIndex = -1;
        return false;
    }

    private static int FindLeftOperandStart(string text, int operatorIndex)
    {
        var index = operatorIndex - 1;
        while (index >= 0 && char.IsWhiteSpace(text[index]))
        {
            index--;
        }

        var parenDepth = 0;
        for (; index >= 0; index--)
        {
            var current = text[index];
            if (current == ')')
            {
                parenDepth++;
                continue;
            }

            if (current == '(')
            {
                if (parenDepth == 0)
                {
                    return index + 1;
                }

                parenDepth--;
                continue;
            }

            if (parenDepth == 0)
            {
                if (current == '|')
                {
                    return index + 1;
                }

                if (IsLogicalOperatorEndingAt(text, index + 1, "where") || IsLogicalOperatorEndingAt(text, index + 1, "and") || IsLogicalOperatorEndingAt(text, index + 1, "or"))
                {
                    return SkipWhitespace(text, index + 1);
                }
            }
        }

        return 0;
    }

    private static bool IsLogicalOperatorEndingAt(string text, int endIndex, string keyword)
    {
        var startIndex = endIndex - keyword.Length;
        return startIndex >= 0 && IsKeywordAt(text, startIndex, keyword);
    }

    private static int SkipWhitespace(string text, int index)
    {
        while (index < text.Length && char.IsWhiteSpace(text[index]))
        {
            index++;
        }

        return index;
    }

    private static bool TryFindMatchingParenthesis(string text, int openParenIndex, out int closeParenIndex)
    {
        var inSingleQuotedString = false;
        var inDoubleQuotedString = false;
        var depth = 0;

        for (var i = openParenIndex; i < text.Length; i++)
        {
            var current = text[i];
            if (current == '\'' && !inDoubleQuotedString)
            {
                if (inSingleQuotedString && i + 1 < text.Length && text[i + 1] == '\'')
                {
                    i++;
                    continue;
                }

                inSingleQuotedString = !inSingleQuotedString;
                continue;
            }

            if (current == '"' && !inSingleQuotedString)
            {
                if (inDoubleQuotedString && i + 1 < text.Length && text[i + 1] == '"')
                {
                    i++;
                    continue;
                }

                inDoubleQuotedString = !inDoubleQuotedString;
                continue;
            }

            if (inSingleQuotedString || inDoubleQuotedString)
            {
                continue;
            }

            if (current == '(')
            {
                depth++;
            }
            else if (current == ')' && --depth == 0)
            {
                closeParenIndex = i;
                return true;
            }
        }

        closeParenIndex = -1;
        return false;
    }

    private static List<string> SplitTopLevelCommaSeparatedValues(string values)
    {
        var result = new List<string>();
        var inSingleQuotedString = false;
        var inDoubleQuotedString = false;
        var depth = 0;
        var start = 0;

        for (var i = 0; i < values.Length; i++)
        {
            var current = values[i];
            if (current == '\'' && !inDoubleQuotedString)
            {
                if (inSingleQuotedString && i + 1 < values.Length && values[i + 1] == '\'')
                {
                    i++;
                    continue;
                }

                inSingleQuotedString = !inSingleQuotedString;
                continue;
            }

            if (current == '"' && !inSingleQuotedString)
            {
                if (inDoubleQuotedString && i + 1 < values.Length && values[i + 1] == '"')
                {
                    i++;
                    continue;
                }

                inDoubleQuotedString = !inDoubleQuotedString;
                continue;
            }

            if (inSingleQuotedString || inDoubleQuotedString)
            {
                continue;
            }

            if (current == '(')
            {
                depth++;
            }
            else if (current == ')')
            {
                depth--;
            }
            else if (current == ',' && depth == 0)
            {
                AddValue(values, start, i, result);
                start = i + 1;
            }
        }

        AddValue(values, start, values.Length, result);
        return result;
    }

    private static void AddValue(string values, int start, int end, List<string> result)
    {
        var value = values[start..end].Trim();
        if (value.Length > 0)
        {
            result.Add(value);
        }
    }

    private static bool IsKeywordAt(string text, int index, string keyword)
    {
        if (index + keyword.Length > text.Length)
        {
            return false;
        }

        if (index > 0 && IsKqlIdentifierCharacter(text[index - 1]))
        {
            return false;
        }

        if (index + keyword.Length < text.Length && IsKqlIdentifierCharacter(text[index + keyword.Length]))
        {
            return false;
        }

        return string.Compare(text, index, keyword, 0, keyword.Length, StringComparison.OrdinalIgnoreCase) == 0;
    }

    private static bool IsKqlIdentifierCharacter(char value) => char.IsLetterOrDigit(value) || value == '_';

    private static void OnKqlOutput(KqlOutput kqlOutput, ResourceProfile profile, IObserver<ResourceOutputRecord> output, SourceEvent? sourceEvent, QueryFieldLineage lineage, DeclaredFieldNormalizer normalizer)
    {
        try
        {
            var projected = kqlOutput.Output.ToDictionary(k => k.Key, v => (object?)v.Value, StringComparer.Ordinal);
            if (lineage.Supported && sourceEvent is not null)
            {
                var sourceRow = sourceEvent.ToKqlRow();
                // Query-only defaults are not newly collected facts. Remove direct
                // references to declared but absent source fields, including aliases.
                foreach (var name in projected.Keys.ToArray())
                {
                    var original = lineage.SourceFor(name);
                    if (original is not null && normalizer.IsDeclared(original) && !sourceRow.ContainsKey(original))
                        projected.Remove(name);
                }
            }
            var record = ResourceOutputRecord.FromKqlProjection(projected, profile.Id, profile.Version, sourceEvent?.Metadata, sourceEvent);
            if (lineage.Supported && sourceEvent is not null)
            {
                var fields = new Dictionary<string, object?>(record.Event, StringComparer.Ordinal);
                var declarations = sourceEvent.DeclaredFieldTypes is null ? null : new Dictionary<string, string>(StringComparer.Ordinal);
                var losses = sourceEvent.ConversionLosses is null ? null : new Dictionary<string, ForwardConversionLoss>(StringComparer.Ordinal);
                var reasons = sourceEvent.NullReasons is null ? null : new Dictionary<string, ForwardNullReason>(StringComparer.Ordinal);
                foreach (var field in sourceEvent.Fields)
                {
                    foreach (var name in lineage.OutputsFor(field.Key))
                    {
                        if (name.Equals("_metadata", StringComparison.OrdinalIgnoreCase) ||
                            name.Equals("enrichment", StringComparison.OrdinalIgnoreCase))
                            continue;
                        // A direct reference retains the source null, including
                        // declared strings evaluated as empty only inside KQL.
                        if (field.Value is null)
                            fields[name] = null;
                        if (fields.TryGetValue(name, out var value) && Equals(value, field.Value))
                        {
                            if (sourceEvent.DeclaredFieldTypes?.TryGetValue(field.Key, out var type) == true)
                                declarations![name] = type;
                            if (sourceEvent.ConversionLosses?.TryGetValue(field.Key, out var loss) == true)
                                losses![name] = loss;
                        }
                    }
                }
                if (sourceEvent.NullReasons is not null)
                {
                    foreach (var reason in sourceEvent.NullReasons)
                    {
                        foreach (var name in lineage.OutputsFor(reason.Key))
                        {
                            if (name.Equals("_metadata", StringComparison.OrdinalIgnoreCase) ||
                                name.Equals("enrichment", StringComparison.OrdinalIgnoreCase))
                                continue;
                            if (!fields.TryGetValue(name, out var value) || value is null)
                                reasons![name] = reason.Value;
                        }
                    }
                }
                record = record with { Event = fields, DeclaredFieldTypes = declarations, ConversionLosses = losses, NullReasons = reasons };
            }
            output.OnNext(record);
        }
        catch (Exception ex)
        {
            output.OnError(ex);
        }
    }

    private static ResourceOutputRecord RetainQueryFailure(SourceEvent source, ResourceProfile profile, string failure)
    {
        var retained = ResourceOutputRecord.FromSource(source, profile.Id, profile.Version);
        var metadata = new Dictionary<string, object?>(retained.Metadata, StringComparer.OrdinalIgnoreCase) {
            ["queryDisposition"] = "query-failure"
        };
        return retained with { Metadata = metadata, QueryFailure = failure };
    }

    private static ResourceOutputRecord PreserveProductionEvidence(
        IReadOnlyDictionary<string, object?> projected, SourceEvent source,
        ResourceProfile profile, QueryFieldLineage lineage, DeclaredFieldNormalizer normalizer)
    {
        var record = ResourceOutputRecord.FromSource(source, profile.Id, profile.Version);
        var fields = new Dictionary<string, object?>(record.Event, StringComparer.Ordinal);
        var declarations = record.DeclaredFieldTypes is null ? null : new Dictionary<string, string>(record.DeclaredFieldTypes, StringComparer.Ordinal);
        var losses = record.ConversionLosses is null ? null : new Dictionary<string, ForwardConversionLoss>(record.ConversionLosses, StringComparer.Ordinal);
        var reasons = record.NullReasons is null ? null : new Dictionary<string, ForwardNullReason>(record.NullReasons, StringComparer.Ordinal);
        var derived = record.DerivedFieldSources is null ? new Dictionary<string, string?>(StringComparer.Ordinal)
            : new Dictionary<string, string?>(record.DerivedFieldSources, StringComparer.Ordinal);
        var sourceRow = source.ToKqlRow();
        var added = false;
        foreach (var field in projected)
        {
            if (fields.ContainsKey(field.Key) || field.Key.Equals("_metadata", StringComparison.OrdinalIgnoreCase) ||
                field.Key.Equals("enrichment", StringComparison.OrdinalIgnoreCase) || field.Key == "source")
                continue;

            var original = lineage.SourceFor(field.Key);
            if (original is not null && normalizer.IsDeclared(original) && !sourceRow.ContainsKey(original))
                continue;
            if (original is not null && source.Fields.TryGetValue(original, out var value))
            {
                // Use the authoritative carrier rather than a query-only default.
                fields.Add(field.Key, value);
                if (source.DeclaredFieldTypes?.TryGetValue(original, out var type) == true)
                    declarations![field.Key] = type;
                if (source.ConversionLosses?.TryGetValue(original, out var loss) == true)
                    losses![field.Key] = loss;
                if (value is null && source.NullReasons?.TryGetValue(original, out var reason) == true)
                    reasons![field.Key] = reason;
                derived[field.Key] = derived.TryGetValue(original, out var ancestor) ? ancestor : original;
            }
            else
            {
                fields.Add(field.Key, field.Value);
                derived[field.Key] = null;
            }
            added = true;
        }

        // Aliases of explicitly uncollected fields preserve absence evidence,
        // not an invented value or declaration.
        if (source.NullReasons is not null)
            foreach (var reason in source.NullReasons)
                foreach (var alias in lineage.OutputsFor(reason.Key))
                    if (!fields.TryGetValue(alias, out var value) || value is null)
                        reasons![alias] = reason.Value;

        var metadata = new Dictionary<string, object?>(record.Metadata, StringComparer.OrdinalIgnoreCase) {
            [ResourceOutputRecord.QueryResultShapeMetadataKey] = added || record.QueryResultId is not null
                ? ResourceOutputRecord.DerivedProjectedQueryResult : ResourceOutputRecord.SourceShapedQueryResult,
            [ResourceOutputRecord.QueryDerivedFieldsMetadataKey] = derived.Keys.ToArray()
        };
        return record with {
            Metadata = metadata, Event = fields, DeclaredFieldTypes = declarations,
            ConversionLosses = losses, NullReasons = reasons,
            QueryResultId = added ? Guid.NewGuid().ToString("N") : record.QueryResultId,
            DerivedFieldSources = added || record.DerivedFieldSources is not null ? derived : null
        };
    }

    private static SourceEvent NormalizeSource(SourceEvent source, DeclaredFieldNormalizer normalizer)
    {
        // A previously reported loss is evidence about an earlier conversion.
        // Do not reinterpret that field using a different declared type.
        var candidates = source.Fields.Where(pair => source.ConversionLosses?.ContainsKey(pair.Key) != true &&
                source.DeclaredFieldTypes?.ContainsKey(pair.Key) != true)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        var (normalized, losses) = normalizer.Normalize(candidates);
        var fields = new Dictionary<string, object?>(normalized, StringComparer.Ordinal);
        foreach (var field in source.Fields)
            if (source.DeclaredFieldTypes?.ContainsKey(field.Key) == true ||
                source.ConversionLosses?.ContainsKey(field.Key) == true)
                fields.Add(field.Key, field.Value);
        var provenance = source.ConversionLosses is null
            ? new Dictionary<string, ForwardConversionLoss>(StringComparer.Ordinal)
            : new Dictionary<string, ForwardConversionLoss>(source.ConversionLosses, StringComparer.Ordinal);
        foreach (var loss in losses)
        {
            provenance.Add(loss.Key, new ForwardConversionLoss {
                Reason = loss.Value.ToString(),
                DeclaredType = normalizer.GetDeclaredType(loss.Key)
            });
        }
        return source with { Fields = fields, ConversionLosses =
            source.ForwardContext is not null && source.ConversionLosses is null && provenance.Count == 0 ? null : provenance };
    }

    private static bool RegisterScalarFunctions()
    {
        ScalarFunctionFactory.AddFunctions(typeof(AgentScalarFunctions));
        return true;
    }

    private static void TryNotifyKqlRows(Subject<IDictionary<string, object>> kqlRows, Action<Subject<IDictionary<string, object>>> notify)
    {
        try
        {
            notify(kqlRows);
        }
        catch (ObjectDisposedException)
        {
            // Downstream error/completion can synchronously dispose the pipeline before the KQL subject is notified.
        }
    }

    private string CreateTemporaryQueryFile(string profileId, string normalizedQuery)
    {
        var path = Path.Combine(Path.GetTempPath(), $"agent-{profileId}-{Guid.NewGuid():N}.kql");
        File.WriteAllText(path, normalizedQuery);
        lock (_gate)
        {
            _temporaryQueryFiles.Add(path);
        }
        return path;
    }

    private static KqlQueryExecutionException CreateQueryException(
        string profileId,
        KqlQueryFailureStage stage,
        string originalQuery,
        string? normalizedQuery,
        Exception exception) => exception as KqlQueryExecutionException
            ?? new KqlQueryExecutionException(profileId, stage, originalQuery, normalizedQuery, exception);
}
