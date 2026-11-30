using DubUrl.Cli;
using DubUrl.Application;
using DubUrl.Core.ProviderPacks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;

namespace DubUrl.Cli.Testing;

public class ConnectorCommandTests
{
    private static IEnumerable<TestCaseData> NamedCatalogCases()
    {
        foreach (var mode in new[] { "sha256", "unsigned", "signed" })
            foreach (var official in new[] { "healthy", "disabled", "missing" })
                foreach (var json in new[] { true, false })
                    yield return new TestCaseData(json, official, mode);
    }

    [TestCaseSource(nameof(NamedCatalogCases))]
    public async Task List_NamedSources_ReportsSourceAndSafeFailuresInTextAndJson(bool jsonOutput, string officialState, string trustMode)
    {
        var path = Path.GetTempFileName();
        var entry = new ConnectorDefinition
        {
            Provider = "enterprise-pack", Version = "1.0.0", Aliases = ["corp"],
            DownloadUri = new Uri("https://private.test/archive?token=secret"), Sha256 = new string('0', 64),
            DubUrlApiRange = "*", Assembly = "fixture.dll", Driver = "Fixture", ImplementationAssemblies = ["fixture.dll"],
            Databases = [new("Fixture", ["corp"])], TargetFrameworks = ["net10.0"], RuntimeIdentifiers = [],
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new ProviderPackCatalogDocument(2, [entry]), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await File.WriteAllBytesAsync(path, bytes);
        using var key = System.Security.Cryptography.RSA.Create(2048);
        await File.WriteAllTextAsync(path + ".public.pem", key.ExportSubjectPublicKeyInfoPem());
        await File.WriteAllBytesAsync(path + ".sig", ConnectorCatalogSignature.Sign(bytes, key, "enterprise", "key-1", 1, DateTimeOffset.UtcNow.AddHours(1)));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ProviderPacks:StorePath"] = path + ".store",
            ["ProviderPacks:OfficialEnabled"] = officialState == "disabled" ? "false" : "true",
            ["ProviderPacks:CatalogPath"] = officialState == "missing" ? path + ".missing" : null,
            ["ProviderPacks:Sources:0:Id"] = "enterprise",
            ["ProviderPacks:Sources:0:Uri"] = new Uri(path).AbsoluteUri,
            ["ProviderPacks:Sources:0:TrustMode"] = trustMode,
            ["ProviderPacks:Sources:0:Sha256"] = trustMode == "sha256" ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)) : null,
            ["ProviderPacks:Sources:0:SignatureUri"] = trustMode == "signed" ? new Uri(path + ".sig").AbsoluteUri : null,
            ["ProviderPacks:Sources:0:TrustedSigningKeys:0:KeyId"] = trustMode == "signed" ? "key-1" : null,
            ["ProviderPacks:Sources:0:TrustedSigningKeys:0:PublicKeyPath"] = trustMode == "signed" ? path + ".public.pem" : null,
            ["ProviderPacks:Sources:0:MinimumRevision"] = "1",
            ["ProviderPacks:Sources:1:Id"] = "unavailable",
            ["ProviderPacks:Sources:1:Uri"] = "https://user:password@private.test/catalog?token=secret",
            ["ProviderPacks:Sources:1:Sha256"] = new string('0', 64),
        }.Where(pair => pair.Value is not null)).Build();
        var console = new TestConsole();
        try
        {
            await using var services = CliComposition.CreateDefault(console, configuration);
            Assert.That(await CliHost.InvokeAsync(jsonOutput ? ["connector", "list", "--json"] : ["connector", "list"], services), Is.Zero);
            var output = console.StandardOutput + console.StandardError;
            Assert.Multiple(() =>
            {
                Assert.That(output, Does.Contain("enterprise-pack").And.Contain("enterprise").And.Contain("unavailable"));
                Assert.That(output, Does.Not.Contain("private.test").And.Not.Contain("secret").And.Not.Contain("password"));
                if (officialState == "healthy") Assert.That(output, Does.Contain("postgresql-npgsql").And.Contain("official"));
                else Assert.That(output, Does.Not.Contain("postgresql-npgsql"));
            });
            if (jsonOutput)
            {
                using var document = JsonDocument.Parse(console.StandardOutput);
                var connector = document.RootElement.GetProperty("connectors").EnumerateArray().Single(item => item.GetProperty("id").GetString() == "enterprise-pack");
                Assert.That(connector.GetProperty("catalogSource").GetString(), Is.EqualTo("enterprise"));
                Assert.That(connector.GetProperty("catalogProvenance").GetProperty("trustMode").GetString(), Is.EqualTo(trustMode));
            }
        }
        finally
        {
            File.Delete(path);
            File.Delete(path + ".sig");
            File.Delete(path + ".public.pem");
            if (Directory.Exists(path + ".store")) Directory.Delete(path + ".store", true);
        }
    }

    [Test]
    public async Task Mirror_PinnedSelection_WritesValidatedCatalogAndImmutableArchive()
    {
        var root = Path.Combine(TestContext.CurrentContext.WorkDirectory, "mirror-cli-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var bytes = new byte[] { 1, 2, 3 };
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        var entry = new ConnectorDefinition
        {
            Provider = "fixture", Version = "1.0.0", DownloadUri = new Uri("https://upstream.test/fixture.zip"), Sha256 = hash,
            DubUrlApiRange = "[0.0.0,2.0.0)", Assembly = "fixture.dll", Driver = "Fixture", ImplementationAssemblies = ["fixture.dll"],
            Databases = [new("Fixture", ["fixture"])], TargetFrameworks = ["net10.0"], RuntimeIdentifiers = [],
        };
        var catalogPath = Path.Combine(root, "approved.json");
        await File.WriteAllTextAsync(catalogPath, JsonSerializer.Serialize(new ProviderPackCatalogDocument(2, [entry]), new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var console = new TestConsole();
        using var http = new HttpClient(new MirrorArchiveHandler(bytes));
        await using var services = new ServiceCollection().AddSingleton<ICliConsole>(console).AddSingleton(http).BuildServiceProvider();
        try
        {
            var output = Path.Combine(root, "snapshot");
            var exit = await CliHost.InvokeAsync(["connector", "mirror", catalogPath, output, "https://internal.test/packs/", "fixture@1.0.0"], services);
            Assert.That(exit, Is.Zero, console.StandardError);
            using var stream = File.OpenRead(Path.Combine(output, "connector-catalog.json"));
            var mirrored = ProviderPackCatalog.Read(stream).Entries.Single();
            Assert.Multiple(() =>
            {
                Assert.That(mirrored.DownloadUri, Is.EqualTo(new Uri("https://internal.test/packs/" + hash.ToLowerInvariant() + ".zip")));
                Assert.That(File.ReadAllBytes(Path.Combine(output, hash.ToLowerInvariant() + ".zip")), Is.EqualTo(bytes));
            });
        }
        finally { Directory.Delete(root, true); }
    }

    private sealed class MirrorArchiveHandler(byte[] bytes) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
    }

    [Test]
    public async Task List_NoCatalogConfiguration_UsesApplicationBundledCatalog()
    {
        var store = Path.Combine(TestContext.CurrentContext.WorkDirectory, "bundled-catalog-" + Guid.NewGuid().ToString("N"));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ProviderPacks:StorePath"] = store,
        }).Build();
        var console = new TestConsole();
        await using var services = CliComposition.CreateDefault(console, configuration);
        Assert.That(await CliHost.InvokeAsync(["connector", "list", "--json"], services), Is.Zero);
        using var json = JsonDocument.Parse(console.StandardOutput);
        Assert.That(json.RootElement.GetProperty("connectors").EnumerateArray()
            .Select(entry => entry.GetProperty("id").GetString()), Does.Contain("postgresql-npgsql"));
        Assert.That(Directory.Exists(store), Is.False);
    }

    [Test]
    public async Task List_ExplicitMissingCatalog_ReportsSourceFailureWithoutBundledFallback()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ProviderPacks:StorePath"] = root,
            ["ProviderPacks:CatalogPath"] = root + ".json",
        }).Build();
        var console = new TestConsole();
        await using var services = CliComposition.CreateDefault(console, configuration);
        Assert.That(await CliHost.InvokeAsync(["connector", "list", "--json"], services), Is.Zero);
        using var document = JsonDocument.Parse(console.StandardOutput);
        Assert.Multiple(() =>
        {
            Assert.That(document.RootElement.GetProperty("connectors").GetArrayLength(), Is.Zero);
            Assert.That(document.RootElement.GetProperty("diagnostics")[0].GetProperty("code").GetString(), Is.EqualTo("connector-source-unavailable"));
        });
    }

    [Test]
    public async Task Install_LocalArchive_ForwardsExplicitOfflineRequest()
    {
        var service = new StubProviderPackService();
        await using var services = CliComposition.CreateDefault(new TestConsole(), providerPackService: service);
        var exit = await CliHost.InvokeAsync(["connector", "install", "pg", "--archive", "approved.zip", "--json"], services);
        Assert.Multiple(() =>
        {
            Assert.That(exit, Is.Zero);
            Assert.That(service.Installed, Is.EqualTo("pg"));
            Assert.That(service.ArchivePath, Is.EqualTo("approved.zip"));
        });
    }

    [Test]
    public async Task List_FreshStore_LoadsVersionedOfficialCatalogWithoutInstallingConnector()
    {
        var root = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"connector-catalog-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var catalogPath = Path.Combine(root, "connector-catalog.json");
            var storePath = Path.Combine(root, "store");
            await File.WriteAllTextAsync(catalogPath, """
                {
                  "schemaVersion": 2,
                  "entries": [{
                    "provider": "postgresql-npgsql",
                    "version": "1.2.3",
                    "downloadUri": "https://example.test/postgresql-npgsql.zip",
                    "sha256": "0000000000000000000000000000000000000000000000000000000000000000",
                    "assembly": "PostgreSql.dll", "databases": [{"name": "Fixture", "schemes": ["pg", "pgx", "pgsql", "postgres", "postgresql"]}], "driver": "Fixture", "implementationAssemblies": ["PostgreSql.dll"], "driverAssembly": "PostgreSql.dll",
                    "aliases": ["postgresql", "postgres", "pg", "npgsql"],

                    "dubUrlApiRange": "[1.0.0,2.0.0)",
                    "targetFrameworks": ["net8.0", "net9.0", "net10.0"],
                    "runtimeIdentifiers": []
                  }]
                }
                """);
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ProviderPacks:CatalogPath"] = catalogPath,
                ["ProviderPacks:StorePath"] = storePath,
            }).Build();
            var console = new TestConsole();
            await using var services = CliComposition.CreateDefault(console, configuration);

            var exitCode = await CliHost.InvokeAsync(["connector", "list", "--json"], services);

            using var json = JsonDocument.Parse(console.StandardOutput);
            var connector = json.RootElement.GetProperty("connectors")[0];
            Assert.Multiple(() =>
            {
                Assert.That(exitCode, Is.Zero);
                Assert.That(connector.GetProperty("id").GetString(), Is.EqualTo("postgresql-npgsql"));
                Assert.That(connector.GetProperty("listed").GetBoolean(), Is.True);
                Assert.That(connector.GetProperty("installed").GetBoolean(), Is.False);
                Assert.That(connector.GetProperty("active").GetBoolean(), Is.False);
                Assert.That(connector.GetProperty("unhealthy").GetBoolean(), Is.False);
                Assert.That(Directory.Exists(storePath), Is.False);
            });
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task List_Json_ReportsStableConnectorStateFields()
    {
        var console = new TestConsole();
        var service = new StubProviderPackService
        {
            Packs =
            [
                new("postgresql-npgsql", "1.2.3", "user-store", "active", true, true, true, false, ["postgresql", "pg"], ["postgresql"], []),
            ],
        };
        await using var services = CliComposition.CreateDefault(console, providerPackService: service);

        var exitCode = await CliHost.InvokeAsync(["connector", "list", "--json"], services);

        using var json = JsonDocument.Parse(console.StandardOutput);
        var installed = json.RootElement.GetProperty("connectors")[0];
        Assert.Multiple(() =>
        {
            Assert.That(exitCode, Is.EqualTo(CliExitCodes.Success));
            Assert.That(json.RootElement.GetProperty("command").GetString(), Is.EqualTo("connector list"));
            Assert.That(installed.GetProperty("id").GetString(), Is.EqualTo("postgresql-npgsql"));
            Assert.That(installed.GetProperty("aliases")[0].GetString(), Is.EqualTo("postgresql"));
            Assert.That(installed.GetProperty("version").GetString(), Is.EqualTo("1.2.3"));
            Assert.That(installed.GetProperty("source").GetString(), Is.EqualTo("user-store"));
            Assert.That(installed.GetProperty("state").GetString(), Is.EqualTo("active"));
            Assert.That(installed.GetProperty("listed").GetBoolean(), Is.True);
            Assert.That(installed.GetProperty("installed").GetBoolean(), Is.True);
            Assert.That(installed.GetProperty("active").GetBoolean(), Is.True);
            Assert.That(installed.GetProperty("unhealthy").GetBoolean(), Is.False);
        });
    }

    [Test]
    public async Task Install_Alias_ReportsCanonicalConnectorAndNewProcessActivation()
    {
        var console = new TestConsole();
        var service = new StubProviderPackService();
        await using var services = CliComposition.CreateDefault(console, providerPackService: service);

        var exitCode = await CliHost.InvokeAsync(["connector", "install", "postgresql", "--json"], services);

        using var json = JsonDocument.Parse(console.StandardOutput);
        Assert.Multiple(() =>
        {
            Assert.That(exitCode, Is.EqualTo(CliExitCodes.Success));
            Assert.That(service.Installed, Is.EqualTo("postgresql"));
            Assert.That(json.RootElement.GetProperty("connector").GetProperty("id").GetString(), Is.EqualTo("postgresql-npgsql"));
            Assert.That(json.RootElement.GetProperty("activationAppliesTo").GetString(), Is.EqualTo("new-processes"));
        });
    }

    [Test]
    public async Task Uninstall_MissingConnector_ReturnsDeterministicExitCode()
    {
        var console = new TestConsole();
        var service = new StubProviderPackService { FailUninstall = true };
        await using var services = CliComposition.CreateDefault(console, providerPackService: service);

        var exitCode = await CliHost.InvokeAsync(["connector", "uninstall", "secret-connector"], services);

        Assert.Multiple(() =>
        {
            Assert.That(exitCode, Is.EqualTo(CliExitCodes.ProviderNotFound));
            Assert.That(console.StandardOutput, Is.Empty);
            Assert.That(console.StandardError, Does.Contain("connector-not-installed"));
        });
    }

    [TestCase("install", "unknown", "connector-not-curated", CliExitCodes.ProviderNotFound)]
    [TestCase("install", "pg", "connector-download-failed", CliExitCodes.ProviderOperationFailed)]
    [TestCase("uninstall", "pg", "connector-not-installed", CliExitCodes.ProviderNotFound)]
    public async Task SharedServiceFailure_ReportsDiagnosticAndExitCode(string command, string requested, string code, int expectedExit)
    {
        var root = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"connector-errors-{Guid.NewGuid():N}");
        using var http = new HttpClient(new UnavailableHandler());
        var catalog = new ProviderPackCatalog([new()
        {
            Provider = "postgresql-npgsql", Version = "1.0.0", DownloadUri = new Uri("https://example.test/pack.zip"),
            Sha256 = new string('0', 64), Aliases = ["pg"], Databases = [new("Fixture", ["pg"])],
            DubUrlApiRange = "[1.0.0,2.0.0)", TargetFrameworks = ["net8.0"], RuntimeIdentifiers = [],
            Assembly = "PostgreSql.dll", Driver = "Fixture",
            ImplementationAssemblies = ["PostgreSql.dll"], DriverAssembly = "PostgreSql.dll",
        }]);
        var application = new ConnectorService(new ProviderPackStore(root), catalog, http);
        var console = new TestConsole();
        await using var services = CliComposition.CreateDefault(console, providerPackService: new ProviderPackService(application));
        var exit = await CliHost.InvokeAsync(["connector", command, requested], services);
        Assert.Multiple(() =>
        {
            Assert.That(exit, Is.EqualTo(expectedExit));
            Assert.That(console.StandardError, Does.Contain(code));
            Assert.That(console.StandardError, Does.Not.Contain("password"));
            Assert.That(console.StandardOutput, Is.Empty);
            Assert.That(Directory.Exists(root), Is.False);
        });
    }

    [TestCase("default-release", "releases", null, true, null, "release.example")]
    [TestCase("explicit-oci", "releases", "oci", true, null, "registry.example")]
    [TestCase("explicit-zip-only", "oci", "releases", false, null, "release.example")]
    [TestCase("single-source", null, null, false, null, "release.example")]
    [TestCase("no-default", null, null, true, "connector-artifact-source-required", "oci, releases")]
    [TestCase("explicit-without-default", null, "releases", true, null, "release.example")]
    [TestCase("unknown", "releases", "unknown", true, "connector-artifact-source-unknown", "oci, releases")]
    [TestCase("oci-zip-only-explicit", "releases", "oci", false, "connector-artifact-source-unavailable", "Available source: releases.")]
    [TestCase("oci-zip-only-default", "oci", null, false, "connector-artifact-source-unavailable", "Available source: releases.")]
    [TestCase("oci-download-failure", "releases", "oci", true, "connector-download-failed", "Artifact source: oci.")]
    [TestCase("offline", null, null, true, null, null)]
    [TestCase("offline-conflict", "releases", "oci", true, "connector-artifact-source-conflict", "--archive")]
    public async Task Install_ArtifactSource_SelectsOnlyOneBackendAndReportsActionableErrors(
        string scenario, string? defaultSource, string? requested, bool hasOci, string? errorCode, string? expected)
    {
        var root = Path.Combine(Path.GetTempPath(), "duburl-artifact-selection-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var fixture = CreateArtifactCatalog(defaultSource, hasOci, scenario == "single-source");
            var catalogPath = Path.Combine(root, "connector-catalog.json");
            var archivePath = Path.Combine(root, "connector.zip");
            await File.WriteAllBytesAsync(catalogPath, fixture.Catalog);
            await File.WriteAllBytesAsync(archivePath, fixture.Archive);
            foreach (var jsonOutput in new[] { false, true })
            {
                using var handler = new ArtifactHandler(fixture, scenario == "oci-download-failure");
                using var http = new HttpClient(handler);
                var loader = new TrustedConnectorCatalogs(http, Path.Combine(root, "revisions"));
                var catalog = await loader.LoadArtifactCatalogAsync([
                    new() { Id = "company", Uri = new Uri(catalogPath), TrustMode = "unsigned" },
                ]);
                var store = new ProviderPackStore(Path.Combine(root, jsonOutput ? "json" : "text"));
                var service = new ProviderPackService(new ConnectorService(store, catalog, http));
                var console = new TestConsole();
                await using var services = CliComposition.CreateDefault(console, providerPackService: service);
                var args = new List<string> { "connector", "install", "sqlserver" };
                if (requested is not null) args.AddRange(["--artifact-source", requested]);
                if (scenario is "offline" or "offline-conflict") args.AddRange(["--archive", archivePath]);
                if (jsonOutput) args.Add("--json");

                var exit = await CliHost.InvokeAsync(args.ToArray(), services);

                if (errorCode is null)
                {
                    Assert.That(exit, Is.Zero, console.StandardOutput + console.StandardError);
                    Assert.That(store.Inspect().Single().Status, Is.EqualTo(ProviderPackStatus.Active));
                    Assert.That(handler.Hosts, Is.EqualTo(expected switch
                    {
                        null => Array.Empty<string>(),
                        "registry.example" => new[] { expected, expected },
                        _ => new[] { expected },
                    }));
                    continue;
                }

                Assert.That(exit, Is.EqualTo(CliExitCodes.ProviderOperationFailed));
                if (jsonOutput)
                {
                    using var document = JsonDocument.Parse(console.StandardOutput);
                    Assert.That(document.RootElement.GetProperty("success").GetBoolean(), Is.False);
                    var error = document.RootElement.GetProperty("error");
                    Assert.That(error.GetProperty("code").GetString(), Is.EqualTo(errorCode));
                    Assert.That(error.GetProperty("message").GetString(), Does.Contain(expected));
                }
                else
                    Assert.That(console.StandardError, Does.Contain(errorCode).And.Contain(expected));
                Assert.That(store.Inspect(), Is.Empty);
                Assert.That(handler.Hosts, Is.EqualTo(scenario == "oci-download-failure"
                    ? new[] { "registry.example" } : Array.Empty<string>()));
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Install_ArtifactSource_UndefinedDefaultRejectsCatalogEvenWithExplicitSource(bool jsonOutput)
    {
        var catalogPath = Path.GetTempFileName();
        var storePath = catalogPath + ".store";
        try
        {
            var fixture = CreateArtifactCatalog("undefined", hasOci: true, singleSource: false);
            await File.WriteAllBytesAsync(catalogPath, fixture.Catalog);
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ProviderPacks:CatalogPath"] = catalogPath,
                ["ProviderPacks:StorePath"] = storePath,
            }).Build();
            var console = new TestConsole();
            await using var services = CliComposition.CreateDefault(console, configuration);
            var args = new List<string> { "connector", "install", "sqlserver", "--artifact-source", "releases" };
            if (jsonOutput) args.Add("--json");
            Assert.That(await CliHost.InvokeAsync(args.ToArray(), services), Is.Not.Zero);
            if (jsonOutput)
            {
                using var document = JsonDocument.Parse(console.StandardOutput);
                var diagnostic = document.RootElement.GetProperty("diagnostics").EnumerateArray().Single();
                Assert.That(diagnostic.GetProperty("code").GetString(), Is.EqualTo("connector-artifact-source-invalid"));
                Assert.That(diagnostic.GetProperty("message").GetString(), Does.Contain("defaultSource is undefined"));
            }
            else
                Assert.That(console.StandardError, Does.Contain("defaultSource is undefined").And.Contain("oci, releases"));
            Assert.That(Directory.Exists(storePath), Is.False);
        }
        finally { File.Delete(catalogPath); }
    }

    private static ArtifactFixture CreateArtifactCatalog(string? defaultSource, bool hasOci, bool singleSource)
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var pack = new ConnectorDefinition
        {
            Provider = "sqlserver-sqlclient", Version = "1.0.0", Aliases = ["sqlserver"],
            DubUrlApiRange = "[0.0.0,999.0.0)", Assembly = "fixture.dll", Driver = "Fixture", DriverAssembly = "fixture.dll",
            ImplementationAssemblies = ["fixture.dll"], Databases = [new("SQL Server", ["mssql"])],
            TargetFrameworks = ["net8.0", "net9.0", "net10.0"], RuntimeIdentifiers = [],
        };
        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var definition = zip.CreateEntry(ConnectorDefinition.FileName).Open())
                JsonSerializer.Serialize(definition, pack, options);
            using var assembly = zip.CreateEntry("fixture.dll").Open();
            assembly.WriteByte(1);
        }
        var archive = bytes.ToArray();
        var archiveHash = Convert.ToHexString(SHA256.HashData(archive)).ToLowerInvariant();
        var manifest = JsonSerializer.SerializeToUtf8Bytes(new
        {
            mediaType = "application/vnd.oci.image.manifest.v1+json",
            artifactType = "application/vnd.duburl.connector.v1",
            layers = new[] { new { mediaType = "application/zip", digest = "sha256:" + archiveHash } },
        });
        var digest = Convert.ToHexString(SHA256.HashData(manifest)).ToLowerInvariant();
        var entry = JsonSerializer.SerializeToNode(pack with { Sha256 = archiveHash }, options)!.AsObject();
        if (hasOci)
            entry["ociManifestSha256"] = digest;
        var sources = JsonNode.Parse("""
            {
              "releases": { "type": "https-zip", "baseUrl": "https://release.example/", "pathTemplate": "{id}-{version}.zip" },
              "oci": { "type": "oci", "baseRepository": "registry.example/connectors", "referenceTemplate": "{id}@sha256:{ociManifestSha256}" }
            }
            """)!.AsObject();
        if (singleSource)
            sources.Remove("oci");
        var document = new JsonObject { ["schemaVersion"] = 2, ["sources"] = sources, ["entries"] = new JsonArray(entry) };
        if (defaultSource is not null)
            document["defaultSource"] = defaultSource;
        return new(JsonSerializer.SerializeToUtf8Bytes(document), manifest, archive);
    }

    private sealed record ArtifactFixture(byte[] Catalog, byte[] Manifest, byte[] Archive);

    private sealed class ArtifactHandler(ArtifactFixture fixture, bool unavailable) : HttpMessageHandler
    {
        public List<string> Hosts { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Hosts.Add(request.RequestUri!.Host);
            return Task.FromResult(unavailable
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(request.RequestUri.AbsolutePath.Contains("/manifests/", StringComparison.Ordinal)
                        ? fixture.Manifest : fixture.Archive),
                });
        }
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public async Task Update_All_ReportsSummaryAndForwardsSource(bool preview, bool jsonOutput)
    {
        var console = new TestConsole();
        var service = new StubProviderPackService
        {
            UpdateResults = [
                new("alpha", "1.0.0", "2.0.0", "releases", preview ? "planned" : "updated"),
                new("beta", "1.0.0", null, null, "skipped", "connector-not-curated", "Catalog entry missing."),
                new("gamma", "1.0.0", "2.0.0", "releases", "failed", "connector-download-failed", "Download failed."),
            ],
        };
        await using var services = CliComposition.CreateDefault(console, providerPackService: service);
        var args = new List<string> { "connector", "update", "--all", "--artifact-source", "releases" };
        if (preview) args.Add("--dry-run");
        if (jsonOutput) args.Add("--json");
        Assert.That(await CliHost.InvokeAsync(args.ToArray(), services), Is.EqualTo(CliExitCodes.ProviderOperationFailed));
        Assert.That(service.UpdateRequest, Is.EqualTo((preview, "releases")));
        if (jsonOutput)
        {
            using var document = JsonDocument.Parse(console.StandardOutput);
            var summary = document.RootElement.GetProperty("summary");
            Assert.That(summary.GetProperty("updated").GetInt32(), Is.EqualTo(preview ? 0 : 1));
            Assert.That(summary.GetProperty("planned").GetInt32(), Is.EqualTo(preview ? 1 : 0));
            Assert.That(summary.GetProperty("skipped").GetInt32(), Is.EqualTo(1));
            Assert.That(summary.GetProperty("failed").GetInt32(), Is.EqualTo(1));
            Assert.That(document.RootElement.GetProperty("connectors")[0].GetProperty("artifactSource").GetString(), Is.EqualTo("releases"));
        }
        else
            Assert.That(console.StandardOutput, Does.Contain("alpha\t1.0.0\t2.0.0\treleases")
                .And.Contain(preview ? "planned: 1" : "Updated: 1").And.Contain("skipped: 1, failed: 1."));
    }

    [Test]
    public async Task Update_All_WhenNothingIsInstalledSucceeds()
    {
        var console = new TestConsole();
        await using var services = CliComposition.CreateDefault(console, providerPackService: new StubProviderPackService());
        Assert.That(await CliHost.InvokeAsync(["connector", "update", "--all", "--json"], services), Is.Zero);
        using var document = JsonDocument.Parse(console.StandardOutput);
        Assert.That(document.RootElement.GetProperty("connectors").GetArrayLength(), Is.Zero);
    }

    private sealed class UnavailableHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw new HttpRequestException("https://user:password@example.test/");
    }

    private sealed class StubProviderPackService : IProviderPackService
    {
        public IReadOnlyList<CliProviderPack> Packs { get; init; } = [];
        public string? Installed { get; private set; }
        public bool FailUninstall { get; init; }

        public IReadOnlyList<CliProviderPack> List() => Packs;

        public Task<CliProviderPack> InstallAsync(string connector, CancellationToken cancellationToken)
        {
            Installed = connector;
            return Task.FromResult(new CliProviderPack(
                "postgresql-npgsql", "1.0.0", "user-store", "active", true, true, true, false, ["postgresql", "pg"], ["postgresql"], []));
        }

        public string? ArchivePath { get; private set; }
        public Task<CliProviderPack> InstallOfflineAsync(string connector, string archivePath, CancellationToken cancellationToken)
        {
            ArchivePath = archivePath;
            return InstallAsync(connector, cancellationToken);
        }

        public IReadOnlyList<ConnectorUpdateResult> UpdateResults { get; init; } = [];
        public (bool Preview, string? Source)? UpdateRequest { get; private set; }
        public Task<IReadOnlyList<ConnectorUpdateResult>> UpdateAllAsync(bool dryRun, string? artifactSource, CancellationToken cancellationToken)
        {
            UpdateRequest = (dryRun, artifactSource);
            return Task.FromResult(UpdateResults);
        }

        public string Uninstall(string connector)
        {
            if (FailUninstall)
                throw new ProviderPackCommandException(
                    "connector-not-installed",
                    $"Connector '{connector}' is not installed.",
                    CliExitCodes.ProviderNotFound);
            return connector;
        }
    }

    private sealed class TestConsole : ICliConsole
    {
        private readonly StringWriter _output = new();
        private readonly StringWriter _error = new();

        public TextReader In { get; } = new StringReader(string.Empty);
        public TextWriter Out => _output;
        public TextWriter Error => _error;
        public bool IsInputRedirected => true;
        public bool IsInteractive => false;
        public string StandardOutput => _output.ToString();
        public string StandardError => _error.ToString();
    }
}
