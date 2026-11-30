using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DubUrl.Core.ProviderPacks;

namespace DubUrl.Application;

/// <summary>Reads an installable connector catalog and resolves its selected artifact sources.</summary>
public static partial class ConnectorArtifactCatalog
{
    public static ProviderPackCatalog Read(Stream stream)
    {
        var document = JsonNode.Parse(stream) as JsonObject ?? throw new ConnectorArtifactCatalogException("The connector catalog must be a JSON object.");
        if (!document.ContainsKey("sources") && !document.ContainsKey("defaultSource"))
            return ReadResolved(document);

        if (document["sources"] is not JsonObject { Count: > 0 } sources
            || document["entries"] is not JsonArray entries
            || GetString(document, "defaultSource") is not { } defaultSource
            || !sources.ContainsKey(defaultSource))
            throw new ConnectorArtifactCatalogException("The connector catalog requires a valid default artifact source.");

        var ociTargets = new Dictionary<string, Uri>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in entries)
        {
            var entry = node as JsonObject ?? throw new ConnectorArtifactCatalogException("The connector catalog has an invalid entry.");
            var id = GetString(entry, "provider");
            var version = GetString(entry, "version");
            if (id is null || version is null || !TemplateValue().IsMatch(id) || !TemplateValue().IsMatch(version))
                throw new ConnectorArtifactCatalogException("A connector has an invalid ID or version for artifact resolution.");

            var sourceId = GetString(entry, "source") ?? defaultSource;
            if (sources[sourceId] is not JsonObject source)
                throw new ConnectorArtifactCatalogException($"Connector '{id}' selects an unknown artifact source.");

            var location = entry["locations"] switch
            {
                null => null,
                JsonObject locations => GetString(locations, sourceId),
                _ => throw new ConnectorArtifactCatalogException($"Connector '{id}' has invalid artifact locations."),
            };

            if (GetString(source, "type") == "https-zip")
            {
                var path = location ?? Expand(source, "pathTemplate", entry, id, version);
                entry["downloadUri"] = ResolveHttps(source, path).AbsoluteUri;
            }
            else if (GetString(source, "type") == "oci")
            {
                var reference = location ?? Expand(source, "referenceTemplate", entry, id, version);
                var manifest = ResolveOci(source, reference);
                // Core validates the HTTPS transport URL along with the archive hash and connector metadata.
                entry["downloadUri"] = manifest.AbsoluteUri;
                if (!ociTargets.TryAdd(id, new UriBuilder(manifest) { Scheme = "oci", Port = manifest.IsDefaultPort ? -1 : manifest.Port }.Uri))
                    throw new ConnectorArtifactCatalogException($"Connector '{id}' occurs more than once.");
            }
            else
                throw new ConnectorArtifactCatalogException($"Connector '{id}' selects an unsupported artifact source type.");
        }

        var validated = ReadResolved(document);
        // Preserve the selected transport through catalog merges and provenance copies of the entries.
        return new ProviderPackCatalog(validated.Entries.Select(entry => ociTargets.TryGetValue(entry.Provider, out var uri)
            ? entry with { DownloadUri = uri }
            : entry));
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

    private static string Expand(JsonObject source, string key, JsonObject entry, string id, string version)
    {
        var template = GetString(source, key)
            ?? throw new ConnectorArtifactCatalogException($"Connector '{id}' needs an explicit artifact location or a source template.");
        return Placeholder().Replace(template, match => match.Groups[1].Value switch
        {
            "id" => id,
            "version" => version,
            "sha256" => GetDigest(entry, "sha256"),
            "ociManifestSha256" => GetDigest(entry, "ociManifestSha256"),
            _ => throw new ConnectorArtifactCatalogException("The artifact template contains an unknown placeholder."),
        });
    }

    private static string GetDigest(JsonObject entry, string key)
    {
        var value = GetString(entry, key);
        return value is { Length: 64 } && value.All(Uri.IsHexDigit) ? value.ToLowerInvariant()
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
