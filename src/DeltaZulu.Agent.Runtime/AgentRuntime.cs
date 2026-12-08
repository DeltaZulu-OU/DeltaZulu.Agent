using System.Runtime.ExceptionServices;
using System.Reactive.Linq;
using DeltaZulu.Pipeline.Core.Profiles;
using DeltaZulu.Pipeline.Core;
using DeltaZulu.Pipeline.Core.Abstractions;
using DeltaZulu.Pipeline.Core.Events;
using DeltaZulu.Pipeline.Enrichment.Events;

namespace DeltaZulu.Agent.Runtime;

public sealed class AgentRuntime
{
    internal TimeSpan OutputDrainTimeout { get; init; } = TimeSpan.FromSeconds(30);

    private readonly IReadOnlyList<ProfileBinding> _bindings;
    private readonly IOutputWriter _sink;
    private readonly AgentObservationAccumulator? _observations;
    private readonly Action<string>? _warn;

    public AgentRuntime(
        IReadOnlyList<ProfileBinding> bindings,
        IOutputWriter sink,
        AgentObservationAccumulator? observations = null,
        Action<string>? warn = null)
    {
        _bindings = bindings;
        _sink = sink;
        _observations = observations;
        _warn = warn;
    }

    public AgentRuntimeResult Run(CancellationToken cancellationToken = default)
    {
        var warnings = new List<string>();
        AgentRuntimeResult result;

        if (_bindings.Count == 1)
        {
            result = RunSingle(_bindings[0], warnings, cancellationToken);
        }
        else
        {
            result = RunMultiple(warnings, cancellationToken);
        }

        return warnings.Count > 0
            ? result with { Warnings = warnings }
            : result;
    }

