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
        CancellationToken token,
        IReadOnlyList<SelectionGroup>? groups = null)
    {
        ArgumentNullException.ThrowIfNull(courses);
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(progress);

        if (courses.Count == 0)
        {
            return Array.Empty<CourseSelectionSnapshot>();
        }

        if (groups is { Count: > 0 })
        {
            return await RunGroupedAsync(courses, groups, transport, progress, token).ConfigureAwait(false);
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

    private async Task<IReadOnlyList<CourseSelectionSnapshot>> RunGroupedAsync(
        IReadOnlyList<Course> courses,
        IReadOnlyList<SelectionGroup> groups,
        ICourseSelectionTransport transport,
        Action<CourseSelectionSnapshot> progress,
        CancellationToken token)
    {
        var (inputs, byId) = IndexCourses(courses, progress);
        var knownIds = byId.Keys.ToHashSet(StringComparer.Ordinal);
        var plan = GroupedCourseSelectionScheduler.NormalizeGroups(groups, knownIds);

        var groupedIds = new HashSet<string>(StringComparer.Ordinal);
        var ready = new Queue<DispatchLane>();
        foreach (var group in plan.ActiveGroups)
        {
            var members = new List<CourseRuntime>(group.CourseIds.Length);
            foreach (var courseId in group.CourseIds)
            {
                groupedIds.Add(courseId);
                members.Add(byId[courseId]);
            }

            ready.Enqueue(new DispatchLane(new GroupRuntime(group.Name, group.Limit, members), null));
        }

        foreach (var courseId in plan.SatisfiedCourseIds)
        {
            groupedIds.Add(courseId);
        }

        foreach (var runtime in inputs)
        {
            if (groupedIds.Add(runtime.Course.CourseId))
            {
                ready.Enqueue(new DispatchLane(null, runtime));
            }
        }

        using var run = CancellationTokenSource.CreateLinkedTokenSource(token);
        var pending = new List<Task<MixedCompletion>>();
        try
        {
            foreach (var courseId in plan.SatisfiedCourseIds)
            {
                byId[courseId].Publish(
                    CourseSelectionState.Cancelled,
                    GroupedCourseSelectionScheduler.GroupLimitReachedReason);
            }

            await DispatchGroupedAsync(ready, pending, transport, run.Token).ConfigureAwait(false);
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

    private static (CourseRuntime[] Inputs, Dictionary<string, CourseRuntime> ById) IndexCourses(
        IReadOnlyList<Course> courses, Action<CourseSelectionSnapshot> progress)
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
            }

            inputs[i] = runtime;
        }

        return (inputs, byId);
    }

    // Only this dispatcher mutates group and course state. Each lane is either a group
    // (strictly serial within the group) or an independent ungrouped course following
    // normal-mode retry/terminal rules. All lanes share concurrency and 429 cooldowns.
    private async Task DispatchGroupedAsync(
        Queue<DispatchLane> ready,
        List<Task<MixedCompletion>> pending,
        ICourseSelectionTransport transport,
        CancellationToken token)
    {
        var sending = 0;
        var cooldowns = 0;
        while (ready.Count != 0 || pending.Count != 0)
        {
            token.ThrowIfCancellationRequested();
            // Process replies before refilling slots: in particular a synchronous
            // 429 must close admission before we start the next lane.
            var completed = pending.FirstOrDefault(task => task.IsCompleted);
            if (completed is null)
            {
                if (cooldowns == 0 && sending < options.MaxConcurrency && ready.TryDequeue(out var next))
                {
                    var current = next.CurrentCourse;
                    current.BeginAttempt();
                    token.ThrowIfCancellationRequested();
                    pending.Add(SendLaneAsync(next, current, transport, token));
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

                ready.Enqueue(completion.Lane);
                continue;
            }

            sending--;
            if (completion.Lane.Group is { } group)
            {
                HandleGroupAttempt(completion.Lane, group, completion.Course, attempt, ready, pending, ref cooldowns, token);
            }
            else
            {
                HandleStandaloneAttempt(completion.Lane, completion.Course, attempt, pending, ref cooldowns, token);
            }
        }
    }

    private void HandleStandaloneAttempt(
        DispatchLane lane,
        CourseRuntime current,
        CourseSelectionAttempt attempt,
        List<Task<MixedCompletion>> pending,
        ref int cooldowns,
        CancellationToken token)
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
            cooldowns++;
        }

        pending.Add(WaitLaneAsync(lane, current, wait, limited, token));
        current.Publish(CourseSelectionState.BackingOff, classification.Reason);
    }

    private void HandleGroupAttempt(
        DispatchLane lane,
        GroupRuntime group,
        CourseRuntime current,
        CourseSelectionAttempt attempt,
        Queue<DispatchLane> ready,
        List<Task<MixedCompletion>> pending,
        ref int cooldowns,
        CancellationToken token)
    {
        var classification = classifier.Classify(attempt);
        var outcome = GroupedCourseSelectionScheduler.ClassifyOutcome(attempt, classification);
        switch (outcome)
        {
            case GroupedOutcome.RateLimited:
            {
                var wait = current.GetDelay(delay, classification, networkError: false);
                cooldowns++;
                pending.Add(WaitLaneAsync(lane, current, wait, limited: true, token));
                current.Publish(CourseSelectionState.BackingOff, classification.Reason);
                return;
            }
            case GroupedOutcome.RetrySame:
            {
                var wait = current.GetDelay(delay, classification, networkError: false);
                pending.Add(WaitLaneAsync(lane, current, wait, limited: false, token));
                current.Publish(CourseSelectionState.BackingOff, classification.Reason);
                return;
            }
            case GroupedOutcome.Succeeded:
            {
                current.ResetBackoff();
                current.Publish(CourseSelectionState.Succeeded, classification.Reason);
                ScheduleGroupStep(lane, current, group.CompleteCurrentAsSucceeded(), ready, pending, token);
                return;
            }
            case GroupedOutcome.Full:
            {
                current.ResetBackoff();
                current.Publish(CourseSelectionState.BackingOff, classification.Reason);
                ScheduleGroupStep(lane, current, group.AdvanceAfterFull(), ready, pending, token);
                return;
            }
            case GroupedOutcome.SkipCourse:
            {
                current.ResetBackoff();
                current.Publish(CourseSelectionState.Failed, classification.Reason);
                ScheduleGroupStep(lane, current, group.RemoveCurrentAndAdvance(), ready, pending, token);
                return;
            }
            case GroupedOutcome.StopGroupDefinitive:
            {
                current.ResetBackoff();
                current.Publish(CourseSelectionState.Failed, classification.Reason);
                group.StopRemaining(
                    GroupedCourseSelectionScheduler.FormatGroupStoppedMessage(group.Name, classification.Reason));
                return;
            }
            case GroupedOutcome.StopGroupAmbiguous:
            {
                current.ResetBackoff();
                var reason = GroupedCourseSelectionScheduler.ResolveAmbiguousReason(attempt, classification);
                current.Publish(
                    CourseSelectionState.Failed,
                    GroupedCourseSelectionScheduler.FormatAmbiguousStopMessage(group.Name, reason));
                group.StopRemaining(
                    GroupedCourseSelectionScheduler.FormatAmbiguousSiblingMessage(group.Name, reason));
                return;
            }
        }
    }

    private void ScheduleGroupStep(
        DispatchLane lane,
        CourseRuntime current,
        GroupStep step,
        Queue<DispatchLane> ready,
        List<Task<MixedCompletion>> pending,
        CancellationToken token)
    {
        switch (step)
        {
            case GroupStep.ContinueNext:
                ready.Enqueue(lane);
                return;
            case GroupStep.WaitFullRound:
                var wait = delay.GetTransientDelay();
                pending.Add(WaitLaneAsync(lane, current, wait, limited: false, token));
                return;
            case GroupStep.Stopped:
                return;
        }
    }

    private static async Task<MixedCompletion> SendLaneAsync(
        DispatchLane lane, CourseRuntime runtime, ICourseSelectionTransport transport, CancellationToken token)
    {
        try
        {
            var attempt = await transport.SendAsync(runtime.Course, token).ConfigureAwait(false);
            return new MixedCompletion(lane, runtime, attempt);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            var error = string.IsNullOrWhiteSpace(exception.Message) ? exception.GetType().Name : exception.Message;
            return new MixedCompletion(lane, runtime, new CourseSelectionAttempt(null, "", Error: error));
        }
    }

    private async Task<MixedCompletion> WaitLaneAsync(
        DispatchLane lane, CourseRuntime runtime, TimeSpan wait, bool limited, CancellationToken token)
    {
        await delay.WaitAsync(wait, token).ConfigureAwait(false);
        return new MixedCompletion(lane, runtime, null, limited);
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

    private sealed record DispatchLane(GroupRuntime? Group, CourseRuntime? Course)
    {
        public CourseRuntime CurrentCourse => Group is not null ? Group.CurrentCourse : Course!;
    }

    private sealed record MixedCompletion(
        DispatchLane Lane, CourseRuntime Course, CourseSelectionAttempt? Attempt, bool SharedCooldown = false);

    private sealed class GroupRuntime(string name, int limit, List<CourseRuntime> remaining)
    {
        private int succeededCount;
        private int cursor;

        public string Name { get; } = name;
        public CourseRuntime CurrentCourse => remaining[cursor];

        public GroupStep CompleteCurrentAsSucceeded()
        {
            succeededCount++;
            remaining.RemoveAt(cursor);
            if (succeededCount >= limit)
            {
                StopAllRemaining(GroupedCourseSelectionScheduler.GroupLimitReachedReason);
                return GroupStep.Stopped;
            }

            if (remaining.Count == 0)
            {
                return GroupStep.Stopped;
            }

            if (cursor >= remaining.Count)
            {
                cursor = 0;
                return GroupStep.WaitFullRound;
            }

            return GroupStep.ContinueNext;
        }

        public GroupStep AdvanceAfterFull()
        {
            cursor++;
            if (cursor >= remaining.Count)
            {
                cursor = 0;
                return GroupStep.WaitFullRound;
            }

            return GroupStep.ContinueNext;
        }

        public GroupStep RemoveCurrentAndAdvance()
        {
            remaining.RemoveAt(cursor);
            if (remaining.Count == 0)
            {
                return GroupStep.Stopped;
            }

            if (cursor >= remaining.Count)
            {
                cursor = 0;
                return GroupStep.WaitFullRound;
            }

            return GroupStep.ContinueNext;
        }

        public void StopRemaining(string reason)
        {
            remaining.RemoveAt(cursor);
            StopAllRemaining(reason);
        }

        private void StopAllRemaining(string reason)
        {
            foreach (var course in remaining)
            {
                if (course.Final is null)
                {
                    course.Publish(CourseSelectionState.Cancelled, reason);
                }
            }

            remaining.Clear();
        }
    }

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

        public void ResetBackoff()
        {
            rateLimits = 0;
            networkFailures = 0;
            unknownCount = 0;
            unknownReason = null;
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
