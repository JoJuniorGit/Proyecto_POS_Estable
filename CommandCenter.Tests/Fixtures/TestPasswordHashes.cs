using System.Collections.Concurrent;
using Core.Security;

namespace CommandCenter.Tests.Fixtures;

/// <summary>
/// Caches valid PBKDF2-SHA256 (600k iterations) password hashes per process for test user seeds
/// so tests exercise real PasswordHasher.VerifyPassword without paying repeated key derivation on setup.
/// </summary>
public static class TestPasswordHashes
{
    private static readonly ConcurrentDictionary<string, string> Cache = new(StringComparer.Ordinal);

    public static string GetOrCreate(string password)
    {
        ArgumentNullException.ThrowIfNull(password);
        return Cache.GetOrAdd(password, static raw => PasswordHasher.HashPassword(raw));
    }
}
