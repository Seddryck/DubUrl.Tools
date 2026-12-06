using System.Data.Common;
using DuckDB.NET.Data;
using DubUrl.Mapping;
using DubUrl.Provider.DuckDb.Mapping;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;

namespace DubUrl.Cli.Testing;

[NonParallelizable]
public class SqlExecuteCommandTests
{
    private const string Provider = "DuckDB.NET.Data";
    private DirectoryInfo directory = null!;
    private DbProviderFactory? previousFactory;
    private string DatabasePath => Path.Combine(directory.FullName, "sensor.duckdb");
    private string ScriptPath => Path.Combine(directory.FullName, "sensor points.sql");
    private string DatabaseUrl => "duckdb:///" + DatabasePath.Replace('\\', '/');

    [SetUp]
    public void SetUp()
    {
        directory = Directory.CreateTempSubdirectory("duburl-sql-");
        DbProviderFactories.TryGetFactory(Provider, out previousFactory);
        DbProviderFactories.RegisterFactory(Provider, DuckDBClientFactory.Instance);
    }

    [TearDown]
    public void TearDown()
    {
        if (previousFactory is null)
            DbProviderFactories.UnregisterFactory(Provider);
        else
            DbProviderFactories.RegisterFactory(Provider, previousFactory);
        directory.Delete(recursive: true);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ExecutesFileAndQueriesViewAfterReopeningDatabase(bool useEnvironment)
    {
        await File.WriteAllTextAsync(ScriptPath, """
            CREATE TABLE readings(temperature INT);
            INSERT INTO readings VALUES (42);
            CREATE OR REPLACE VIEW sensor_points AS
                SELECT 'temperature; indoor' AS metric, temperature AS value FROM readings;
            """);
        var console = new TestConsole();
        await using var services = CreateServices(console, DatabaseUrl);
        var variable = $"DUBURL_SQL_TEST_{Guid.NewGuid():N}";
        string[] selector = useEnvironment ? ["--connection-env", variable] : ["--connection", "demo"];
        if (useEnvironment)
            Environment.SetEnvironmentVariable(variable, DatabaseUrl);

        try
        {
            var exit = await CliHost.InvokeAsync(["sql", "execute", ScriptPath, .. selector], services);
            Assert.That(exit, Is.Zero, console.Error.ToString());
        }
        finally
        {
            if (useEnvironment)
                Environment.SetEnvironmentVariable(variable, null);
        }

        Assert.That(File.Exists(DatabasePath), Is.True);
        await using var connection = new DuckDBConnection(new DuckDBConnectionStringBuilder { DataSource = DatabasePath }.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM sensor_points WHERE metric = 'temperature; indoor'";
        Assert.That(await command.ExecuteScalarAsync(), Is.EqualTo(42));
    }

    [Test]
    public async Task MissingFileFailsBeforeCreatingDatabase()
    {
        var console = new TestConsole();
        await using var services = CreateServices(console, DatabaseUrl);
        var exit = await CliHost.InvokeAsync(["sql", "execute", ScriptPath, "--connection", "demo"], services);
        AssertFailure(exit, CliExitCodes.InvalidInput, console, "Could not read the SQL file");
        Assert.That(File.Exists(DatabasePath), Is.False);
    }

    [TestCase(new string[] { }, "Specify exactly one")]
    [TestCase(new[] { "--connection", "demo", "--connection-env", "DUBURL_UNUSED" }, "Specify exactly one")]
    [TestCase(new[] { "--connection", "missing" }, "named connection was not found")]
    public async Task InvalidSelectorFailsBeforeCreatingDatabase(string[] selector, string diagnostic)
    {
        await File.WriteAllTextAsync(ScriptPath, "CREATE TABLE readings(temperature INT)");
        var console = new TestConsole();
        await using var services = CreateServices(console, DatabaseUrl);
        var exit = await CliHost.InvokeAsync(["sql", "execute", ScriptPath, .. selector], services);
        AssertFailure(exit, CliExitCodes.InvalidInput, console, diagnostic);
        Assert.That(File.Exists(DatabasePath), Is.False);
    }

    [TestCase("missing-provider:///demo", "SELECT 1")]
    [TestCase(null, "NOT VALID SQL")]
    public async Task ConnectionAndExecutionFailuresWriteToStandardError(string? url, string sql)
    {
        await File.WriteAllTextAsync(ScriptPath, sql);
        var console = new TestConsole();
        await using var services = CreateServices(console, url ?? DatabaseUrl);
        var exit = await CliHost.InvokeAsync(["sql", "execute", ScriptPath, "--connection", "demo"], services);
        AssertFailure(exit, CliExitCodes.DeploymentFailed, console, "SQL execution failed");
    }

    private static void AssertFailure(int exit, int expected, TestConsole console, string diagnostic)
    {
        Assert.Multiple(() =>
        {
            Assert.That(exit, Is.EqualTo(expected));
            Assert.That(console.Error.ToString(), Does.Contain(diagnostic));
            Assert.That(console.Out.ToString(), Is.Empty);
        });
    }

    private static Microsoft.Extensions.DependencyInjection.ServiceProvider CreateServices(TestConsole console, string url)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:demo"] = url,
        }).Build();
        return CliComposition.CreateDefault(console, configuration,
            providerModules: [new AttributeProviderModule(typeof(DuckdbMapper).Assembly)]);
    }

    private sealed class TestConsole : ICliConsole
    {
        public TextReader In => TextReader.Null;
        public TextWriter Out { get; } = new StringWriter();
        public TextWriter Error { get; } = new StringWriter();
        public bool IsInteractive => false;
        public bool IsInputRedirected => true;
    }
}
