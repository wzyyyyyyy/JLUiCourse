using System.Diagnostics;
using iCourse.Models;

namespace iCourse.Services;

public sealed class CourseSelectionEngine
{
    private readonly CourseSelectionResponseClassifier classifier;
    private readonly ICourseSelectionDelay delay;
    private readonly CourseSelectionOptions options;

    public CourseSelectionEngine(
        CourseSelectionResponseClassifier classifier,
        ICourseSelectionDelay delay,
        CourseSelectionOptions options)
    {
        ArgumentNullException.ThrowIfNull(classifier);
        ArgumentNullException.ThrowIfNull(delay);
        ArgumentNullException.ThrowIfNull(options);

        if (options.LanesPerCourse != 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Exactly one lane is required per course.");
        }

        if (options.MaxConcurrency is < 1 or > 20)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Concurrency must be between 1 and 20.");
        }

        if (options.UnknownResponseLimit != 5)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Unknown-response limit must be five.");
        }

        this.classifier = classifier;
        this.delay = delay;
        this.options = options;
    }

    public async Task<IReadOnlyList<CourseSelectionSnapshot>> RunAsync(
        IReadOnlyList<Course> courses,
        ICourseSelectionTransport transport,
        Action<CourseSelectionSnapshot> progress,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(courses);
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(progress);

        if (courses.Count == 0)
        {
            return Array.Empty<CourseSelectionSnapshot>();
        }

        using var run = CancellationTokenSource.CreateLinkedTokenSource(token);
        var ready = new Queue<CourseRuntime>();
        var inputs = QueueCourses(courses, progress, ready);
        var pending = new List<Task<Completion>>();
        try
        {
            await DispatchAsync(ready, pending, transport, run.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Publish cancellation only after outstanding transports and waits stop.
        }
        catch
        {
            run.Cancel();
            try
            {
                await Task.WhenAll(pending).ConfigureAwait(false);
            }
            catch
            {
                // Keep the original dispatcher fault, not a sibling's cleanup error.
            }

            throw;
        }

        run.Cancel();
        try
        {
            await Task.WhenAll(pending).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }

        return inputs.Select(runtime => runtime.Final ??
            runtime.Publish(CourseSelectionState.Cancelled, "已停止")).ToArray();
    }

    private static CourseRuntime[] QueueCourses(IReadOnlyList<Course> courses,
        Action<CourseSelectionSnapshot> progress, Queue<CourseRuntime> ready)
    {
        var byId = new Dictionary<string, CourseRuntime>(StringComparer.Ordinal);
        var inputs = new CourseRuntime[courses.Count];
        for (var i = 0; i < courses.Count; i++)
        {
            var course = courses[i];
            if (!byId.TryGetValue(course.CourseId, out var runtime))
            {
                runtime = new CourseRuntime(course, progress);
                byId.Add(course.CourseId, runtime);
                ready.Enqueue(runtime);
            }

            inputs[i] = runtime;
        }

        return inputs;
    }

    // Only this dispatcher mutates course state. Each course is either queued,
    // sending, waiting, or final. Even synchronous retries join the FIFO tail.
    private async Task DispatchAsync(Queue<CourseRuntime> ready, List<Task<Completion>> pending,
        ICourseSelectionTransport transport, CancellationToken token)
    {
        var sending = 0;
        var cooldowns = 0;
        while (ready.Count != 0 || pending.Count != 0)
        {
            token.ThrowIfCancellationRequested();
            // Process replies before refilling slots: in particular a synchronous
            // 429 must close admission before we start the next course.
            var completed = pending.FirstOrDefault(task => task.IsCompleted);
            if (completed is null)
            {
                if (cooldowns == 0 && sending < options.MaxConcurrency && ready.TryDequeue(out var next))
                {
                    next.BeginAttempt();
                    token.ThrowIfCancellationRequested();
                    pending.Add(SendAsync(next, transport, token));
                    sending++;
                    continue;
                }

                completed = await Task.WhenAny(pending).ConfigureAwait(false);
            }

            pending.Remove(completed);
            var completion = await completed.ConfigureAwait(false);
            if (completion.Attempt is not { } attempt)
            {
                if (completion.SharedCooldown)
                {
                    cooldowns--;
                }

                ready.Enqueue(completion.Runtime);
                continue;
            }

            sending--;
            HandleAttempt(completion.Runtime, attempt, pending, ref cooldowns, token);
        }
    }

    private void HandleAttempt(CourseRuntime current, CourseSelectionAttempt attempt,
        List<Task<Completion>> pending, ref int cooldowns, CancellationToken token)
    {
        var classification = classifier.Classify(attempt);
        if (current.TryFinish(classification, options.UnknownResponseLimit))
        {
            return;
        }

        var limited = classification.Decision == CourseSelectionDecision.RateLimited;
        var wait = current.GetDelay(delay, classification, attempt.Error is not null);
        if (limited)
        {
            // Each Retry-After starts now, including those from requests already
            // in flight. All timers overlap; the last expiry reopens admission.
            cooldowns++;
        }

        pending.Add(WaitAsync(current, wait, limited, token));
        current.Publish(CourseSelectionState.BackingOff, classification.Reason);
    }

    private static async Task<Completion> SendAsync(
        CourseRuntime runtime, ICourseSelectionTransport transport, CancellationToken token)
    {
        try
        {
            var attempt = await transport.SendAsync(runtime.Course, token).ConfigureAwait(false);
            return new Completion(runtime, attempt);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return new Completion(runtime, new CourseSelectionAttempt(null, "", Error: exception.Message));
        }
    }

    private async Task<Completion> WaitAsync(
        CourseRuntime runtime, TimeSpan wait, bool limited, CancellationToken token)
    {
        await delay.WaitAsync(wait, token).ConfigureAwait(false);
        return new Completion(runtime, null, limited);
    }

    private sealed record Completion(
        CourseRuntime Runtime, CourseSelectionAttempt? Attempt, bool SharedCooldown = false);

    private sealed class CourseRuntime(Course course, Action<CourseSelectionSnapshot> progress)
    {
        private readonly Stopwatch stopwatch = Stopwatch.StartNew();
        private int attempts;
        private long version;
        private int networkFailures;
        private int rateLimits;
        private string? unknownReason;
        private int unknownCount;

        public Course Course { get; } = course;
        public CourseSelectionSnapshot? Final { get; private set; }

        public void BeginAttempt()
        {
            attempts++;
            Publish(CourseSelectionState.Racing, "正在尝试");
        }

        public TimeSpan GetDelay(
            ICourseSelectionDelay policy, CourseSelectionClassification classification, bool networkError)
        {
            var limited = classification.Decision == CourseSelectionDecision.RateLimited;
            rateLimits = limited ? rateLimits + 1 : 0;
            networkFailures = !limited && networkError ? networkFailures + 1 : 0;
            return limited
                ? policy.GetRateLimitDelay(classification.RetryAfter, rateLimits)
                : networkError
                    ? policy.GetNetworkDelay(networkFailures)
                    : policy.GetTransientDelay();
        }

        public bool TryFinish(CourseSelectionClassification classification, int unknownLimit)
        {
            var reason = classification.Reason;
            if (classification.IsUnknown)
            {
                unknownCount = string.Equals(unknownReason, reason, StringComparison.Ordinal)
                    ? unknownCount + 1 : 1;
                unknownReason = reason;
            }
            else
            {
                unknownCount = 0;
                unknownReason = null;
            }

            if (classification.Decision == CourseSelectionDecision.Success)
            {
                Publish(CourseSelectionState.Succeeded, reason);
            }
            else if (classification.Decision == CourseSelectionDecision.TerminalFailure || unknownCount >= unknownLimit)
            {
                Publish(CourseSelectionState.Failed, reason);
            }

            return Final is not null;
        }

        public CourseSelectionSnapshot Publish(CourseSelectionState state, string reason)
        {
            var snapshot = new CourseSelectionSnapshot(
                Course.CourseId, Course.Name, state, attempts, stopwatch.Elapsed, reason, ++version);
            if (snapshot.IsFinal)
            {
                Final = snapshot;
            }

            progress(snapshot);
            return snapshot;
        }
    }
}
