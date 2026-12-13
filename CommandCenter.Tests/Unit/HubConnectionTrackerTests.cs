using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Backend.API.Hubs;
using Xunit;

namespace CommandCenter.Tests.Unit;

/// <summary>
/// Auditoría #15: el tracker debe serializar add/remove/poda con un único lock para que una
/// conexión que entra mientras sale la última del usuario no quede huérfana del drenado de
/// revocación.
/// </summary>
public class HubConnectionTrackerTests
{
    [Fact]
    public void AddAndRemove_TracksConnectionsPerUser_AndPrunesEmptyUsers()
    {
        var tracker = new HubConnectionTracker();

        tracker.Add(7, "a");
        tracker.Add(7, "b");
        tracker.Add(8, "c");

        Assert.Equal(7, tracker.Remove("a"));
        Assert.Null(tracker.Remove("missing"));
        Assert.Equal(new[] { "b" }, tracker.DrainUser(7).ToArray());
        Assert.Empty(tracker.DrainUser(7));
        Assert.Equal(new[] { "c" }, tracker.DrainUser(8).ToArray());
    }

    [Fact]
    public void ConcurrentAddRemoveStorm_ThenFinalConnection_IsDrained()
    {
        var tracker = new HubConnectionTracker();

        Parallel.For(0, 5_000, i =>
        {
            var id = $"storm-{i}";
            tracker.Add(42, id);
            tracker.Remove(id);
        });

        tracker.Add(42, "final");

        Assert.Contains("final", tracker.DrainUser(42));
        Assert.Empty(tracker.DrainUser(42));
    }

    [Fact]
    public async Task Add_DuringLastRemoval_IsNotOrphanedFromDrain()
    {
        const int iterations = 100_000;
        var tracker = new HubConnectionTracker();
        var orphaned = 0;
        using var barrier = new Barrier(2);

        var remover = Task.Run(() =>
        {
            for (var i = 0; i < iterations; i++)
            {
                tracker.Add(i, $"seed-{i}");
                barrier.SignalAndWait();
                tracker.Remove($"seed-{i}");
            }
        });

        for (var i = 0; i < iterations; i++)
        {
            barrier.SignalAndWait();
            tracker.Add(i, $"keep-{i}");
            if (!tracker.DrainUser(i).Contains($"keep-{i}"))
            {
                orphaned++;
            }
        }

        await remover;

        Assert.Equal(0, orphaned);
    }
}
