using System;
using System.Diagnostics;
using System.Threading.Channels;
using Core.Logging;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class AsyncLogSinkTests
{
    [Fact]
    public void TryEnqueueCritical_WhenBoundedChannelIsSaturated_ReturnsFalseImmediatelyAndIncrementsDropCount()
    {
        var channel = Channel.CreateBounded<AsyncLogSink.LogEntry>(
            new BoundedChannelOptions(1)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = false
            });

        long dropped = 0;
        var first = new AsyncLogSink.LogEntry("crash.log", "first\n", null);
        var second = new AsyncLogSink.LogEntry("crash.log", "second\n", null);

        Assert.True(AsyncLogSink.TryEnqueueCritical(channel.Writer, first, ref dropped));
        Assert.Equal(0, dropped);

        var stopwatch = Stopwatch.StartNew();
        bool enqueued = AsyncLogSink.TryEnqueueCritical(channel.Writer, second, ref dropped);
        stopwatch.Stop();

        Assert.False(enqueued);
        Assert.Equal(1, dropped);
        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromMilliseconds(150),
            $"TryEnqueueCritical must not block when channel is saturated (elapsed: {stopwatch.ElapsedMilliseconds}ms).");
        Assert.Equal(
            $"[LOGGER] 1 entradas descartadas por saturación del canal de logging{Environment.NewLine}",
            AsyncLogSink.FormatDroppedEntriesNotice(dropped));
    }
}
