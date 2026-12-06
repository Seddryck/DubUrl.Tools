using System.CommandLine;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DubUrl.Cli;

internal sealed class CliConnectionSelection(Command command)
{
    private readonly Option<string?> connection = AddOption(command, "--connection", "Named connection from configuration.");
    private readonly Option<string?> environment = AddOption(command, "--connection-env", "Name of an environment variable containing the connection URL.");

    public string Resolve(IServiceProvider services, ParseResult result)
    {
        var name = result.GetValue(connection);
        var variable = result.GetValue(environment);
        if (string.IsNullOrWhiteSpace(name) == string.IsNullOrWhiteSpace(variable))
            throw new CliInputException("Specify exactly one of --connection or --connection-env.");
        return Resolve(services, name, variable);
    }

    internal static string Resolve(IServiceProvider services, string? name, string? variable)
    {
        if (!string.IsNullOrWhiteSpace(variable))
        {
            var value = Environment.GetEnvironmentVariable(variable);
            return !string.IsNullOrWhiteSpace(value)
                ? value
                : throw new CliInputException("The selected connection environment variable is unset or empty.");
        }

        var configuration = services.GetRequiredService<IConfiguration>();
        return configuration[$"ConnectionStrings:{name}"] is { Length: > 0 } configuredValue
            ? configuredValue
            : throw new CliInputException("The selected named connection was not found in configuration.");
    }

    private static Option<string?> AddOption(Command command, string name, string description)
    {
        var option = new Option<string?>(name) { Description = description };
        command.Options.Add(option);
        return option;
    }
}

internal sealed class CliInputException(string message) : Exception(message);
