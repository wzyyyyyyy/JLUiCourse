using System.Collections.Concurrent;
using System.Net;
using iCourse.Models;
using iCourse.Services;
using Xunit.Abstractions;

namespace iCourse.Tests.Services;

public sealed class OfflineEngineAuditTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task RunAsync_FullCourseHasNoSecondInFlightAttemptAndOtherCourseCanSucceed()
    {
        var secondStarted = Signal();
        var transport = new ScriptedTransport(async (call, token) =>
        {
            if (call == 1)
            {
                await secondStarted.Task.WaitAsync(token);
                return new CourseSelectionAttempt(HttpStatusCode.OK, "{\"code\":500,\"msg\":\"课容量已满\"}");
            }

            secondStarted.TrySetResult();
            return Success();
        });

        var results = await RunAsync(transport, new RecordingDelay(), courseCount: 2);

        Assert.Equal(new[] { "1", "2" }, transport.CourseIds.ToArray());
        Assert.All(results, result => Assert.Equal(1, result.AttemptCount));
        Assert.Equal(CourseSelectionState.Failed, results[0].State);
        Assert.Equal("课容量已满", results[0].LatestResult);
        Assert.Equal(CourseSelectionState.Succeeded, results[1].State);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task RunAsync_FirstNetworkErrorIgnoresPriorTransientRetries(int busyCount)
    {
        var delay = new RecordingDelay();
        var transport = new ScriptedTransport((call, _) => Task.FromResult(
            call <= busyCount ? Busy() : call == busyCount + 1 ? NetworkError() : Success()));

        var final = Assert.Single(await RunAsync(transport, delay));

        Assert.Equal(CourseSelectionState.Succeeded, final.State);
        Assert.Equal(busyCount + 2, final.AttemptCount);
        var waits = delay.Waits.ToArray();
        Assert.Equal(busyCount + 1, waits.Length);
        Assert.All(waits[..^1], wait => Assert.Equal(TimeSpan.Zero, wait));
        Assert.Equal(TimeSpan.FromMilliseconds(100), waits[^1]);
    }

    [Fact]
    public async Task RunAsync_NetworkAndRateLimitBackoffCountOnlyConsecutiveFailuresOfThatKind()
    {
        var delay = new RecordingDelay();
        CourseSelectionAttempt[] attempts =
        [
            NetworkError(), NetworkError(), Limited(), Limited(), NetworkError(),
            Busy(), Limited(), Busy(), Limited(), Success()
        ];
        var transport = new ScriptedTransport((call, _) => Task.FromResult(attempts[call - 1]));

        var final = Assert.Single(await RunAsync(transport, delay));

        Assert.Equal(CourseSelectionState.Succeeded, final.State);
        Assert.Equal(new[] { 100, 200, 250, 500, 100, 0, 250, 0, 250 },
            delay.Waits.Select(wait => (int)wait.TotalMilliseconds));
    }

    [Fact]
    public async Task RunAsync_SynchronousRetriesCannotOvertakeFirstAttemptsBeyondSlotLimit()
    {
        var transport = new ScriptedTransport((call, _) => Task.FromResult(call <= 25 ? Busy() : Success()));
        var results = await RunAsync(transport, new RecordingDelay(), courseCount: 25);

        var ids = results.Select(result => result.CourseId).ToArray();
        Assert.Equal(ids.Concat(ids), transport.CourseIds.ToArray());
        Assert.All(results, result => Assert.Equal(2, result.AttemptCount));
    }

    [Fact]
    public async Task RunAsync_RetryAfterBlocksQueuedCoursesAndRetriesUntilSingleSharedWaitCompletes()
    {
        var retryAfter = TimeSpan.FromMinutes(1);
        var blocked = Signal();
        var release = Signal();
        var delay = new RecordingDelay((_, token) =>
        {
            blocked.TrySetResult();
            return release.Task.WaitAsync(token);
        });
        var transport = new ScriptedTransport((call, _) => Task.FromResult(call == 1 ? Limited(retryAfter) : Success()));
        var run = RunAsync(transport, delay, courseCount: 3);
        try
        {
            await blocked.Task.WaitAsync(Deadline);
            Assert.Equal("1", Assert.Single(transport.CourseIds));
        }
        finally
        {
            release.TrySetResult();
        }

        var result = await run;
        Assert.Equal(retryAfter, Assert.Single(delay.Waits));
        Assert.Equal(new[] { "1", "2", "3", "1" }, transport.CourseIds.ToArray());
        Assert.All(result, item => Assert.Equal(CourseSelectionState.Succeeded, item.State));
    }

    [Fact]
    public async Task RunAsync_OverlappingLimitsStartBothTimersWithoutSerialWaitAndCancelCleanly()
    {
        var started = Signal();
        var bothWaiting = Signal();
        var waits = 0;
        var delay = new RecordingDelay((_, token) =>
        {
            if (Interlocked.Increment(ref waits) == 2)
            {
                bothWaiting.TrySetResult();
            }

            return Task.Delay(Timeout.InfiniteTimeSpan, token);
        });
        var transport = new ScriptedTransport(async (call, token) =>
        {
            if (call == 2)
            {
                started.TrySetResult();
            }

            await started.Task.WaitAsync(token);
            return Limited(TimeSpan.FromMinutes(call));
        });
        using var cancellation = new CancellationTokenSource();
        var engine = new CourseSelectionEngine(new CourseSelectionResponseClassifier(), delay,
            new CourseSelectionOptions(MaxConcurrency: 2));
        var run = engine.RunAsync(Courses(3), transport, _ => { }, cancellation.Token);
        try
        {
            await bothWaiting.Task.WaitAsync(Deadline);
        }
        finally
        {
            cancellation.Cancel();
        }

        var results = await run.WaitAsync(Deadline);
        Assert.Equal(new[] { "1", "2" }, transport.CourseIds.ToArray());
        Assert.Equal(new[] { TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2) }, delay.Waits.OrderBy(t => t));
        Assert.All(results, item => Assert.Equal(CourseSelectionState.Cancelled, item.State));
        Assert.Equal(0, results[2].AttemptCount);
    }

    [Fact]
    public async Task RunAsync_DefaultFirstWaveReportsDistinctCourseCoverage()
    {
        const int courseCount = 20;
        const int slots = 20;
        var coverage = new int[30];
        var courses = Courses(courseCount);
        var engine = new CourseSelectionEngine(
            new CourseSelectionResponseClassifier(),
            new AggressiveCourseSelectionDelay(),
            new CourseSelectionOptions());

        for (var round = 0; round < coverage.Length; round++)
        {
            using var cancellation = new CancellationTokenSource();
            var full = Signal();
            var release = Signal();
            var wave = new ScriptedTransport(async (call, token) =>
            {
                if (call == slots)
                {
                    full.TrySetResult();
                }

                await release.Task.WaitAsync(token);
                return Success();
            });
            var run = engine.RunAsync(courses, wave, _ => { }, cancellation.Token);
            try
            {
                await full.Task.WaitAsync(Deadline);
                coverage[round] = wave.CourseIds.Distinct().Count();
                Assert.Equal(courseCount, coverage[round]);
                Assert.Equal(courses.Select(course => course.CourseId), wave.CourseIds.ToArray());
            }
            finally
            {
                cancellation.Cancel();
                release.TrySetResult();
                await run.WaitAsync(Deadline);
            }
        }

        output.WriteLine($"First wave ({coverage.Length} rounds, {courseCount} courses, {slots} slots): " +
            $"distinct courses min={coverage.Min()}, avg={coverage.Average():F2}, max={coverage.Max()}");
    }

    private static async Task<IReadOnlyList<CourseSelectionSnapshot>> RunAsync(
        ICourseSelectionTransport transport, ICourseSelectionDelay delay, int courseCount = 1)
    {
        var engine = new CourseSelectionEngine(
            new CourseSelectionResponseClassifier(), delay, new CourseSelectionOptions());
        using var cancellation = new CancellationTokenSource();
        try
        {
            return await engine.RunAsync(Courses(courseCount), transport, _ => { }, cancellation.Token)
                .WaitAsync(Deadline);
        }
        finally
        {
            cancellation.Cancel();
        }
    }

    private static Course[] Courses(int count) => Enumerable.Range(1, count)
        .Select(id => new Course { CourseId = id.ToString(), Name = $"课程{id}" }).ToArray();

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static CourseSelectionAttempt Success() =>
        new(HttpStatusCode.OK, "{\"code\":200,\"msg\":\"选课成功\"}");

    private static CourseSelectionAttempt Busy() =>
        new(HttpStatusCode.OK, "{\"code\":500,\"msg\":\"系统繁忙\"}");

    private static CourseSelectionAttempt NetworkError() => new(null, "", Error: "network down");

    private static CourseSelectionAttempt Limited(TimeSpan? retryAfter = null) =>
        new(HttpStatusCode.TooManyRequests, "", retryAfter);

    private sealed class ScriptedTransport(
        Func<int, CancellationToken, Task<CourseSelectionAttempt>> send) : ICourseSelectionTransport
    {
        private int calls;
        public ConcurrentQueue<string> CourseIds { get; } = new();

        public Task<CourseSelectionAttempt> SendAsync(Course course, CancellationToken token)
        {
            CourseIds.Enqueue(course.CourseId);
            return send(Interlocked.Increment(ref calls), token);
        }
    }

    private sealed class RecordingDelay(Func<TimeSpan, CancellationToken, Task>? wait = null) : ICourseSelectionDelay
    {
        private readonly AggressiveCourseSelectionDelay policy = new();

        public ConcurrentQueue<TimeSpan> Waits { get; } = new();

        public TimeSpan GetTransientDelay() => TimeSpan.Zero;

        public TimeSpan GetNetworkDelay(int failureCount) => policy.GetNetworkDelay(failureCount);

        public TimeSpan GetRateLimitDelay(TimeSpan? retryAfter, int failureCount) =>
            policy.GetRateLimitDelay(retryAfter, failureCount);

        public Task WaitAsync(TimeSpan delay, CancellationToken token)
        {
            Waits.Enqueue(delay);
            return wait?.Invoke(delay, token) ?? Task.CompletedTask;
        }
    }
}
