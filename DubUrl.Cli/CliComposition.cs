using DubUrl.Application;
using DubUrl.Core.ProviderPacks;
using DubUrl.Mapping;
using DubUrl.Querying.Dialects;
using DubUrl.Schema.Documents;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DubUrl.Cli;

public static class CliComposition
{
    public static ServiceProvider CreateForCommand(string[] args, ICliConsole? console = null, IConfiguration? configuration = null)
    {
        if (args is ["catalog", "list", ..])
        {
            configuration ??= ReadConfiguration();
            var services = new ServiceCollection().AddSingleton<ICliConsole>(console ?? new SystemCliConsole());
            AddCatalogReader(services, configuration, new ProviderPackStore(configuration["ProviderPacks:StorePath"]));
            return services.BuildServiceProvider();
        }

        return args is ["catalog", ..] or ["connection", "new", ..]
            ? new ServiceCollection().AddSingleton<ICliConsole>(console ?? new SystemCliConsole()).BuildServiceProvider()
            : CreateDefault(console, configuration);
    }

    public static ServiceProvider CreateDefault(
        ICliConsole? console = null,
        IConfiguration? configuration = null,
        IProviderPackService? providerPackService = null,
        IEnumerable<IDubUrlProviderModule>? providerModules = null,
        IHiddenPasswordPrompt? passwordPrompt = null,
        INamedCredentialStore? namedCredentialStore = null,
        ICliOAuthSessionFactory? oauthSessionFactory = null)
    {
        console ??= new SystemCliConsole();
        configuration ??= ReadConfiguration();

        var store = new ProviderPackStore(configuration["ProviderPacks:StorePath"]);
        var optionalSchemes = store.Inspect()
            .Where(pack => pack.Status == ProviderPackStatus.Active)
            .SelectMany(pack => pack.Manifest.Schemes);
        var providerDiagnostics = new List<ProviderPackDiagnostic>();
        var catalogBuilder = new ProviderCatalogBuilder().WithRootPath(string.Empty);
        foreach (var module in providerModules ?? [])
            catalogBuilder.AddModule(module);
        catalogBuilder.AddInstalledPacks(store, providerDiagnostics);
        catalogBuilder.AddApplicationProviders();
        var dialects = catalogBuilder.BuildDialects();
        var schemes = catalogBuilder.Build();
        var capabilities = new CliCapabilities(dialects, [], optionalSchemes) { DiscoverableSchemes = dialects.GetAll().SelectMany(dialect => dialect.Aliases).Where(alias => schemes.TryGetCapability<DubUrl.Discovery.SchemaDiscoveryCapability>(DubUrl.Parsing.SchemeKey.Parse(alias), out _)).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray() };

        var services = new ServiceCollection();
        services.AddSingleton(configuration);
        services.AddSingleton<IHiddenPasswordPrompt>(passwordPrompt ?? new TerminalPasswordPrompt());
        services.AddSingleton<INamedCredentialStore>(namedCredentialStore ?? new CredOsNamedCredentialStore());
        services.AddSingleton(console);
        services.AddSingleton<ICliOAuthSessionFactory>(oauthSessionFactory ?? new NativeCliOAuthSessionFactory());
        services.AddLogging(builder => builder
            .AddConfiguration(configuration.GetSection("Logging"))
            .AddSimpleConsole(options =>
            {
                options.ColorBehavior = Microsoft.Extensions.Logging.Console.LoggerColorBehavior.Disabled;
                options.SingleLine = true;
            }));
        services.AddSingleton<SchemaDocumentReader>();
        services.AddSingleton<SchemaDocumentWriter>();
        services.AddSingleton<ISchemaInspectionService, SchemaInspectionService>();
        services.AddSingleton<ISchemaDocumentValidator, SchemaDocumentValidator>();
        services.AddSingleton<ISchemaDocumentMapper, SchemaDocumentMapper>();
        services.AddSingleton<IDialectRegistry>(dialects);
        services.AddSingleton<ISchemeRegistry>(schemes);
        services.AddSingleton<IReadOnlyList<ProviderPackDiagnostic>>(providerDiagnostics);
        services.AddSingleton<ISchemaDialectResolver>(new SchemaDialectResolver(dialects));
        services.AddSingleton<ISchemaDomainRenderer, SchemaDomainRenderer>();
        services.AddSingleton<ISchemaScriptDeploymentExecutor, SchemaScriptDeploymentExecutor>();
        services.AddSingleton<ISchemaDocumentService, SchemaDocumentService>();
        services.AddSingleton<ISchemaDeploymentService, SchemaDeploymentService>();
        services.AddSingleton<IConnectionCheckService, ConnectionCheckService>();
        services.AddSingleton(capabilities);
        if (providerPackService is not null)
        {
            services.AddSingleton(providerPackService);
        }
        else
        {
            AddCatalogReader(services, configuration, store);
            services.AddSingleton(store);
            services.AddSingleton(serviceProvider => serviceProvider.GetRequiredService<ConnectorArtifactCatalog>().Packs);
            services.AddSingleton<IConnectorService>(serviceProvider =>
                new ConnectorService(store, serviceProvider.GetRequiredService<ConnectorArtifactCatalog>(), serviceProvider.GetRequiredService<HttpClient>(),
                    origin => GetRegistryCredential(configuration, origin)));
            services.AddSingleton<IProviderPackService, ProviderPackService>();
        }
        return services.BuildServiceProvider();
    }

