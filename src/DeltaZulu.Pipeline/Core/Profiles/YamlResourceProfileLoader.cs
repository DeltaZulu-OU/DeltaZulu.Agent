using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace DeltaZulu.Pipeline.Core.Profiles;

public sealed class YamlResourceProfileLoader
{
    private readonly IDeserializer _deserializer;
    private readonly ResourceProfileValidator _validator = new();

    public YamlResourceProfileLoader()
    {
        _deserializer = new DeserializerBuilder()
            .WithNamingConvention(CamelCaseNamingConvention.Instance)
            .IgnoreUnmatchedProperties()
            .Build();
    }

    public ProfileLoadResult LoadDirectory(string path, string searchPattern = "*.yaml")
    {
        var profiles = new List<ResourceProfile>();
        var errors = new List<string>();
        var warnings = new List<string>();

        foreach (var file in Directory.EnumerateFiles(path, searchPattern, SearchOption.AllDirectories))
        {
            try
            {
                var profile = DeserializeFile(file);
                var validationErrors = _validator.Validate(profile);
                if (validationErrors.Count > 0)
                {
                    AddProfileLoadIssue(profile, file, string.Join("; ", validationErrors), errors, warnings);
                    continue;
                }

                profiles.Add(profile);
            }
            catch (Exception ex)
            {
                errors.Add($"{file}: {ex.Message}");
            }
        }

        var duplicateIds = profiles
            .GroupBy(x => x.Id, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToList();

        foreach (var duplicate in duplicateIds)
        {
            errors.Add($"Duplicate profile id: {duplicate}");
        }

        return new ProfileLoadResult(profiles, errors, warnings);
    }

    public ResourceProfile LoadFile(string path)
    {
        var profile = DeserializeFile(path);
        _validator.ThrowIfInvalid(profile, path);
        return profile;
    }

    internal static void ApplyProfileDefaults(ResourceProfile profile)
    {
        if (string.IsNullOrWhiteSpace(profile.Input.Table))
        {
            profile.Input.Table = DefaultInputTable(profile.Resource.Family);
        }

        if (string.IsNullOrWhiteSpace(profile.Input.Schema))
        {
            profile.Input.Schema = DefaultInputSchema(profile.Resource.Family);
        }
    }

    private static readonly IReadOnlyDictionary<string, string> NativeSchemas =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
            ["auditd"] = "LinuxAuditd.AssembledEvent",
            ["etw"] = "WindowsEtw.Native",
            ["eventlog"] = "WindowsEventLog.Native",
            ["syslog"] = "LinuxSyslog.Native"
        };

    internal static string DefaultInputSchema(string family) =>
        NativeSchemas.TryGetValue(family, out var schema) ? schema : string.Empty;

    internal static bool IsKnownNativeSchema(string schema) =>
        NativeSchemas.Values.Contains(schema, StringComparer.OrdinalIgnoreCase);

    internal static string DefaultInputTable(string family) => family.ToLowerInvariant() switch {
        "auditd" or "eventlog" or "syslog" => "EventLog",
        "etw" => "Etw",
        _ => string.Empty
    };

    private static void AddProfileLoadIssue(
        ResourceProfile profile,
        string file,
        string message,
        List<string> errors,
        List<string> warnings)
    {
        var issue = $"{file}: Invalid resource profile '{file}' ({profile.Id}): {message}";
        if (profile.Mandatory)
        {
            errors.Add(issue);
            return;
        }

        warnings.Add(issue);
    }

    private ResourceProfile DeserializeFile(string path)
    {
        using var reader = File.OpenText(path);
        var profile = _deserializer.Deserialize<ResourceProfile>(reader)
            ?? throw new InvalidDataException($"Profile file '{path}' did not contain a resource profile.");
        ApplyProfileDefaults(profile);
        return profile;
    }
}