    private AgentRuntimeResult RunSingle(ProfileBinding binding, List<string> warnings, CancellationToken cancellationToken)
    {
        using var completed = new ManualResetEventSlim(false);
        using var writer = new CompletionTrackingWriter(_sink, completed);
        using var reloadableExecutor = CreateReloadableExecutor(binding);
        var pipeline = new ResourcePipeline(
            binding.Input,
            source => ExecuteBinding(binding, reloadableExecutor, source, cancellationToken),
            writer,
            _observations,
            ResourceOutputEnricher.EnrichAfterFilter) { ObserveSourceReads = false };

        try
        {
            binding.Executor.ValidateProfile(binding.ProfileReloads?.Current ?? binding.Profile);
            using var subscription = pipeline.Start(cancellationToken);
            completed.Wait(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return writer.TerminalSinkError is { } sinkError
                ? new AgentRuntimeResult(false, sinkError)
                : HandleSingleBindingFailure(binding, warnings, ex);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (writer.TerminalSinkError is { } terminalError)
        {
            return new AgentRuntimeResult(false, terminalError);
        }

        if (writer.Error is not null)
        {
            return HandleSingleBindingFailure(binding, warnings, writer.Error);
        }

        return new AgentRuntimeResult(true);
    }

    private static HotSwappableProfileExecutor? CreateReloadableExecutor(ProfileBinding binding) =>
        binding.ProfileReloads is null
            ? null
            : new HotSwappableProfileExecutor(binding.Executor, binding.ProfileReloads);

    private IObservable<ResourceOutputRecord> ExecuteBinding(
        ProfileBinding binding,
        HotSwappableProfileExecutor? reloadableExecutor,
        IObservable<SourceEvent> source,
        CancellationToken cancellationToken) =>
        reloadableExecutor is null
            ? ExecuteProfile(binding.Executor, source, binding.Profile, cancellationToken, _observations)
            : reloadableExecutor.Execute(source, cancellationToken, _observations);

    internal static IObservable<ResourceOutputRecord> ExecuteProfile(
        IProfileExecutor executor, IObservable<SourceEvent> source, ResourceProfile profile,
        CancellationToken cancellationToken, AgentObservationAccumulator? observations)
    {
        if (observations is null)
            return executor.Execute(source, profile, cancellationToken);

        // Capture the active profile identity at subscription construction,
        // not at output completion or from potentially relayed metadata.
        var profileId = profile.Id;
        return executor.Execute(source.Select(item => observations.ObserveRead(item, profileId)),
                profile, cancellationToken, item => observations.RecordFiltered(item, profileId))
            .Select(record => record with { ObservationProfileId = profileId });
    }

    private AgentRuntimeResult HandleSingleBindingFailure(ProfileBinding binding, List<string> warnings, Exception exception)
    {
        var message = $"profile '{binding.Profile.Id}' failed: {exception.Message}";
        if (!binding.Profile.Mandatory)
        {
            message += " (skipped because mandatory is false)";
            _warn?.Invoke(message);
            warnings.Add(message);
            return new AgentRuntimeResult(true);
        }

        return new AgentRuntimeResult(false, exception);
    }

    private AgentRuntimeResult RunMultiple(List<string> warnings, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var mux = new ChannelOutputMultiplexer(_sink) { DrainTimeout = OutputDrainTimeout };
        var fatal = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = _bindings.Select(binding => Task.Run(() => {
            try
            {
                stop.Token.ThrowIfCancellationRequested();
                RunBindingSafely(binding, warnings, mux, stop.Token);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                // A caller or sibling failure requested termination.
            }
            catch (Exception ex)
            {
                fatal.TrySetResult(ex);
            }
        })).ToArray();
        var all = Task.WhenAll(tasks);

        try
        {
            // An idle source need not emit again for a fatal binding or
            // shared output error to terminate the other bindings.
            Task.WhenAny(all, fatal.Task, mux.Failure).WaitAsync(cancellationToken).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Finish joining the bindings before propagating caller cancellation.
        }
        finally
        {
            if (!all.IsCompleted)
            {
                // Request cancellation before closing admission; execute
                // cancellation callbacks asynchronously so blocked channel
                // writers can be released without a circular wait.
                var cancelling = stop.CancelAsync();
                mux.OnCompleted();
                try
                {
                    cancelling.GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    fatal.TrySetResult(ex);
                }
            }

            // Do not cancel the join: subscriptions must finish disposal
            // before the runtime relinquishes their resources.
            all.GetAwaiter().GetResult();
            if (!mux.TryComplete())
            {
                // A drain deadline is a failure observation, not a transfer
                // of ownership of the still-running output reader.
                try
                {
                    _warn?.Invoke($"Channel drain did not complete within {OutputDrainTimeout.TotalSeconds}s; waiting for the active output reader to terminate.");
                }
                finally
                {
                    mux.WaitForTermination();
                }
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        // A shared output error takes precedence over induced admission errors.
        var error = mux.Error ?? (fatal.Task.IsCompletedSuccessfully ? fatal.Task.Result : null);
        return new AgentRuntimeResult(error is null, error);
    }

    private void RunBindingSafely(ProfileBinding binding, List<string> warnings, IOutputWriter sink, CancellationToken cancellationToken)
    {
        try
        {
            RunBinding(binding, sink, cancellationToken);
        }
        catch (Exception ex) when (!binding.Profile.Mandatory && !cancellationToken.IsCancellationRequested)
        {
            var message = $"profile '{binding.Profile.Id}' failed: {ex.Message} (skipped because mandatory is false)";
            _warn?.Invoke(message);
            lock (warnings)
            {
                warnings.Add(message);
            }
        }
    }

    private void RunBinding(ProfileBinding binding, IOutputWriter sink, CancellationToken cancellationToken)
    {
        using var completed = new ManualResetEventSlim(false);
        using var writer = new CompletionTrackingWriter(sink, completed, completeInner: false);
        using var reloadableExecutor = CreateReloadableExecutor(binding);
        var pipeline = new ResourcePipeline(
            binding.Input,
            source => ExecuteBinding(binding, reloadableExecutor, source, cancellationToken),
            writer,
            _observations,
            ResourceOutputEnricher.EnrichAfterFilter) { ObserveSourceReads = false };

        binding.Executor.ValidateProfile(binding.ProfileReloads?.Current ?? binding.Profile);
        using var subscription = pipeline.Start(cancellationToken);
        completed.Wait(cancellationToken);

        if (writer.Error is not null)
        {
            ExceptionDispatchInfo.Capture(writer.Error).Throw();
        }
    }
}