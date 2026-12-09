using System;
using Backend.API.Startup;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Lote 18: the seed-password policy must follow IHostEnvironment. Reading the raw
/// ASPNETCORE_ENVIRONMENT variable could disagree with the host (e.g. tests or hosted scenarios).
/// The collection serializes process-wide environment variable mutation.
/// </summary>
[Collection(EnvironmentStateCollection.Name)]
public class DatabaseInitializerEnvironmentTests
{
    [Fact]
    public void RequiresProductionSeedPassword_UsesHostEnvironment_NotAspNetCoreEnvironmentVariable()
    {
        string? original = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT");
        try
        {
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", Environments.Development);
            Assert.True(DatabaseInitializer.RequiresProductionSeedPassword(
                new StubHostEnvironment(Environments.Production)));

            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", Environments.Production);
            Assert.False(DatabaseInitializer.RequiresProductionSeedPassword(
                new StubHostEnvironment(Environments.Development)));
        }
        finally
        {
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", original);
        }
    }

    private sealed class StubHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "CommandCenter.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
