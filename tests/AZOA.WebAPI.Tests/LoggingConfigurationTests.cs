using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace AZOA.WebAPI.Tests;

public class LoggingConfigurationTests
{
    private static string FindRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "AZOA.WebAPI.csproj")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException($"Could not locate AZOA.WebAPI.csproj walking up from '{AppContext.BaseDirectory}'.");
    }

    private static IConfigurationRoot LoadConfig(string fileName)
    {
        var path = Path.Combine(FindRepositoryRoot(), fileName);
        return new ConfigurationBuilder()
            .AddJsonFile(path, optional: false, reloadOnChange: false)
            .Build();
    }

    [Fact]
    public void BaseAppsettings_SuppressesNoisySurrealDbAndHttpClientInfoLogs_AndPreservesScopes()
    {
        var config = LoadConfig("appsettings.json");

        Enum.Parse<LogLevel>(config["Logging:LogLevel:Default"]!).Should().Be(LogLevel.Information);

        foreach (var category in new[]
        {
            "Microsoft.AspNetCore",
            "SurrealDB",
            "SurrealDB.Method",
            "SurrealDB.Query",
            "System.Net.Http.HttpClient",
        })
        {
            var rawLevel = config[$"Logging:LogLevel:{category}"];
            rawLevel.Should().NotBeNullOrWhiteSpace($"category '{category}' should be configured in appsettings.json");
            var level = Enum.Parse<LogLevel>(rawLevel!);
            ((int)level).Should().BeGreaterThanOrEqualTo((int)LogLevel.Warning);
        }

        config.GetValue<bool>("Logging:Console:IncludeScopes").Should().BeTrue();
    }

    [Fact]
    public void ProductionAppsettings_PreservesCriticalSeverityPolicyAndScopes()
    {
        var config = LoadConfig("appsettings.Production.json");

        Enum.Parse<LogLevel>(config["Logging:LogLevel:Default"]!).Should().Be(LogLevel.Critical);
        Enum.Parse<LogLevel>(config["Logging:LogLevel:Microsoft.AspNetCore"]!).Should().Be(LogLevel.Critical);
        config.GetValue<bool>("Logging:Console:IncludeScopes").Should().BeTrue();
    }
}
