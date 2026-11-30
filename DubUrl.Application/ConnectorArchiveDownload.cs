using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DubUrl.Core.ProviderPacks;

namespace DubUrl.Application;

internal sealed partial class ConnectorArchiveDownload(HttpClient client, Func<Uri, NetworkCredential?>? registryCredentials)
{
    private const string ManifestMediaType = "application/vnd.oci.image.manifest.v1+json";
    private const string ArtifactType = "application/vnd.duburl.connector.v1";
    private const int MaxMetadataBytes = 1024 * 1024;

    public async Task<ArchiveContent> OpenAsync(ConnectorDefinition entry, CancellationToken cancellationToken)
    {
        var uri = entry.DownloadUri
            ?? throw new ConnectorOperationException("download-missing", $"Connector '{entry.Provider}' has no download URL.");
        if (!ConnectorArtifactCatalog.IsOci(uri))
            return new(await client.GetStreamAsync(uri, cancellationToken).ConfigureAwait(false));

        var target = ConnectorArtifactCatalog.AsHttps(uri);
        var origin = new Uri(target.GetLeftPart(UriPartial.Authority));
        const string separator = "/manifests/";
        var split = target.AbsolutePath.LastIndexOf(separator, StringComparison.Ordinal);
        if (split <= "/v2/".Length || !target.AbsolutePath.StartsWith("/v2/", StringComparison.Ordinal))
            throw InvalidManifest();

        var repository = target.AbsolutePath["/v2/".Length..split];
        var expectedDigest = target.AbsolutePath[(split + separator.Length)..];
        var (manifestResponse, authorization) = await GetRegistryAsync(origin, target, repository, ManifestMediaType, null,
            cancellationToken).ConfigureAwait(false);
        using var manifest = manifestResponse;
        var bytes = await ReadMetadataAsync(manifest.Content, cancellationToken).ConfigureAwait(false);
        if (!expectedDigest.Equals("sha256:" + Convert.ToHexString(SHA256.HashData(bytes)), StringComparison.OrdinalIgnoreCase))
            throw new ConnectorOperationException("connector-oci-manifest-integrity", "The OCI manifest did not match its pinned SHA-256 digest.");

        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        if (GetString(root, "mediaType") != ManifestMediaType || GetString(root, "artifactType") != ArtifactType
            || !root.TryGetProperty("layers", out var layers) || layers.ValueKind != JsonValueKind.Array
            || layers.GetArrayLength() != 1 || GetString(layers[0], "mediaType") != "application/zip")
            throw InvalidManifest();

        var digest = GetString(layers[0], "digest");
        if (digest is null || !digest.Equals("sha256:" + entry.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new ConnectorOperationException("pack-integrity", "The OCI ZIP layer does not match the approved archive SHA-256 digest.");

        var blobUri = new Uri(origin, $"/v2/{repository}/blobs/{digest.ToLowerInvariant()}");
        var (blob, _) = await GetRegistryAsync(origin, blobUri, repository, null, authorization, cancellationToken).ConfigureAwait(false);
        try
        {
            return new(await blob.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), blob);
        }
        catch
        {
            blob.Dispose();
            throw;
        }
    }

    private async Task<(HttpResponseMessage Response, AuthenticationHeaderValue? Authorization)> GetRegistryAsync(
        Uri origin, Uri target, string repository, string? accept, AuthenticationHeaderValue? authorization, CancellationToken cancellationToken)
    {
        var response = await GetAsync(target, accept, authorization, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            using (response)
            {
                var challenges = response.Headers.WwwAuthenticate;
                var credential = registryCredentials?.Invoke(origin);
                var bearer = challenges.FirstOrDefault(challenge => challenge.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase));
                if (bearer is not null)
                    authorization = await GetRegistryTokenAsync(origin, repository, bearer, credential, cancellationToken).ConfigureAwait(false);
                else if (credential is not null && challenges.Any(challenge => challenge.Scheme.Equals("Basic", StringComparison.OrdinalIgnoreCase)))
                    authorization = Basic(credential);
                else
                    response.EnsureSuccessStatusCode();
            }
            response = await GetAsync(target, accept, authorization, cancellationToken).ConfigureAwait(false);
        }
        try
        {
            response.EnsureSuccessStatusCode();
            return (response, authorization);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private async Task<AuthenticationHeaderValue> GetRegistryTokenAsync(Uri origin, string repository, AuthenticationHeaderValue challenge,
        NetworkCredential? credential, CancellationToken cancellationToken)
    {
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in ChallengeParameter().Matches(challenge.Parameter ?? string.Empty))
            if (!parameters.TryAdd(match.Groups[1].Value, match.Groups[2].Value))
                throw new ConnectorOperationException("connector-oci-authentication", "The OCI registry returned an ambiguous authentication challenge.");
        if (!parameters.TryGetValue("realm", out var realm)
            || !Uri.TryCreate(realm, UriKind.Absolute, out var tokenUri)
            || tokenUri.Scheme != Uri.UriSchemeHttps || tokenUri.UserInfo.Length != 0
            || tokenUri.Fragment.Length != 0 || tokenUri.Query.Length != 0)
            throw new ConnectorOperationException("connector-oci-authentication", "The OCI registry returned an invalid authentication challenge.");
        if (credential is not null && Uri.Compare(origin, tokenUri, UriComponents.SchemeAndServer, UriFormat.SafeUnescaped,
                StringComparison.OrdinalIgnoreCase) != 0)
            throw new ConnectorOperationException("connector-oci-authentication", "The OCI registry must serve its credential exchange on the registry origin.");

        var query = "scope=" + Uri.EscapeDataString($"repository:{repository}:pull");
        if (parameters.TryGetValue("service", out var service))
            query += "&service=" + Uri.EscapeDataString(service);
        tokenUri = new UriBuilder(tokenUri) { Query = query }.Uri;

        using var response = await GetAsync(tokenUri, "application/json", credential is null ? null : Basic(credential),
            cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await ReadMetadataAsync(response.Content, cancellationToken).ConfigureAwait(false));
        var token = GetString(json.RootElement, "token") ?? GetString(json.RootElement, "access_token");
        if (string.IsNullOrWhiteSpace(token) || token.Any(char.IsWhiteSpace))
            throw new ConnectorOperationException("connector-oci-authentication", "The OCI registry did not return a usable pull token.");
        return new AuthenticationHeaderValue("Bearer", token);
    }

    private async Task<HttpResponseMessage> GetAsync(Uri uri, string? accept, AuthenticationHeaderValue? authorization,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (accept is not null)
            request.Headers.Accept.ParseAdd(accept);
        request.Headers.Authorization = authorization;
        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<byte[]> ReadMetadataAsync(HttpContent content, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int count;
        while ((count = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) != 0)
        {
            if (buffer.Length + count > MaxMetadataBytes)
                throw new ConnectorOperationException("connector-oci-metadata", "The OCI registry returned oversized metadata.");
            buffer.Write(chunk, 0, count);
        }
        return buffer.ToArray();
    }

    private static AuthenticationHeaderValue Basic(NetworkCredential credential)
        => new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{credential.UserName}:{credential.Password}")));

    private static string? GetString(JsonElement node, string name)
        => node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static ConnectorOperationException InvalidManifest()
        => new("connector-oci-manifest-invalid", "The OCI connector manifest must contain one DubUrl ZIP layer.");

    [GeneratedRegex("(?:^|,)\\s*([a-zA-Z]+)=\"([^\"\\r\\n]*)\"")]
    private static partial Regex ChallengeParameter();
}

internal sealed class ArchiveContent(Stream stream, HttpResponseMessage? response = null) : IAsyncDisposable
{
    public Stream Stream => stream;

    public async ValueTask DisposeAsync()
    {
        try { await stream.DisposeAsync().ConfigureAwait(false); }
        finally { response?.Dispose(); }
    }
}
