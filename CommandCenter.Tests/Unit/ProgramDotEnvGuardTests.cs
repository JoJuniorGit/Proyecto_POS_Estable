using System;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// S4 (#13): the Development .env bootstrap in Program.cs must skip DotNetEnv loading entirely
/// when a connection string is already defined in the process environment
/// (ConnectionStrings__DefaultConnection or TEST_POSTGRES_CONNECTION), so an E2E host's injected
/// connection cannot be overridden by a stray .env found walking up from the base directory.
/// </summary>
[Collection(EnvironmentStateCollection.Name)]
public class ProgramDotEnvGuardTests
{
    private const string DefaultConnectionVariable = "ConnectionStrings__DefaultConnection";
    private const string TestPostgresVariable = "TEST_POSTGRES_CONNECTION";

    [Fact]
    public void ShouldSkipDotEnvLoad_WhenNeitherConnectionVariableIsSet_ReturnsFalse()
    {
        WithEnvironment(null, null, () =>
            Assert.False(Program.ShouldSkipDotEnvLoad()));
    }

    [Fact]
    public void ShouldSkipDotEnvLoad_WhenDefaultConnectionIsSet_ReturnsTrue()
    {
        WithEnvironment("Host=localhost;Database=pos", null, () =>
            Assert.True(Program.ShouldSkipDotEnvLoad()));
    }

    [Fact]
    public void ShouldSkipDotEnvLoad_WhenTestPostgresConnectionIsSet_ReturnsTrue()
    {
        WithEnvironment(null, "Host=localhost;Database=pos_test", () =>
            Assert.True(Program.ShouldSkipDotEnvLoad()));
    }

    [Fact]
    public void ShouldSkipDotEnvLoad_WhenVariablesAreEmpty_ReturnsFalse()
    {
        WithEnvironment("", "", () =>
            Assert.False(Program.ShouldSkipDotEnvLoad()));
    }

    private static void WithEnvironment(string? defaultConnection, string? testPostgres, Action assertion)
    {
        var originalDefaultConnection = Environment.GetEnvironmentVariable(DefaultConnectionVariable);
        var originalTestPostgres = Environment.GetEnvironmentVariable(TestPostgresVariable);
        try
        {
            Environment.SetEnvironmentVariable(DefaultConnectionVariable, defaultConnection);
            Environment.SetEnvironmentVariable(TestPostgresVariable, testPostgres);
            assertion();
        }
        finally
        {
            Environment.SetEnvironmentVariable(DefaultConnectionVariable, originalDefaultConnection);
            Environment.SetEnvironmentVariable(TestPostgresVariable, originalTestPostgres);
        }
    }
}