    private static IConfiguration ReadConfiguration()
        => new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: true)
            .AddEnvironmentVariables("DUBURL_")
            .Build();

    private static void AddCatalogReader(IServiceCollection services, IConfiguration configuration, ProviderPackStore store)
    {
        services.AddSingleton(_ => new HttpClient());
        services.AddSingleton<Func<CancellationToken, Task<ConnectorArtifactCatalog>>>(serviceProvider =>
            cancellationToken => CreateTrustedCatalog(configuration, serviceProvider.GetRequiredService<HttpClient>(), store, cancellationToken));
        services.AddSingleton(serviceProvider => serviceProvider.GetRequiredService<Func<CancellationToken, Task<ConnectorArtifactCatalog>>>()
            (CancellationToken.None).GetAwaiter().GetResult());
    }

    internal static System.Net.NetworkCredential? GetRegistryCredential(IConfiguration configuration, Uri origin)
    {
        var registry = configuration.GetSection("ProviderPacks:Registries").GetChildren()
            .FirstOrDefault(section => string.Equals(section["Host"], origin.Authority, StringComparison.OrdinalIgnoreCase));
        if (registry is null)
            return null;
        var userName = registry["UserName"];
        var tokenVariable = registry["TokenEnvironmentVariable"];
        var token = string.IsNullOrEmpty(tokenVariable) ? null : Environment.GetEnvironmentVariable(tokenVariable);
        if (string.IsNullOrEmpty(userName) || string.IsNullOrEmpty(token))
            throw new ConnectorOperationException("connector-oci-authentication", "The configured OCI registry credentials are incomplete.");
        return new System.Net.NetworkCredential(userName, token);
    }

    private static Task<ConnectorArtifactCatalog> CreateTrustedCatalog(IConfiguration configuration, HttpClient httpClient, ProviderPackStore store,
        CancellationToken cancellationToken)
    {
        ConnectorArtifactCatalog? official = null;
        ConnectorCatalogLocation? officialLocation = null;
        if (configuration.GetValue("ProviderPacks:OfficialEnabled", true))
        {
            var location = "unavailable";
            try
            {
                official = CreateProviderPackCatalog(configuration, out location);
                officialLocation = new("official", location, "loaded");
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException
                or System.Text.Json.JsonException or ArgumentException or ConnectorOperationException)
            {
                // An explicitly configured snapshot never falls back to a different catalog.
                var diagnostic = exception is ConnectorArtifactCatalogException artifactError
                    ? new ProviderPackDiagnostic("connector-artifact-source-invalid", artifactError.Message)
                    : new ProviderPackDiagnostic("connector-source-unavailable", "Catalog source 'official' could not be loaded or verified.");
                official = new(new ProviderPackCatalog([]) { Diagnostics = [diagnostic] });
                officialLocation = new("official", location, "unavailable", diagnostic);
            }
        }
        return new TrustedConnectorCatalogs(httpClient, Path.Combine(store.RootPath, "catalog-revisions"))
            .LoadArtifactCatalogAsync(ReadCatalogSources(configuration), official, cancellationToken, officialLocation);
    }

    private static ConnectorArtifactCatalog CreateProviderPackCatalog(IConfiguration configuration, out string location)
    {
        location = "unavailable";
        ConnectorArtifactCatalog? snapshot = null;
        var configuredPath = configuration["ProviderPacks:CatalogPath"];
        if (configuredPath is not null && (configuredPath.Contains("://", StringComparison.Ordinal) || configuredPath.Any(char.IsControl)))
            throw new InvalidDataException("The configured catalog path must be a local file path.");
        var catalogPath = Path.GetFullPath(GetCatalogPath(configuredPath));
        var fileExists = File.Exists(catalogPath);
        var configuredFile = !string.IsNullOrWhiteSpace(configuredPath);
        if (configuredFile || fileExists)
            location = catalogPath;
        if (configuredFile && !fileExists)
            throw new ConnectorOperationException("connector-catalog-missing", "The configured approved connector catalog was not found.");
        if (fileExists)
        {
            using var stream = File.OpenRead(catalogPath);
            snapshot = ConnectorArtifactCatalog.Read(stream);
        }

        var configured = ReadConfiguredEntries(configuration).ToArray();
        if (snapshot is not null)
            return snapshot.WithAdditionalEntries(configured);
        if (configured.Length > 0)
        {
            location = "configuration";
            return new(new ProviderPackCatalog(configured));
        }
        location = "embedded";
        return new(BundledProviderCatalog.Create());
    }

    private static IEnumerable<ConnectorCatalogSource> ReadCatalogSources(IConfiguration configuration)
    {
        foreach (var section in configuration.GetSection("ProviderPacks:Sources").GetChildren())
        {
            // Invalid locations produce a safe per-source failure without echoing configuration values.
            yield return new ConnectorCatalogSource
            {
                Id = section["Id"] ?? string.Empty,
                Uri = Uri.TryCreate(section["Uri"], UriKind.Absolute, out var uri) ? uri : new Uri("invalid", UriKind.Relative),
                TrustMode = section["TrustMode"] ?? "sha256",
                Sha256 = section["Sha256"],
                SignatureUri = section["SignatureUri"] is string signatureUri
                    ? (Uri.TryCreate(signatureUri, UriKind.Absolute, out var parsedSignatureUri) ? parsedSignatureUri : new Uri("invalid", UriKind.Relative))
                    : null,
                TrustedSigningKeys = section.GetSection("TrustedSigningKeys").GetChildren()
                    .Select(key => new ConnectorCatalogSigningKey
                    {
                        KeyId = key["KeyId"] ?? string.Empty,
                        PublicKeyPath = string.IsNullOrWhiteSpace(key["PublicKeyPath"]) ? string.Empty
                            : Path.Combine(AppContext.BaseDirectory, key["PublicKeyPath"]!),
                    }).ToArray(),
                MinimumRevision = long.TryParse(section["MinimumRevision"] ?? "1", System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var minimumRevision) ? minimumRevision : 0,
                Enabled = section.GetValue("Enabled", true),
                BearerTokenEnvironmentVariable = section["BearerTokenEnvironmentVariable"],
            };
        }
    }

    private static IEnumerable<ConnectorDefinition> ReadConfiguredEntries(IConfiguration configuration)
    {
        foreach (var section in configuration.GetSection("ProviderPacks:Catalog").GetChildren())
        {
            var provider = section["Provider"];
            var version = section["Version"];
            var downloadUri = section["DownloadUri"];
            var sha256 = section["Sha256"];
            if (!string.IsNullOrWhiteSpace(provider)
                && !string.IsNullOrWhiteSpace(version)
                && Uri.TryCreate(downloadUri, UriKind.Absolute, out var uri)
                && !string.IsNullOrWhiteSpace(sha256))
                yield return new ConnectorDefinition
                {
                    Provider = provider,
                    Version = version,
                    DownloadUri = uri,
                    Sha256 = sha256,
                    Databases = section.GetSection("Databases").Get<ConnectorDatabase[]>() ?? [],
                    Aliases = section.GetSection("Aliases").Get<string[]>() ?? [],
                    DubUrlApiRange = section["DubUrlApiRange"] ?? string.Empty,
                    TargetFrameworks = section.GetSection("TargetFrameworks").Get<string[]>() ?? [],
                    RuntimeIdentifiers = section.GetSection("RuntimeIdentifiers").Get<string[]>() ?? [],
                    Assembly = section["Assembly"] ?? string.Empty,
                    ImplementationAssemblies = section.GetSection("ImplementationAssemblies").Get<string[]>() ?? [],
                    Driver = section["Driver"] ?? string.Empty,
                    DriverAssembly = section["DriverAssembly"],
                };
        }
    }

    private static string GetCatalogPath(string? configuredPath)
    {
        if (string.IsNullOrWhiteSpace(configuredPath))
            return Path.Combine(AppContext.BaseDirectory, "connector-catalog.json");
        return Path.IsPathRooted(configuredPath)
            ? configuredPath
            : Path.Combine(AppContext.BaseDirectory, configuredPath);
    }
}
