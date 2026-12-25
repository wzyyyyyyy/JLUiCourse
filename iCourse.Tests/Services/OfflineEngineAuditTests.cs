using System.Collections.Concurrent;
using System.Net;
using iCourse.Models;
using iCourse.Services;
using Xunit.Abstractions;

namespace iCourse.Tests.Services;

public sealed class OfflineEngineAuditTests(ITestOutputHelper output)
{
    [Fact]
    public async Task RunAsync_CapacityFullRemainsFinalWhenInFlightSiblingReturnsSuccess()
    {
        var returnedLateSuccess = false;
        var transport = new ScriptedTransport(async (call, token) =>
        {
            if (call == 1)
            {
                // Cancellation proves the other lane has already committed its result.
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    returnedLateSuccess = true;
                    return Success();
                }
            }

            return new CourseSelectionAttempt(HttpStatusCode.OK, "{\"code\":500,\"msg\":\"课容量已满\"}");
        });

        var final = await RunAsync(transport, new RecordingDelay());

        Assert.True(returnedLateSuccess);
        Assert.Equal(2, final.AttemptCount);
        Assert.Equal(CourseSelectionState.Failed, final.State);
        Assert.Equal("课容量已满", final.LatestResult);
    }

    [Theory]
    [InlineData(0, 100)]
    [InlineData(3, 800)]
    [InlineData(4, 1000)]
    public async Task RunAsync_FirstNetworkErrorIncludesPriorTransientRetriesInBackoff(
        int busyCount, int expectedMilliseconds)
    {
        var delay = new RecordingDelay();
        var transport = new ScriptedTransport(async (call, token) =>
        {
            // Keep one lane in flight so every retry belongs to the same sibling.
            if (call == 1)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }

            if (call <= busyCount + 1)
            {
                return Busy();
            }

            return call == busyCount + 2
                ? new CourseSelectionAttempt(null, "", Error: "network down")
                : Success();
        });

        var final = await RunAsync(transport, delay);

        Assert.Equal(CourseSelectionState.Succeeded, final.State);
        Assert.Equal(busyCount + 3, final.AttemptCount);
        var waits = delay.Waits.ToArray();
        Assert.Equal(busyCount + 1, waits.Length);
        Assert.All(waits[..^1], wait => Assert.Equal(TimeSpan.Zero, wait));
        Assert.Equal(TimeSpan.FromMilliseconds(expectedMilliseconds), waits[^1]);
    }

    [Fact]
    public async Task RunAsync_RetryAfterBlocksOnlyRateLimitedLaneWhileSiblingRetries()
    {
        var retryAfter = TimeSpan.FromMinutes(1);
        var delay = new RecordingDelay(retryAfter);
        var transport = new ScriptedTransport(async (call, token) =>
        {
            if (call == 1)
            {
                return new CourseSelectionAttempt(HttpStatusCode.TooManyRequests, "", retryAfter);
            }

            if (call == 2)
            {
                await delay.Blocked.Task.WaitAsync(token);
                return Busy();
            }

            // Only the sibling can get here: the 429 wait ends solely on cancellation.
            return Success();
        });

        var final = await RunAsync(transport, delay);

        Assert.Equal(CourseSelectionState.Succeeded, final.State);
        Assert.Equal(3, final.AttemptCount);
        Assert.Equal(new[] { retryAfter, TimeSpan.Zero }, delay.Waits.ToArray());
    }

    [Fact]
    public async Task RunAsync_DefaultFirstWaveReportsDistinctCourseCoverage()
    {
        const int courseCount = 20;
        const int slots = 20;
        var coverage = new int[30];
        var courses = Enumerable.Range(1, courseCount)
            .Select(id => new Course { CourseId = id.ToString(), Name = $"课程{id}" })
            .ToArray();
        var engine = new CourseSelectionEngine(
            new CourseSelectionResponseClassifier(),
            new AggressiveCourseSelectionDelay(),
            new CourseSelectionOptions());
        var deadline = TimeSpan.FromSeconds(5);

        for (var round = 0; round < coverage.Length; round++)
        {
            using var cancellation = new CancellationTokenSource();
            var wave = new FirstWaveTransport(slots);
            var run = engine.RunAsync(courses, wave, _ => { }, cancellation.Token);
            try
            {
                await wave.Full.Task.WaitAsync(deadline);
                // No permit has been released yet; no lane can have retried.
                coverage[round] = wave.CourseIds.Distinct().Count();
                Assert.InRange(coverage[round], slots / 2, courseCount);
            }
            finally
            {
                cancellation.Cancel();
                wave.Release.TrySetResult();
                await run.WaitAsync(deadline);
            }
        }

        output.WriteLine($"First wave ({coverage.Length} rounds, {courseCount} courses, {slots} slots): " +
            $"distinct courses min={coverage.Min()}, avg={coverage.Average():F2}, max={coverage.Max()}");
    }

    private static async Task<CourseSelectionSnapshot> RunAsync(
        ICourseSelectionTransport transport, ICourseSelectionDelay delay)
    {
        var engine = new CourseSelectionEngine(
            new CourseSelectionResponseClassifier(), delay, new CourseSelectionOptions());
        using var cancellation = new CancellationTokenSource();
        try
        {
            var result = await engine.RunAsync(
                    [new Course { CourseId = "1", Name = "课程1" }],
                    transport, _ => { }, cancellation.Token)
                .WaitAsync(TimeSpan.FromSeconds(5));
            return Assert.Single(result);
        }
        finally
        {
            cancellation.Cancel();
        }
    }

    private static CourseSelectionAttempt Success() =>
        new(HttpStatusCode.OK, "{\"code\":200,\"msg\":\"选课成功\"}");

    private static CourseSelectionAttempt Busy() =>
        new(HttpStatusCode.OK, "{\"code\":500,\"msg\":\"系统繁忙\"}");

    private sealed class ScriptedTransport(
        Func<int, CancellationToken, Task<CourseSelectionAttempt>> send) : ICourseSelectionTransport
    {
        private int calls;

        public Task<CourseSelectionAttempt> SendAsync(Course course, CancellationToken token) =>
            send(Interlocked.Increment(ref calls), token);
    }

    private sealed class FirstWaveTransport(int slots) : ICourseSelectionTransport
    {
        private int arrivals;

        public ConcurrentQueue<string> CourseIds { get; } = new();
        public TaskCompletionSource Full { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<CourseSelectionAttempt> SendAsync(Course course, CancellationToken token)
        {
            CourseIds.Enqueue(course.CourseId);
            if (Interlocked.Increment(ref arrivals) == slots)
            {
                Full.TrySetResult();
            }

            await Release.Task.WaitAsync(token);
            return Success();
        }
    }

    private sealed class RecordingDelay(TimeSpan? blockOn = null) : ICourseSelectionDelay
    {
        private readonly AggressiveCourseSelectionDelay policy = new();

        public ConcurrentQueue<TimeSpan> Waits { get; } = new();
        public TaskCompletionSource Blocked { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TimeSpan GetTransientDelay() => TimeSpan.Zero;

        public TimeSpan GetNetworkDelay(int failureCount) => policy.GetNetworkDelay(failureCount);

        public TimeSpan GetRateLimitDelay(TimeSpan? retryAfter, int failureCount) =>
            policy.GetRateLimitDelay(retryAfter, failureCount);

        public Task WaitAsync(TimeSpan delay, CancellationToken token)
        {
            Waits.Enqueue(delay);
            if (delay == blockOn)
            {
                Blocked.TrySetResult();
                return Task.Delay(Timeout.InfiniteTimeSpan, token);
            }

            return Task.CompletedTask;
        }
    }
}
