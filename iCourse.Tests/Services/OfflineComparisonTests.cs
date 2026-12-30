using System.Diagnostics;
using System.Net;
using iCourse.Models;
using iCourse.Services;
using Xunit.Abstractions;

namespace iCourse.Tests.Services;

// Run this class alone with --logger "console;verbosity=detailed" on both revisions.
// Allocation is process-wide (including fake and test host); timings are observations, not limits.
public sealed class OfflineComparisonTests(ITestOutputHelper output)
{
    private readonly CourseSelectionOptions options = new();

    [Fact]
    public async Task AcceptedBeforeFull_DeterministicResponseOrder()
    {
        // All attempts fit concurrently. A duplicate gets Full before the accepted reply
        // can be read. Cancellation loses that reply but cannot undo the server commit.
        const int count = 8;
        var server = new Server(options.LanesPerCourse * count, null);
        var missed = await MeasureAsync("ordered", count, server, CourseSelectionMode.Rush, 0);
        Assert.Equal(count, server.Accepted.Count);
        Assert.Equal(count * options.LanesPerCourse, server.Requests);
        Assert.Equal(options.LanesPerCourse == 1 ? 0 : count, missed);
    }

    [Fact]
    public async Task BusyTimeoutThenSeatRelease_StatisticalSamples()
    {
        // JLU_BENCH_* integers: per-course busy/timeout prefix lengths, then Full
        // until RELEASE_MS from that course's first send. Invalid values use defaults.
        var count = Setting("COURSES", 32, 1, 100);
        var rounds = Setting("ROUNDS", 3, 1, 100);
        var retry = Setting("RETRY_MS", 5, 1, 100);
        var load = new Load(Setting("LATENCY_MS", 12, 1, 200), Setting("BUSY", 1, 0, 10),
            Setting("TIMEOUTS", 1, 0, 10), Setting("RELEASE_MS", 80, 0, 2000));
        output.WriteLine($"{load} retryMs={retry} rounds={rounds} (warmup excluded)");
        for (var i = 0; i <= rounds; i++)
        {
            var server = new Server(options.MaxConcurrency, load);
            var missed = await MeasureAsync($"mixed-{i}", count, server, CourseSelectionMode.Scavenge, retry, i != 0);
            Assert.Equal(count, server.Accepted.Count);
            Assert.Equal(0, missed);
        }
    }

    private static int Setting(string name, int fallback, int min, int max) =>
        int.TryParse(Environment.GetEnvironmentVariable("JLU_BENCH_" + name), out var value)
            && value >= min && value <= max ? value : fallback;

    private async Task<int> MeasureAsync(string label, int count, Server server,
        CourseSelectionMode mode, int retryMs, bool report = true)
    {
        var courses = Enumerable.Range(1, count)
            .Select(i => new Course { CourseId = $"fake-{i}", Name = $"Test {i}" }).ToArray();
        var engine = new CourseSelectionEngine(new CourseSelectionResponseClassifier(
            new CourseSelectionModeState { Mode = mode }), new FixedDelay(retryMs), options);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var before = GC.GetTotalAllocatedBytes(true);
        server.Clock.Start();
        var results = await engine.RunAsync(courses, server, _ => { }, timeout.Token);
        server.Clock.Stop();
        var bytes = GC.GetTotalAllocatedBytes(true) - before;
        Assert.False(timeout.IsCancellationRequested);
        Assert.Equal(count, results.Select(x => x.CourseId).Distinct().Count());
        var successes = results.Where(x => x.State == CourseSelectionState.Succeeded)
            .Select(x => x.CourseId).ToHashSet();
        var missed = server.Accepted.Except(successes).Count();
        Assert.True(successes.IsSubsetOf(server.Accepted));
        if (report)
        {
            output.WriteLine($"{label} lanes={options.LanesPerCourse} courses={count} " +
                $"first{Math.Min(server.Requests, options.MaxConcurrency)}Distinct={server.FirstWave.Count} " +
                $"firstSendMs={server.FirstMs:F3} lastFirstSendMs={server.LastFirstMs:F3} " +
                $"requests={server.Requests} busy={server.Busy} timeouts={server.Timeouts} full={server.Full} " +
                $"acceptedDistinct={server.Accepted.Count} succeededDistinct={successes.Count} " +
                $"falseNegatives={missed} elapsedMs={server.Clock.Elapsed.TotalMilliseconds:F3} allocatedBytes={bytes}");
        }
        return missed;
    }

    private sealed record Load(int LatencyMs, int Busy, int Timeouts, int ReleaseMs);

    private sealed class Server(int waveSize, Load? load) : ICourseSelectionTransport
    {
        private static readonly CourseSelectionAttempt Success = new(HttpStatusCode.OK, "{\"code\":200}");
        private static readonly CourseSelectionAttempt Capacity = new(HttpStatusCode.OK, "{\"code\":500,\"msg\":\"课容量已满\"}");
        private static readonly CourseSelectionAttempt Overload = new(HttpStatusCode.OK, "{\"code\":500,\"msg\":\"系统繁忙\"}");
        private static readonly CourseSelectionAttempt TimeoutError = new(null, "", Error: "simulated timeout");
        private readonly Dictionary<string, (int Count, double Start)> calls = new();
        private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly Stopwatch Clock = new();
        public readonly HashSet<string> FirstWave = new(), Accepted = new();
        public int Requests, Busy, Timeouts, Full;
        public double FirstMs, LastFirstMs;

        public async Task<CourseSelectionAttempt> SendAsync(Course course, CancellationToken token)
        {
            CourseSelectionAttempt response;
            lock (calls)
            {
                response = RecordRequest(course.CourseId);
                RecordResponse(response);
            }

            if (load is not null) await Task.Delay(load.LatencyMs, token);
            else
            {
                await ready.Task.WaitAsync(token);
                if (response == Success && Full > 0)
                {
                    // Model a reply already buffered when sibling cancellation arrives.
                    var late = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    using var registration = token.Register(() => late.TrySetResult());
                    await late.Task;
                }
            }
            return response;
        }

        private CourseSelectionAttempt RecordRequest(string id)
        {
            var now = Clock.Elapsed.TotalMilliseconds;
            if (++Requests == 1) FirstMs = now;
            if (Requests <= waveSize) FirstWave.Add(id);
            if (!calls.TryGetValue(id, out var previous))
            {
                previous = (0, now);
                LastFirstMs = now;
            }

            calls[id] = (previous.Count + 1, previous.Start);
            if (load is null) return Accepted.Add(id) ? Success : Capacity;
            if (previous.Count < load.Busy) return Overload;
            if (previous.Count < load.Busy + load.Timeouts) return TimeoutError;
            if (now - previous.Start < load.ReleaseMs) return Capacity;

            Accepted.Add(id); // repeated successful submits are idempotent
            return Success;
        }

        private void RecordResponse(CourseSelectionAttempt response)
        {
            if (response == Overload) Busy++;
            if (response == TimeoutError) Timeouts++;
            if (response == Capacity) Full++;
            if (load is null && Requests == waveSize) ready.TrySetResult();
        }
    }

    private sealed class FixedDelay(int milliseconds) : ICourseSelectionDelay
    {
        public TimeSpan GetTransientDelay() => TimeSpan.FromMilliseconds(milliseconds);
        public TimeSpan GetNetworkDelay(int failureCount) => GetTransientDelay();
        public TimeSpan GetRateLimitDelay(TimeSpan? retryAfter, int failureCount) => retryAfter ?? GetTransientDelay();
        public Task WaitAsync(TimeSpan delay, CancellationToken token) => Task.Delay(delay, token);
    }
}
