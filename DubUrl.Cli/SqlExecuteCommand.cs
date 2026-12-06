using System.CommandLine;
using DubUrl.Application;
using DubUrl.Authentication;
using Microsoft.Extensions.DependencyInjection;

namespace DubUrl.Cli;

internal static class SqlExecuteCommand
{
    public static Command Create(IServiceProvider services)
    {
        var group = new Command("sql", "Work with SQL files.");
        var execute = new Command("execute", "Execute a local SQL file against a database.");
        var file = new Argument<string>("file") { Description = "Path to the SQL file." };
        execute.Arguments.Add(file);
        var selection = new CliConnectionSelection(execute);
        var authentication = new CliAuthentication();
        authentication.AddTo(execute);
        execute.SetAction(async (result, cancellationToken) =>
        {
            using var authenticationLifetime = authentication;
            var console = services.GetRequiredService<ICliConsole>();
            try
            {
                var url = selection.Resolve(services, result);
                var sql = await ReadSqlAsync(result.GetValue(file)!, cancellationToken).ConfigureAwait(false);
                var target = authentication.Configure(services, result, url);
                await services.GetRequiredService<ISchemaScriptDeploymentExecutor>()
                    .ExecuteAsync(target, sql, cancellationToken).ConfigureAwait(false);
                return CliExitCodes.Success;
            }
            catch (Exception error) when (error is CliInputException or CliOAuthInputException)
            {
                console.Error.WriteLine($"sql execute: {error.Message}");
                return CliExitCodes.InvalidInput;
            }
            catch (ConnectionAuthenticationException error)
            {
                console.Error.WriteLine($"sql execute: {error.Code}: {error.Message}");
                return CliAuthentication.ExitCode(error);
            }
            catch (OperationCanceledException)
            {
                console.Error.WriteLine("Operation cancelled.");
                return CliExitCodes.Cancelled;
            }
            catch (Exception)
            {
                console.Error.WriteLine("sql execute: SQL execution failed. Check the connection, provider configuration, and SQL file.");
                return CliExitCodes.DeploymentFailed;
            }
        });
        group.Subcommands.Add(execute);
        return group;
    }

    private static async Task<string> ReadSqlAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            return await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new CliInputException("Could not read the SQL file. Check its path and permissions.");
        }
    }
}
