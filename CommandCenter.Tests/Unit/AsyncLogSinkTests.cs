using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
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

    [Fact]
    public void TryEnqueueFatal_WhenBoundedChannelIsSaturated_AppendsDirectlyToCrashFile()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "cc-fatal-log-" + Guid.NewGuid().ToString("N"));
        string crashFile = Path.Combine(tempDir, "crash.log");

        try
        {
            var channel = Channel.CreateBounded<AsyncLogSink.LogEntry>(
                new BoundedChannelOptions(1)
                {
                    FullMode = BoundedChannelFullMode.Wait,
                    SingleReader = true,
                    SingleWriter = false
                });

            long dropped = 0;
            var first = new AsyncLogSink.LogEntry(crashFile, "queued-first\n", null);
            var fatal = new AsyncLogSink.LogEntry(crashFile, "fatal-fallback-line\n", null);

            Assert.True(AsyncLogSink.TryEnqueueCritical(channel.Writer, first, ref dropped));

            bool persisted = AsyncLogSink.TryEnqueueFatal(channel.Writer, fatal, new object(), timeoutMs: 200);

            Assert.True(persisted);
            Assert.Equal(0, dropped);
            Assert.True(File.Exists(crashFile));
            string content = File.ReadAllText(crashFile);
            Assert.Contains("fatal-fallback-line", content, StringComparison.Ordinal);
            Assert.DoesNotContain("queued-first", content, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void TryEnqueueFatal_WhenFallbackLockIsHeld_TimesOutAndReturnsFalseWithoutThrowing()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "cc-fatal-lock-" + Guid.NewGuid().ToString("N"));
        string crashFile = Path.Combine(tempDir, "crash.log");

        try
        {
            var channel = Channel.CreateBounded<AsyncLogSink.LogEntry>(
                new BoundedChannelOptions(1)
                {
                    FullMode = BoundedChannelFullMode.Wait,
                    SingleReader = true,
                    SingleWriter = false
                });

            long dropped = 0;
            Assert.True(AsyncLogSink.TryEnqueueCritical(channel.Writer, new AsyncLogSink.LogEntry(crashFile, "first\n", null), ref dropped));

            var fallbackLock = new object();
            using var lockAcquired = new ManualResetEventSlim(false);
            using var releaseLock = new ManualResetEventSlim(false);
            var holderThread = new Thread(() =>
            {
                lock (fallbackLock)
                {
                    lockAcquired.Set();
                    releaseLock.Wait(TimeSpan.FromSeconds(5));
                }
            });
            holderThread.Start();

            try
            {
                Assert.True(lockAcquired.Wait(TimeSpan.FromSeconds(2)));
                var fatal = new AsyncLogSink.LogEntry(crashFile, "contended-fatal\n", null);

                bool persisted = AsyncLogSink.TryEnqueueFatal(channel.Writer, fatal, fallbackLock, timeoutMs: 40);

                Assert.False(persisted);
                Assert.False(File.Exists(crashFile));
            }
            finally
            {
                releaseLock.Set();
                holderThread.Join(TimeSpan.FromSeconds(2));
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
