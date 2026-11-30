using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DubUrl.Core.ProviderPacks;

namespace DubUrl.Application;

/// <summary>An installable connector catalog with the approved artifact sources for each connector.</summary>
public sealed partial class ConnectorArtifactCatalog
{
    private static readonly Uri ValidationUri = new("https://catalog-validation.invalid/");
    private readonly IReadOnlyDictionary<string, ArtifactChoices> _choices;

    public ProviderPackCatalog Packs { get; }
    public IReadOnlyList<ConnectorCatalogLocation> CatalogLocations { get; }
    internal IEnumerable<KeyValuePair<string, ArtifactChoices>> Choices => _choices;

    public ConnectorArtifactCatalog(ProviderPackCatalog packs)
        : this(packs, []) { }

    internal ConnectorArtifactCatalog(ProviderPackCatalog packs, IEnumerable<KeyValuePair<string, ArtifactChoices>> choices,
        IReadOnlyList<ConnectorCatalogLocation>? catalogLocations = null)
    {
        ArgumentNullException.ThrowIfNull(packs);
        Packs = packs;
        CatalogLocations = catalogLocations ?? [];
        _choices = choices.ToDictionary(choice => choice.Key, choice => choice.Value, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Adds direct-URL entries while keeping the artifact choices of existing entries.</summary>
    public ConnectorArtifactCatalog WithAdditionalEntries(IEnumerable<ConnectorDefinition> entries)
        => new(new ProviderPackCatalog(Packs.Entries.Concat(entries)) { Diagnostics = Packs.Diagnostics }, _choices, CatalogLocations);

    internal (ConnectorDefinition Entry, string? Source) Select(ConnectorDefinition entry, string? requestedSource)
    {
        if (!_choices.TryGetValue(entry.Provider, out var choices))
        {
            if (requestedSource is not null)
                throw new ConnectorOperationException("connector-artifact-source-unknown",
                    $"The catalog for connector '{entry.Provider}' defines no named artifact sources.");
            return (entry, null);
        }

        var source = requestedSource ?? choices.Default;
        if (source is null)
            throw new ConnectorOperationException("connector-artifact-source-required",
                $"Choose an artifact source for connector '{entry.Provider}' with --artifact-source. Defined sources: {string.Join(", ", choices.Names)}.");
        if (!choices.Names.Contains(source, StringComparer.Ordinal))
        {
            var label = ConnectorCatalogSignature.IsSafeName(source) ? $"'{source}'" : "requested";
            throw new ConnectorOperationException("connector-artifact-source-unknown",
                $"Artifact source {label} is unknown for connector '{entry.Provider}'. Defined sources: {string.Join(", ", choices.Names)}.");
        }

        if (!choices.Locations.TryGetValue(source, out var uri))
        {
            var available = choices.Names.Where(choices.Locations.ContainsKey).ToArray();
            var hint = available.Length switch
            {
                0 => "No artifact sources are available.",
                1 => $"Available source: {available[0]}.",
                _ => $"Available sources: {string.Join(", ", available)}.",
            };
            throw new ConnectorOperationException("connector-artifact-source-unavailable",
                $"Connector '{entry.Provider}' is unavailable from artifact source '{source}'. {hint}");
        }
        return (entry with { DownloadUri = uri }, source);
    }

    internal sealed record ArtifactChoices(string? Default, string[] Names, IReadOnlyDictionary<string, Uri> Locations);

    public static ConnectorArtifactCatalog Read(Stream stream)
    {
        var document = JsonNode.Parse(stream) as JsonObject ?? throw new ConnectorArtifactCatalogException("The connector catalog must be a JSON object.");
        if (!document.ContainsKey("sources") && !document.ContainsKey("defaultSource"))
            return new(ReadResolved(document));

        if (document["sources"] is not JsonObject { Count: > 0 } sources || document["entries"] is not JsonArray entries)
            throw new ConnectorArtifactCatalogException("The connector catalog requires named artifact sources and an entries array.");
        var names = sources.Select(source => source.Key).Order(StringComparer.Ordinal).ToArray();
        if (names.Any(name => !ConnectorCatalogSignature.IsSafeName(name)))
            throw new ConnectorArtifactCatalogException("Artifact source names must be simple identifiers.");
        var defaultSource = GetString(document, "defaultSource");
        if (defaultSource is not null && !sources.ContainsKey(defaultSource))
            throw new ConnectorArtifactCatalogException($"The catalog defaultSource is undefined. Defined sources: {string.Join(", ", names)}.");
        if (defaultSource is null && names.Length == 1)
            defaultSource = names[0];

        var sourceDefinitions = sources.ToDictionary(pair => pair.Key,
            pair => pair.Value as JsonObject ?? throw new ConnectorArtifactCatalogException("An artifact source must be a JSON object."),
            StringComparer.Ordinal);
        foreach (var source in sourceDefinitions.Values)
        {
            if (GetString(source, "type") is not ("https-zip" or "oci"))
                throw new ConnectorArtifactCatalogException("The catalog defines an unsupported artifact source type.");
        }

        var choicesById = new Dictionary<string, ArtifactChoices>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in entries)
        {
            var entry = node as JsonObject ?? throw new ConnectorArtifactCatalogException("The connector catalog has an invalid entry.");
            var id = GetString(entry, "provider");
            var version = GetString(entry, "version");
            if (id is null || version is null || !TemplateValue().IsMatch(id) || !TemplateValue().IsMatch(version))
                throw new ConnectorArtifactCatalogException("A connector has an invalid ID or version for artifact resolution.");

            var preferred = GetString(entry, "source");
            if (preferred is not null && !sources.ContainsKey(preferred))
                throw new ConnectorArtifactCatalogException($"Connector '{id}' selects an unknown artifact source.");
            preferred = defaultSource is null ? null : preferred ?? defaultSource;
            var overrides = entry["locations"] switch
            {
                null => null,
                JsonObject locations => locations,
                _ => throw new ConnectorArtifactCatalogException($"Connector '{id}' has invalid artifact locations."),
            };
            if (overrides is not null && overrides.Any(location => !sources.ContainsKey(location.Key)))
                throw new ConnectorArtifactCatalogException($"Connector '{id}' overrides an unknown artifact source.");

            var locators = new Dictionary<string, Uri>(StringComparer.Ordinal);
            foreach (var (name, source) in sourceDefinitions)
            {
                var type = GetString(source, "type");
                var location = overrides is null ? null : GetString(overrides, name);
                location ??= Expand(source, type == "oci" ? "referenceTemplate" : "pathTemplate", entry, id, version);
                if (location is null)
                    continue;
                if (type == "https-zip")
                    locators.Add(name, ResolveHttps(source, location));
                else
                {
                    var manifest = ResolveOci(source, location);
                    locators.Add(name, new UriBuilder(manifest) { Scheme = "oci", Port = manifest.IsDefaultPort ? -1 : manifest.Port }.Uri);
                }
            }

            if (!choicesById.TryAdd(id, new(preferred, names, locators)))
                throw new ConnectorArtifactCatalogException($"Connector '{id}' occurs more than once.");
            // Core requires an HTTPS URI to validate the remaining distribution metadata. Only a selected,
            // resolved URI is retained in the resulting catalog.
            entry["downloadUri"] = ValidationUri.AbsoluteUri;
        }

        var validated = ReadResolved(document);
        return new(new ProviderPackCatalog(validated.Entries.Select(entry =>
        {
            var choices = choicesById[entry.Provider];
            return entry with
            {
                DownloadUri = choices.Default is not null && choices.Locations.TryGetValue(choices.Default, out var uri) ? uri : null,
            };
        })), choicesById);
    }

    internal static bool IsOci(Uri? uri) => uri is { IsAbsoluteUri: true, Scheme: "oci" };

    internal static Uri AsHttps(Uri uri)
        => new UriBuilder(uri) { Scheme = Uri.UriSchemeHttps, Port = uri.IsDefaultPort ? -1 : uri.Port }.Uri;

    private static ProviderPackCatalog ReadResolved(JsonObject document)
    {
        using var stream = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(document));
        return ProviderPackCatalog.Read(stream);
    }

