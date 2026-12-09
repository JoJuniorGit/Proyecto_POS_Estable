using Xunit;

namespace CommandCenter.Tests;

/// <summary>
/// Serializes tests that mutate process-wide environment variables (for example ASPNETCORE_ENVIRONMENT).
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class EnvironmentStateCollection
{
    public const string Name = "EnvironmentState";
}
