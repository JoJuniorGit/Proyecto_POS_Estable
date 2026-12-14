using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Services;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class AuthorizationHubRateLimiterTests
{
    [Fact]
    public void AllowsUpToLimit_ThenRejectsWithRetryAndResetsAfterWindow()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 10, 26, 12, 0, 0, TimeSpan.Zero));
        var limiter = CreateLimiter(time, permitLimit: 2, windowSeconds: 60);

        Assert.True(limiter.TryAcquire(7, "RequestAuthorization", out var firstRetry));
        Assert.Equal(0, firstRetry);
        Assert.True(limiter.TryAcquire(7, "RequestAuthorization", out _));

        Assert.False(limiter.TryAcquire(7, "RequestAuthorization", out var retryAfterSeconds));
        Assert.Equal(60, retryAfterSeconds);

        time.Advance(TimeSpan.FromSeconds(61));
        Assert.True(limiter.TryAcquire(7, "RequestAuthorization", out _));
    }

    [Fact]
    public void SeparatesUsersAndOperations()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 10, 26, 12, 0, 0, TimeSpan.Zero));
        var limiter = CreateLimiter(time, permitLimit: 1, windowSeconds: 60);

        Assert.True(limiter.TryAcquire(1, "RequestAuthorization", out _));
        Assert.False(limiter.TryAcquire(1, "RequestAuthorization", out _));
        Assert.True(limiter.TryAcquire(2, "RequestAuthorization", out _));
        Assert.True(limiter.TryAcquire(1, "ResolveAuthorization", out _));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-99)]
    public void TryAcquire_WhenUserIdNonPositive_FailsClosedWithRetryAfter(int invalidUserId)
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 10, 26, 12, 0, 0, TimeSpan.Zero));
        var limiter = CreateLimiter(time, permitLimit: 10, windowSeconds: 60);

        bool acquired = limiter.TryAcquire(invalidUserId, "RequestAuthorization", out int retryAfterSeconds);

        Assert.False(acquired);
        Assert.True(retryAfterSeconds >= 1);
    }

    [Fact]
    public async Task TryAcquire_ConcurrentCleanupAndEviction_DoesNotAllowOrphanedWindowBypass()
    {
        const int permitLimit = 5;
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 10, 26, 12, 0, 0, TimeSpan.Zero));
        var limiter = CreateLimiter(time, permitLimit: permitLimit, windowSeconds: 60);

        for (int round = 0; round < 10; round++)
        {
            if (round > 0)
            {
                // Move past the previous round's window before re-seeding userId=1 and expired cleanup entries.
                time.Advance(TimeSpan.FromSeconds(61));
            }

            // Seed > 1024 windows including hot userId=1 so next window rollover triggers CleanupExpired.
            Assert.True(limiter.TryAcquire(1, "RequestAuthorization", out _));
            for (int uid = 1000; uid < 2030; uid++)
            {
                Assert.True(limiter.TryAcquire(uid, "CleanupSeed", out _));
            }

            time.Advance(TimeSpan.FromSeconds(61));

            using var startGate = new ManualResetEventSlim(false);
            int hotUserSuccessCount = 0;

            var hotUserTasks = Enumerable.Range(0, 24).Select(_ => Task.Run(() =>
            {
                startGate.Wait();
                if (limiter.TryAcquire(1, "RequestAuthorization", out int retry))
                {
                    Interlocked.Increment(ref hotUserSuccessCount);
                }
                else
                {
                    Assert.True(retry >= 1);
                }
            }));

            var cleanupTriggerTasks = Enumerable.Range(0, 8).Select(i => Task.Run(() =>
            {
                startGate.Wait();
                for (int k = 0; k < 150; k++)
                {
                    _ = limiter.TryAcquire(3000 + (i * 200) + k, "CleanupTrigger", out _);
                }
            }));

            var allTasks = hotUserTasks.Concat(cleanupTriggerTasks).ToArray();
            startGate.Set();
            await Task.WhenAll(allTasks);

            Assert.Equal(permitLimit, hotUserSuccessCount);
        }
    }

    private static AuthorizationHubRateLimiter CreateLimiter(
        FakeTimeProvider time,
        int permitLimit,
        int windowSeconds)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["RateLimiting:AuthorizationHubPermitLimit"] = permitLimit.ToString(),
                ["RateLimiting:AuthorizationHubWindowSeconds"] = windowSeconds.ToString()
            })
            .Build();

        return new AuthorizationHubRateLimiter(configuration, time);
    }

    private sealed class FakeTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow;

        public FakeTimeProvider(DateTimeOffset utcNow)
        {
            _utcNow = utcNow;
        }

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow += delta;
    }
}
