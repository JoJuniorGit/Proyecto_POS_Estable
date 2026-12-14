using System.Linq;
using Backend.API.Metrics;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class RequestMetricsRegistryTests
{
    [Fact]
    public void Record_MultipleRequests_ComputesCountsAndErrorCount()
    {
        var registry = new RequestMetricsRegistry();

        registry.Record("POST", "/api/sales/1/complete", 100, 200);
        registry.Record("POST", "/api/sales/1/complete", 200, 200);
        registry.Record("POST", "/api/sales/1/complete", 50, 500);

        var snapshots = registry.GetSnapshot();
        var complete = Assert.Single(snapshots, s => s.Endpoint == "POST /api/sales/1/complete");

        Assert.Equal(3, complete.TotalCount);
        Assert.Equal(1, complete.ErrorCount);
        Assert.True(complete.MaxMilliseconds >= 200);
        Assert.True(complete.AverageMilliseconds > 0);
    }

    [Fact]
    public void Record_Samples_ComputesP95WithinExpectedRange()
    {
        var registry = new RequestMetricsRegistry();

        for (var i = 0; i < 100; i++)
        {
            var latency = i < 95 ? 100 : 4000;
            registry.Record("GET", "/api/health", latency, 200);
        }

        var snapshot = Assert.Single(registry.GetSnapshot(), s => s.Endpoint == "GET /api/health");
        Assert.True(snapshot.P95Milliseconds <= 4000);
        Assert.True(snapshot.P95Milliseconds >= 100);
        Assert.Equal(100, snapshot.TotalCount);
        Assert.Equal(0, snapshot.ErrorCount);
    }

    [Fact]
    public void Record_MoreThanCapacity_KeepsNewestThousandSamplesForP95WhileAverageAndMaxStayLifetime()
    {
        var registry = new RequestMetricsRegistry();

        // 500 old, very slow samples are overwritten by 1000 retained samples of 0..999 ms.
        for (var i = 0; i < 1500; i++)
        {
            var latency = i < 500 ? 10000 : i - 500;
            registry.Record("GET", "/api/health", latency, 200);
        }

        var snapshot = Assert.Single(registry.GetSnapshot(), s => s.Endpoint == "GET /api/health");

        Assert.Equal(1500, snapshot.TotalCount);
        Assert.Equal(0, snapshot.ErrorCount);
        // Retained window is 0..999 ms: p95 is the 950th retained sample (index 949).
        Assert.Equal(949d, snapshot.P95Milliseconds);
        // Average/max remain lifetime aggregates across all 1500 samples: the overwritten
        // 10000 ms maximum still counts, and the average includes those 500 samples.
        Assert.Equal((500d * 10000d + 499500d) / 1500d, snapshot.AverageMilliseconds, 6);
        Assert.Equal(10000d, snapshot.MaxMilliseconds);
    }
}
