using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace TayOs.Tests;

[Trait("Category", "Unit")]
public sealed class LoggingConfigurationTests
{
    private const string SqlCommandCategory = "Microsoft.EntityFrameworkCore.Database.Command";
    private const string SqlLevelKey = "Logging:LogLevel:" + SqlCommandCategory;

    [Fact]
    public void ProductionHidesSuccessfulSqlCommandsButKeepsTheirWarningsAndOtherApplicationLogs()
    {
        // Arrange
        using var app = BuildLogging("Production");
        var factory = app.Services.GetRequiredService<ILoggerFactory>();

        // Act
        var sql = factory.CreateLogger(SqlCommandCategory);
        var application = factory.CreateLogger("TayOs.Jobs.JobWorker");

        // Assert
        Assert.False(sql.IsEnabled(LogLevel.Information));
        Assert.True(sql.IsEnabled(LogLevel.Warning));
        Assert.True(sql.IsEnabled(LogLevel.Error));
        Assert.True(application.IsEnabled(LogLevel.Information));
    }

    [Fact]
    public void AnOperatorOverrideBringsSuccessfulSqlCommandsBackInProduction()
    {
        // Arrange
        using var app = BuildLogging("Production", (SqlLevelKey, "Information"));
        var factory = app.Services.GetRequiredService<ILoggerFactory>();

        // Act
        var sql = factory.CreateLogger(SqlCommandCategory);

        // Assert
        Assert.True(sql.IsEnabled(LogLevel.Information));
    }

    [Fact]
    public void DevelopmentStillLogsSuccessfulSqlCommands()
    {
        // Arrange
        using var app = BuildLogging("Development");
        var factory = app.Services.GetRequiredService<ILoggerFactory>();

        // Act
        var sql = factory.CreateLogger(SqlCommandCategory);

        // Assert
        Assert.True(sql.IsEnabled(LogLevel.Information));
    }

    private static WebApplication BuildLogging(string environment, params (string Key, string Value)[] overrides)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = environment,
            ContentRootPath = WebContentRoot()
        });
        foreach (var (key, value) in overrides)
            builder.Configuration[key] = value;
        return builder.Build();
    }

    private static string WebContentRoot()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "taylor-os.slnx")))
            root = root.Parent ?? throw new InvalidOperationException("The Taylor OS source checkout could not be found.");
        return Path.Combine(root.FullName, "src", "os-web");
    }
}