    private static Uri ResolveHttps(JsonObject source, string path)
    {
        if (!Uri.TryCreate(GetString(source, "baseUrl"), UriKind.Absolute, out var root)
            || !IsCleanHttps(root) || !RelativePath().IsMatch(path)
            || path.Split('/').Any(segment => segment is "." or ".."))
            throw new ConnectorArtifactCatalogException("An HTTPS artifact location requires a clean HTTPS base URL and a relative archive path.");
        return new Uri(new Uri(root.AbsoluteUri.TrimEnd('/') + "/"), path);
    }

    private static Uri ResolveOci(JsonObject source, string reference)
    {
        var repository = GetString(source, "baseRepository")?.TrimEnd('/');
        var delimit = reference.IndexOf('@');
        if (repository is null || delimit <= 0 || !RepositoryPath().IsMatch(reference[..delimit])
            || !OciDigest().IsMatch(reference[(delimit + 1)..])
            || !Uri.TryCreate("https://" + repository, UriKind.Absolute, out var root) || !IsCleanHttps(root)
            || (root.AbsolutePath != "/" && !RepositoryPath().IsMatch(root.AbsolutePath.TrimStart('/')))
            || !repository.Equals(root.Authority + root.AbsolutePath.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
            throw new ConnectorArtifactCatalogException("An OCI artifact location requires a registry, repository and pinned manifest SHA-256 digest.");

        return new Uri(root, "/v2" + root.AbsolutePath.TrimEnd('/') + "/" + reference[..delimit]
            + "/manifests/" + reference[(delimit + 1)..]);
    }

    private static string? Expand(JsonObject source, string key, JsonObject entry, string id, string version)
    {
        if (GetString(source, key) is not { } template)
            return null;
        var missing = false;
        var locator = Placeholder().Replace(template, match =>
        {
            var value = match.Groups[1].Value switch
            {
                "id" => id,
                "version" => version,
                "sha256" => GetDigest(entry, "sha256"),
                "ociManifestSha256" => GetDigest(entry, "ociManifestSha256"),
                _ => throw new ConnectorArtifactCatalogException("The artifact template contains an unknown placeholder."),
            };
            missing |= value is null;
            return value ?? string.Empty;
        });
        return missing ? null : locator;
    }

    private static string? GetDigest(JsonObject entry, string key)
    {
        var value = GetString(entry, key);
        if (value is null)
            return null;
        return value.Length == 64 && value.All(Uri.IsHexDigit) ? value.ToLowerInvariant()
            : throw new ConnectorArtifactCatalogException($"The artifact template requires a valid '{key}' digest.");
    }

    private static string? GetString(JsonObject node, string key)
        => node[key] switch
        {
            null => null,
            JsonValue value when value.TryGetValue<string>(out var result) && !string.IsNullOrWhiteSpace(result) => result,
            _ => throw new ConnectorArtifactCatalogException($"The connector catalog has an invalid '{key}' value."),
        };

    private static bool IsCleanHttps(Uri uri)
        => uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0;

    [GeneratedRegex(@"\{([a-zA-Z0-9]+)\}")]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._+-]*\z")]
    private static partial Regex TemplateValue();

    [GeneratedRegex(@"\A[A-Za-z0-9._~+-]+(?:/[A-Za-z0-9._~+-]+)*\z")]
    private static partial Regex RelativePath();

    [GeneratedRegex(@"\A[a-z0-9]+(?:(?:[._]|__|-+)[a-z0-9]+)*(?:/[a-z0-9]+(?:(?:[._]|__|-+)[a-z0-9]+)*)*\z")]
    private static partial Regex RepositoryPath();

    [GeneratedRegex(@"\Asha256:[0-9a-f]{64}\z")]
    private static partial Regex OciDigest();
}

/// <summary>An artifact source configuration error safe to include in catalog diagnostics.</summary>
public sealed class ConnectorArtifactCatalogException(string message) : IOException(message);
