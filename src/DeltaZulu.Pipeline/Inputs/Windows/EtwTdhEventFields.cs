using DeltaZulu.Pipeline.Inputs.Etw;

namespace DeltaZulu.Pipeline.Inputs.Windows;

internal static class EtwTdhEventFields
{
    public static bool TryMaterialize(
        IDictionary<string, object> fields,
        out IReadOnlyDictionary<string, object?> materialized,
        Action<Exception>? onDropped = null)
    {
        try
        {
            materialized = Materialize(fields);
            return true;
        }
        catch (Exception ex) when (IsUnmaterializableTdhEvent(ex))
        {
            onDropped?.Invoke(ex);
            materialized = new Dictionary<string, object?>(0, StringComparer.OrdinalIgnoreCase);
            return false;
        }
    }

    private static IReadOnlyDictionary<string, object?> Materialize(IDictionary<string, object> fields)
    {
        // Tx's lazy dictionary materializes on Keys access. Do not rely on
        // Count or fold case-distinct source fields before normalization.
        _ = fields.Keys;
        return EtwSourceContractNormalizer.NormalizeTdh(fields.Select(static pair =>
            new KeyValuePair<string, object?>(pair.Key, pair.Value)));
    }

    private static bool IsUnmaterializableTdhEvent(Exception exception) =>
        exception is FormatException || IsTdhProviderNotFound(exception);

    private static bool IsTdhProviderNotFound(Exception exception)
    {
        const int ErrorNotFound = 1168;
        return exception.Message.Contains($"TDH status {ErrorNotFound}", StringComparison.OrdinalIgnoreCase);
    }
}
