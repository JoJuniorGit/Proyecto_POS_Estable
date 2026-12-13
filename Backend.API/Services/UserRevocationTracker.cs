using System;
using System.Collections.Concurrent;

namespace Backend.API.Services;

/// <summary>
/// Audit Round 4 (#3): monotonic per-user revocation epoch shared (as a singleton) between the
/// scoped <see cref="SecurityStampValidator"/> (which bumps it on revocation), the
/// StampValidationHubFilter (which snapshots it into Context.Items BEFORE DB stamp validation)
/// and both hubs (which re-read it after tracker registration + group joins to close the
/// revocation-during-connect race). Epoch 0 means "never revoked in this process lifetime".
/// </summary>
public interface IUserRevocationTracker
{
    long GetEpoch(int userId);

    long BumpEpoch(int userId);
}

public sealed class UserRevocationTracker : IUserRevocationTracker
{
    /// <summary>Single shared Context.Items key carrying the pre-validation epoch (filter + hubs).</summary>
    public const string EpochItemKey = "Backend.API.Hubs.UserRevocationEpoch";

    private readonly ConcurrentDictionary<int, long> _epochs = new();

    public long GetEpoch(int userId)
        => _epochs.TryGetValue(userId, out var epoch) ? epoch : 0L;

    public long BumpEpoch(int userId)
        => _epochs.AddOrUpdate(userId, 1L, (_, current) => current + 1L);
}
