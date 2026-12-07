using DeltaZulu.Pipeline.Core.Events;
using DeltaZulu.Pipeline.Core.Profiles;

namespace DeltaZulu.Pipeline.Core.Abstractions;

public interface IProfileExecutor : IDisposable
{
    /// <summary>Validate the profile before acquisition or reload. Executors without a query contract may leave this empty.</summary>
    void ValidateProfile(ResourceProfile profile) { }

    IObservable<ResourceOutputRecord> Execute(
        IObservable<SourceEvent> source,
        ResourceProfile profile,
        CancellationToken cancellationToken = default);

    /// <summary>Report actual filter exclusions, never infer them from missing output.
    /// Non-filtering executors need no special implementation.</summary>
    IObservable<ResourceOutputRecord> Execute(
        IObservable<SourceEvent> source, ResourceProfile profile,
        CancellationToken cancellationToken, Action<SourceEvent>? onFiltered) =>
        Execute(source, profile, cancellationToken);
}
