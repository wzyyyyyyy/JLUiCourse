using System.Collections.Concurrent;
using System.Net;
using iCourse.Models;
using iCourse.Services;

namespace iCourse.Tests.Services;

public sealed class CourseSelectionEngineTask1Tests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task RunAsync_Grouped_StrictlySerialWithinGroupAndAdvancesOnlyOnFull()
    {
        var firstEntered = NewSignal();
        var releaseFirst = NewSignal();
        var siblingFinished = NewSignal();
        var calls = new ConcurrentQueue<string>();

        var transport = new ScriptedTransport(async (course, token) =>
        {
            calls.Enqueue(course.CourseId);
            if (course.CourseId == "A")
            {
                firstEntered.TrySetResult();
                await releaseFirst.Task.WaitAsync(token);
                return CapacityFull();
            }

            if (course.CourseId == "X")
            {
                await firstEntered.Task.WaitAsync(token);
                return Success();
            }

            if (course.CourseId == "B")
            {
                return Success();
            }

            return Success();
        });

        var run = CreateEngine(maxConcurrency: 4).RunAsync(
            [Course("A"), Course("B"), Course("C"), Course("X")],
            transport,
            snapshot =>
            {
                if (snapshot.CourseId == "X" && snapshot.IsFinal)
                {
                    siblingFinished.TrySetResult();
                }
            },
            CancellationToken.None,
            [
                new SelectionGroup("主选组", 1, ["A", "B", "C"]),
                new SelectionGroup("并行组", 1, ["X"])
            ]);

        await firstEntered.Task.WaitAsync(Deadline);
        await siblingFinished.Task.WaitAsync(Deadline);

        Assert.DoesNotContain("B", calls);
        Assert.DoesNotContain("C", calls);

        releaseFirst.TrySetResult();
        var results = await run.WaitAsync(Deadline);

        Assert.Equal(new[] { "A", "B" }, calls.Where(id => id != "X"));
        Assert.Equal(CourseSelectionState.Cancelled, results[0].State);
        Assert.Equal(CourseSelectionState.Succeeded, results[1].State);
        Assert.Equal(CourseSelectionState.Cancelled, results[2].State);
        Assert.Equal(0, results[2].AttemptCount);
        Assert.Equal(CourseSelectionState.Succeeded, results[3].State);
    }

    [Fact]
    public async Task RunAsync_Grouped_AllFullLoopsWithBackoffRegardlessOfScavengeOff()
    {
        var timeline = new ConcurrentQueue<string>();
        var aCalls = 0;
        var bCalls = 0;
        var delay = new RecordingDelay((_, _) =>
        {
            timeline.Enqueue("wait");
            return Task.CompletedTask;
        });
        var transport = new ScriptedTransport((course, _) =>
        {
            timeline.Enqueue($"send:{course.CourseId}");
            if (course.CourseId == "A")
            {
                aCalls++;
                return Task.FromResult(CapacityFull());
            }

            bCalls++;
            return Task.FromResult(bCalls >= 2 ? Success() : CapacityFull());
        });

        var engine = CreateEngine(mode: CourseSelectionMode.Rush, delay: delay);
        var results = await engine.RunAsync(
            [Course("A"), Course("B")],
            transport,
            _ => { },
            CancellationToken.None,
            [new SelectionGroup("G1", 1, ["A", "B"])])
            .WaitAsync(Deadline);

        Assert.Equal(new[] { "send:A", "send:B", "wait", "send:A", "send:B" }, timeline.ToArray());
        Assert.Equal(2, aCalls);
        Assert.Equal(2, bCalls);
        Assert.Single(delay.Waits);
        Assert.Equal(CourseSelectionState.Cancelled, results[0].State);
        Assert.Equal(CourseSelectionState.Succeeded, results[1].State);
    }

    [Fact]
    public async Task RunAsync_Grouped_AllFullLoopsWithBackoffWhenScavengeOn()
    {
        var timeline = new ConcurrentQueue<string>();
        var aCalls = 0;
        var delay = new RecordingDelay((_, _) =>
        {
            timeline.Enqueue("wait");
            return Task.CompletedTask;
        });
        var transport = new ScriptedTransport((course, _) =>
        {
            timeline.Enqueue($"send:{course.CourseId}");
            if (course.CourseId == "A")
            {
                return Task.FromResult(++aCalls >= 2 ? Success() : CapacityFull());
            }

            return Task.FromResult(CapacityFull());
        });

        var engine = CreateEngine(mode: CourseSelectionMode.Scavenge, delay: delay);
        var results = await engine.RunAsync(
            [Course("A"), Course("B")],
            transport,
            _ => { },
            CancellationToken.None,
            [new SelectionGroup("G1", 1, ["A", "B"])])
            .WaitAsync(Deadline);

        Assert.Equal(new[] { "send:A", "send:B", "wait", "send:A" }, timeline.ToArray());
        Assert.Single(delay.Waits);
        Assert.Equal(CourseSelectionState.Succeeded, results[0].State);
        Assert.Equal(CourseSelectionState.Cancelled, results[1].State);
    }

    [Fact]
    public async Task RunAsync_Grouped_SingleCourseFullWaitsBeforeRetry()
    {
        var calls = 0;
        var delay = new RecordingDelay();
        var transport = new ScriptedTransport((_, _) =>
            Task.FromResult(++calls >= 3 ? Success() : CapacityFull()));

        var results = await CreateEngine(mode: CourseSelectionMode.Rush, delay: delay).RunAsync(
            [Course("A")],
            transport,
            _ => { },
            CancellationToken.None,
            [new SelectionGroup("单课组", 1, ["A"])])
            .WaitAsync(Deadline);

        var final = Assert.Single(results);
        Assert.Equal(CourseSelectionState.Succeeded, final.State);
        Assert.Equal(3, final.AttemptCount);
        Assert.Equal(2, delay.Waits.Count);
    }

    [Fact]
    public async Task RunAsync_Grouped_StopsAtLimitWhenLimitIsTwo()
    {
        var calls = new ConcurrentQueue<string>();
        var transport = new ScriptedTransport((course, _) =>
        {
            calls.Enqueue(course.CourseId);
            return Task.FromResult(course.CourseId == "A" ? CapacityFull() : Success());
        });

        var results = await CreateEngine().RunAsync(
            [Course("A"), Course("B"), Course("C"), Course("D")],
            transport,
            _ => { },
            CancellationToken.None,
            [new SelectionGroup("G1", 2, ["A", "B", "C", "D"])])
            .WaitAsync(Deadline);

        Assert.Equal(new[] { "A", "B", "C" }, calls.ToArray());
        Assert.Equal(CourseSelectionState.Cancelled, results[0].State);
        Assert.Equal(CourseSelectionState.Succeeded, results[1].State);
        Assert.Equal(CourseSelectionState.Succeeded, results[2].State);
        Assert.Equal(CourseSelectionState.Cancelled, results[3].State);
        Assert.Equal(0, results[3].AttemptCount);
    }

    [Fact]
    public async Task RunAsync_Grouped_LimitTwoFullRoundResumesFromFirstRemaining()
    {
        var timeline = new ConcurrentQueue<string>();
        var aCalls = 0;
        var delay = new RecordingDelay((_, _) =>
        {
            timeline.Enqueue("wait");
            return Task.CompletedTask;
        });
        var transport = new ScriptedTransport((course, _) =>
        {
            timeline.Enqueue($"send:{course.CourseId}");
            return Task.FromResult(course.CourseId switch
            {
                "A" => ++aCalls >= 2 ? Success() : CapacityFull(),
                "B" => Success(),
                _ => CapacityFull()
            });
        });

        var results = await CreateEngine(mode: CourseSelectionMode.Rush, delay: delay).RunAsync(
            [Course("A"), Course("B"), Course("C")],
            transport,
            _ => { },
            CancellationToken.None,
            [new SelectionGroup("G1", 2, ["A", "B", "C"])])
            .WaitAsync(Deadline);

        Assert.Equal(new[] { "send:A", "send:B", "send:C", "wait", "send:A" }, timeline.ToArray());
        Assert.Single(delay.Waits);
        Assert.Equal(CourseSelectionState.Succeeded, results[0].State);
        Assert.Equal(CourseSelectionState.Succeeded, results[1].State);
        Assert.Equal(CourseSelectionState.Cancelled, results[2].State);
    }

    [Fact]
    public async Task RunAsync_Grouped_ExplicitConflictSkipsToNextChoice()
    {
        var calls = new ConcurrentQueue<string>();
        var transport = new ScriptedTransport((course, _) =>
        {
            calls.Enqueue(course.CourseId);
            return Task.FromResult(course.CourseId == "A"
                ? JsonAttempt("课程时间冲突")
                : Success());
        });

        var results = await CreateEngine().RunAsync(
            [Course("A"), Course("B"), Course("C")],
            transport,
            _ => { },
            CancellationToken.None,
            [new SelectionGroup("G1", 1, ["A", "B", "C"])])
            .WaitAsync(Deadline);

        Assert.Equal(new[] { "A", "B" }, calls.ToArray());
        Assert.Equal(CourseSelectionState.Failed, results[0].State);
        Assert.Equal("课程时间冲突", results[0].LatestResult);
        Assert.Equal(CourseSelectionState.Succeeded, results[1].State);
        Assert.Equal(CourseSelectionState.Cancelled, results[2].State);
        Assert.Equal(0, results[2].AttemptCount);
    }

    [Theory]
    [InlineData("不符合选课条件")]
    [InlineData("无选课资格")]
    [InlineData("已达到学分上限")]
    [InlineData("该课程不可选")]
    public async Task RunAsync_Grouped_CourseSpecificPermanentRejectionsSkipToNextChoice(string reason)
    {
        var calls = new ConcurrentQueue<string>();
        var transport = new ScriptedTransport((course, _) =>
        {
            calls.Enqueue(course.CourseId);
            return Task.FromResult(course.CourseId == "A" ? JsonAttempt(reason) : Success());
        });

        var results = await CreateEngine().RunAsync(
            [Course("A"), Course("B")],
            transport,
            _ => { },
            CancellationToken.None,
            [new SelectionGroup("G1", 1, ["A", "B"])])
            .WaitAsync(Deadline);

        Assert.Equal(new[] { "A", "B" }, calls.ToArray());
        Assert.Equal(CourseSelectionState.Failed, results[0].State);
        Assert.Equal(reason, results[0].LatestResult);
        Assert.Equal(CourseSelectionState.Succeeded, results[1].State);
    }

    [Fact]
    public async Task RunAsync_Grouped_AllConflictsStopGroupCleanly()
    {
        var calls = new ConcurrentQueue<string>();
        var transport = new ScriptedTransport((course, _) =>
        {
            calls.Enqueue(course.CourseId);
            return Task.FromResult(JsonAttempt("时间冲突"));
        });

        var results = await CreateEngine().RunAsync(
            [Course("A"), Course("B")],
            transport,
            _ => { },
            CancellationToken.None,
            [new SelectionGroup("G1", 1, ["A", "B"])])
            .WaitAsync(Deadline);

        Assert.Equal(new[] { "A", "B" }, calls.ToArray());
        Assert.All(results, item =>
        {
            Assert.Equal(CourseSelectionState.Failed, item.State);
            Assert.Equal("时间冲突", item.LatestResult);
        });
    }

    [Theory]
    [InlineData("timeout-status")]
    [InlineData("http-500")]
    [InlineData("http-502")]
    [InlineData("http-503")]
    [InlineData("http-504")]
    [InlineData("transport-timeout")]
    [InlineData("processing")]
    [InlineData("qualification-processing")]
    [InlineData("system-error")]
    [InlineData("unknown-json")]
    [InlineData("unknown-html")]
    [InlineData("empty-body")]
    public async Task RunAsync_Grouped_AmbiguousOutcomeStopsGroupAndPromptsCheckWebsite(string kind)
    {
        var calls = new ConcurrentQueue<string>();
        var transport = new ScriptedTransport((course, _) =>
        {
            calls.Enqueue(course.CourseId);
            if (course.CourseId == "C")
            {
                return Task.FromResult(Success());
            }

            return kind switch
            {
                "timeout-status" => Task.FromResult(new CourseSelectionAttempt(HttpStatusCode.RequestTimeout, "")),
                "http-500" => Task.FromResult(new CourseSelectionAttempt(HttpStatusCode.InternalServerError, "")),
                "http-502" => Task.FromResult(new CourseSelectionAttempt(HttpStatusCode.BadGateway, "<html>502</html>")),
                "http-503" => Task.FromResult(new CourseSelectionAttempt(HttpStatusCode.ServiceUnavailable, "")),
                "http-504" => Task.FromResult(new CourseSelectionAttempt(HttpStatusCode.GatewayTimeout, "")),
                "transport-timeout" => Task.FromException<CourseSelectionAttempt>(new TimeoutException("request timeout")),
                "processing" => Task.FromResult(JsonAttempt("请求处理中")),
                "qualification-processing" => Task.FromResult(JsonAttempt("选课资格处理中")),
                "system-error" => Task.FromResult(JsonAttempt("系统异常")),
                "unknown-json" => Task.FromResult(JsonAttempt("新返回值")),
                "unknown-html" => Task.FromResult(new CourseSelectionAttempt(HttpStatusCode.OK, "<html>gateway error</html>")),
                "empty-body" => Task.FromResult(new CourseSelectionAttempt(HttpStatusCode.OK, "")),
                _ => throw new ArgumentOutOfRangeException(nameof(kind))
            };
        });

        var results = await CreateEngine(maxConcurrency: 2).RunAsync(
            [Course("A"), Course("B"), Course("C")],
            transport,
            _ => { },
            CancellationToken.None,
            [
                new SelectionGroup("待核对组", 1, ["A", "B"]),
                new SelectionGroup("独立组", 1, ["C"])
            ])
            .WaitAsync(Deadline);

        Assert.DoesNotContain("B", calls);
        Assert.Equal(CourseSelectionState.Failed, results[0].State);
        Assert.Contains("结果不明", results[0].LatestResult);
        Assert.Contains("官网", results[0].LatestResult);
        Assert.Contains("核对", results[0].LatestResult);
        Assert.Equal(CourseSelectionState.Cancelled, results[1].State);
        Assert.Equal(0, results[1].AttemptCount);
        Assert.Contains("官网", results[1].LatestResult);
        Assert.Contains("核对", results[1].LatestResult);
        Assert.Equal(CourseSelectionState.Succeeded, results[2].State);
    }

    [Theory]
    [InlineData("http-500-full-json", "服务器暂时不可用 (500)")]
    [InlineData("http-503-full-text", "服务器暂时不可用 (503)")]
    [InlineData("http-500-conflict-json", "服务器暂时不可用 (500)")]
    [InlineData("http-502-full-html", "服务器暂时不可用 (502)")]
    [InlineData("http-408-full-json", "请求超时")]
    [InlineData("http-408-conflict-json", "请求超时")]
    [InlineData("http-200-full-html", "非 JSON 响应")]
    [InlineData("http-200-conflict-html", "非 JSON 响应")]
    [InlineData("http-200-full-plain", "非 JSON 响应")]
    [InlineData("processing-and-full", "处理中")]
    [InlineData("system-error-and-full", "系统异常")]
    [InlineData("code-200-processing", "处理中")]
    [InlineData("transport-error-full", "课容量已满")]
    public async Task RunAsync_Grouped_AmbiguousStatusOrNonJsonWithFullOrConflictTextStopsGroupWithoutAdvancing(
        string kind,
        string expectedReasonFragment)
    {
        var calls = new ConcurrentQueue<string>();
        var transport = new ScriptedTransport((course, _) =>
        {
            calls.Enqueue(course.CourseId);
            if (course.CourseId == "C")
            {
                return Task.FromResult(Success());
            }

            return kind switch
            {
                "http-500-full-json" => Task.FromResult(new CourseSelectionAttempt(HttpStatusCode.InternalServerError, "{\"code\":500,\"msg\":\"课容量已满\"}")),
                "http-503-full-text" => Task.FromResult(new CourseSelectionAttempt(HttpStatusCode.ServiceUnavailable, "课容量已满")),
                "http-500-conflict-json" => Task.FromResult(new CourseSelectionAttempt(HttpStatusCode.InternalServerError, "{\"code\":500,\"msg\":\"课程时间冲突\"}")),
                "http-502-full-html" => Task.FromResult(new CourseSelectionAttempt(HttpStatusCode.BadGateway, "<html><body>课容量已满</body></html>")),
                "http-408-full-json" => Task.FromResult(new CourseSelectionAttempt(HttpStatusCode.RequestTimeout, "{\"code\":500,\"msg\":\"课容量已满\"}")),
                "http-408-conflict-json" => Task.FromResult(new CourseSelectionAttempt(HttpStatusCode.RequestTimeout, "{\"code\":500,\"msg\":\"课程时间冲突\"}")),
                "http-200-full-html" => Task.FromResult(new CourseSelectionAttempt(HttpStatusCode.OK, "<html><body>课容量已满</body></html>")),
                "http-200-conflict-html" => Task.FromResult(new CourseSelectionAttempt(HttpStatusCode.OK, "<html><body>课程时间冲突</body></html>")),
                "http-200-full-plain" => Task.FromResult(new CourseSelectionAttempt(HttpStatusCode.OK, "课容量已满")),
                "processing-and-full" => Task.FromResult(JsonAttempt("请求处理中，课容量已满")),
                "system-error-and-full" => Task.FromResult(JsonAttempt("系统异常，课容量已满")),
                "code-200-processing" => Task.FromResult(new CourseSelectionAttempt(HttpStatusCode.OK, "{\"code\":200,\"msg\":\"已提交，处理中\"}")),
                "transport-error-full" => Task.FromException<CourseSelectionAttempt>(new IOException("课容量已满")),
                _ => throw new ArgumentOutOfRangeException(nameof(kind))
            };
        });

        var results = await CreateEngine(maxConcurrency: 2).RunAsync(
            [Course("A"), Course("B"), Course("C")],
            transport,
            _ => { },
            CancellationToken.None,
            [
                new SelectionGroup("待核对组", 1, ["A", "B"]),
                new SelectionGroup("独立组", 1, ["C"])
            ])
            .WaitAsync(Deadline);

        Assert.DoesNotContain("B", calls);
        Assert.Equal(CourseSelectionState.Failed, results[0].State);
        Assert.Contains("结果不明", results[0].LatestResult);
        Assert.Contains(expectedReasonFragment, results[0].LatestResult);
        Assert.Contains("官网", results[0].LatestResult);
        Assert.Contains("核对", results[0].LatestResult);
        Assert.Equal(CourseSelectionState.Cancelled, results[1].State);
        Assert.Equal(0, results[1].AttemptCount);
        Assert.Contains("官网", results[1].LatestResult);
        Assert.Contains("核对", results[1].LatestResult);
        Assert.Equal(CourseSelectionState.Succeeded, results[2].State);
    }

    [Fact]
    public async Task RunAsync_Grouped_Http429WithHtmlBodyStillTriggersSharedBackoffAndRetriesSameChoice()
    {
        var retryAfter = TimeSpan.FromMinutes(1);
        var blocked = NewSignal();
        var release = NewSignal();
        var calls = new ConcurrentQueue<string>();
        var aCalls = 0;

        var delay = new RecordingDelay((_, token) =>
        {
            blocked.TrySetResult();
            return release.Task.WaitAsync(token);
        });
        var transport = new ScriptedTransport((course, _) =>
        {
            calls.Enqueue(course.CourseId);
            if (course.CourseId == "A1")
            {
                return Task.FromResult(++aCalls == 1
                    ? new CourseSelectionAttempt(HttpStatusCode.TooManyRequests, "<html>429 Too Many Requests</html>", retryAfter)
                    : Success());
            }

            return Task.FromResult(Success());
        });

        var run = CreateEngine(maxConcurrency: 2, delay: delay).RunAsync(
            [Course("A1"), Course("A2"), Course("B1")],
            transport,
            _ => { },
            CancellationToken.None,
            [
                new SelectionGroup("G1", 1, ["A1", "A2"]),
                new SelectionGroup("G2", 1, ["B1"])
            ]);
        try
        {
            await blocked.Task.WaitAsync(Deadline);
            Assert.Equal(new[] { "A1" }, calls.ToArray());
        }
        finally
        {
            release.TrySetResult();
        }

        var results = await run.WaitAsync(Deadline);
        Assert.Equal(new[] { "A1", "B1", "A1" }, calls.ToArray());
        Assert.Equal(CourseSelectionState.Succeeded, results[0].State);
        Assert.Equal(CourseSelectionState.Cancelled, results[1].State);
        Assert.Equal(CourseSelectionState.Succeeded, results[2].State);
    }

    [Theory]
    [InlineData("http-401")]
    [InlineData("http-403")]
    [InlineData("batch-ended")]
    public async Task RunAsync_Grouped_DefinitiveGroupFatalStopsGroup(string kind)
    {
        var calls = new ConcurrentQueue<string>();
        var transport = new ScriptedTransport((course, _) =>
        {
            calls.Enqueue(course.CourseId);
            return Task.FromResult(kind switch
            {
                "http-401" => new CourseSelectionAttempt(HttpStatusCode.Unauthorized, ""),
                "http-403" => new CourseSelectionAttempt(HttpStatusCode.Forbidden, ""),
                "batch-ended" => JsonAttempt("选课批次已结束"),
                _ => throw new ArgumentOutOfRangeException(nameof(kind))
            });
        });

        var results = await CreateEngine().RunAsync(
            [Course("A"), Course("B")],
            transport,
            _ => { },
            CancellationToken.None,
            [new SelectionGroup("G1", 1, ["A", "B"])])
            .WaitAsync(Deadline);

        Assert.Equal(new[] { "A" }, calls.ToArray());
        Assert.Equal(CourseSelectionState.Failed, results[0].State);
        Assert.Equal(CourseSelectionState.Cancelled, results[1].State);
        Assert.Equal(0, results[1].AttemptCount);
    }

    [Fact]
    public async Task RunAsync_Grouped_SystemBusyRetriesSameChoiceWithoutAdvancing()
    {
        var calls = new ConcurrentQueue<string>();
        var delay = new RecordingDelay();
        var transport = new ScriptedTransport((course, _) =>
        {
            calls.Enqueue(course.CourseId);
            return Task.FromResult(calls.Count >= 3 ? Success() : JsonAttempt("系统繁忙"));
        });

        var results = await CreateEngine(delay: delay).RunAsync(
            [Course("A"), Course("B")],
            transport,
            _ => { },
            CancellationToken.None,
            [new SelectionGroup("G1", 1, ["A", "B"])])
            .WaitAsync(Deadline);

        Assert.Equal(new[] { "A", "A", "A" }, calls.ToArray());
        Assert.Equal(2, delay.Waits.Count);
        Assert.Equal(CourseSelectionState.Succeeded, results[0].State);
        Assert.Equal(CourseSelectionState.Cancelled, results[1].State);
        Assert.Equal(0, results[1].AttemptCount);
    }

    [Fact]
    public async Task RunAsync_Grouped_RateLimitTriggersSharedBackoffAndRetriesSameChoice()
    {
        var retryAfter = TimeSpan.FromMinutes(1);
        var blocked = NewSignal();
        var release = NewSignal();
        var calls = new ConcurrentQueue<string>();
        var aCalls = 0;

        var delay = new RecordingDelay((_, token) =>
        {
            blocked.TrySetResult();
            return release.Task.WaitAsync(token);
        });
        var transport = new ScriptedTransport((course, _) =>
        {
            calls.Enqueue(course.CourseId);
            if (course.CourseId == "A1")
            {
                return Task.FromResult(++aCalls == 1 ? Limited(retryAfter) : Success());
            }

            return Task.FromResult(Success());
        });

        var run = CreateEngine(maxConcurrency: 2, delay: delay).RunAsync(
            [Course("A1"), Course("A2"), Course("B1")],
            transport,
            _ => { },
            CancellationToken.None,
            [
                new SelectionGroup("G1", 1, ["A1", "A2"]),
                new SelectionGroup("G2", 1, ["B1"])
            ]);
        try
        {
            await blocked.Task.WaitAsync(Deadline);
            Assert.Equal(new[] { "A1" }, calls.ToArray());
        }
        finally
        {
            release.TrySetResult();
        }

        var results = await run.WaitAsync(Deadline);
        Assert.Equal(retryAfter, Assert.Single(delay.Waits));
        Assert.Equal(new[] { "A1", "B1", "A1" }, calls.ToArray());
        Assert.Equal(CourseSelectionState.Succeeded, results[0].State);
        Assert.Equal(CourseSelectionState.Cancelled, results[1].State);
        Assert.Equal(CourseSelectionState.Succeeded, results[2].State);
    }

    [Fact]
    public async Task RunAsync_Grouped_RateLimitBusinessMessageTriggersSharedBackoff()
    {
        var blocked = NewSignal();
        var release = NewSignal();
        var calls = new ConcurrentQueue<string>();
        var aCalls = 0;

        var delay = new RecordingDelay((_, token) =>
        {
            blocked.TrySetResult();
            return release.Task.WaitAsync(token);
        });
        var transport = new ScriptedTransport((course, _) =>
        {
            calls.Enqueue(course.CourseId);
            if (course.CourseId == "A1")
            {
                return Task.FromResult(++aCalls == 1 ? JsonAttempt("请求过于频繁") : Success());
            }

            return Task.FromResult(Success());
        });

        var run = CreateEngine(maxConcurrency: 2, delay: delay).RunAsync(
            [Course("A1"), Course("A2"), Course("B1")],
            transport,
            _ => { },
            CancellationToken.None,
            [
                new SelectionGroup("G1", 1, ["A1", "A2"]),
                new SelectionGroup("G2", 1, ["B1"])
            ]);
        try
        {
            await blocked.Task.WaitAsync(Deadline);
            Assert.Equal(new[] { "A1" }, calls.ToArray());
        }
        finally
        {
            release.TrySetResult();
        }

        var results = await run.WaitAsync(Deadline);
        Assert.Equal(new[] { "A1", "B1", "A1" }, calls.ToArray());
        Assert.Equal(CourseSelectionState.Succeeded, results[0].State);
        Assert.Equal(CourseSelectionState.Cancelled, results[1].State);
        Assert.Equal(CourseSelectionState.Succeeded, results[2].State);
    }

    [Fact]
    public async Task RunAsync_Grouped_OverlappingRateLimitsHoldAdmissionUntilBothExpire()
    {
        var started = NewSignal();
        var bothWaiting = NewSignal();
        var waits = 0;
        var calls = new ConcurrentQueue<string>();

        var delay = new RecordingDelay((_, token) =>
        {
            if (Interlocked.Increment(ref waits) == 2)
            {
                bothWaiting.TrySetResult();
            }

            return Task.Delay(Timeout.InfiniteTimeSpan, token);
        });
        var transport = new ScriptedTransport(async (course, token) =>
        {
            calls.Enqueue(course.CourseId);
            if (course.CourseId == "B1")
            {
                started.TrySetResult();
            }

            await started.Task.WaitAsync(token);
            return Limited(course.CourseId == "A1" ? TimeSpan.FromMinutes(1) : TimeSpan.FromMinutes(2));
        });

        using var cancellation = new CancellationTokenSource();
        var run = CreateEngine(maxConcurrency: 2, delay: delay).RunAsync(
            [Course("A1"), Course("B1"), Course("C1")],
            transport,
            _ => { },
            cancellation.Token,
            [
                new SelectionGroup("G1", 1, ["A1"]),
                new SelectionGroup("G2", 1, ["B1"]),
                new SelectionGroup("G3", 1, ["C1"])
            ]);
        try
        {
            await bothWaiting.Task.WaitAsync(Deadline);
        }
        finally
        {
            cancellation.Cancel();
        }

        var results = await run.WaitAsync(Deadline);
        Assert.Equal(new[] { "A1", "B1" }, calls.ToArray());
        Assert.Equal(new[] { TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2) }, delay.Waits.OrderBy(t => t));
        Assert.All(results, item => Assert.Equal(CourseSelectionState.Cancelled, item.State));
        Assert.Equal(0, results[2].AttemptCount);
    }

    [Fact]
    public async Task RunAsync_Grouped_ParallelAcrossGroupsRespectsGlobalMaxConcurrency()
    {
        var reachedLimit = NewSignal();
        var release = NewSignal();
        var active = 0;
        var maxActive = 0;
        var activeByGroup = new ConcurrentDictionary<string, int>();
        var maxActiveByGroup = new ConcurrentDictionary<string, int>();

        var courses = new List<Course>();
        var groups = new List<SelectionGroup>();
        var courseToGroup = new Dictionary<string, string>();
        for (var g = 0; g < 6; g++)
        {
            var groupName = $"G{g}";
            var id1 = $"{groupName}-1";
            var id2 = $"{groupName}-2";
            courses.Add(Course(id1));
            courses.Add(Course(id2));
            courseToGroup[id1] = groupName;
            courseToGroup[id2] = groupName;
            groups.Add(new SelectionGroup(groupName, 1, [id1, id2]));
        }

        var transport = new ScriptedTransport(async (course, token) =>
        {
            var groupName = courseToGroup[course.CourseId];
            var currentGlobal = Interlocked.Increment(ref active);
            UpdateMax(ref maxActive, currentGlobal);
            var currentGroup = activeByGroup.AddOrUpdate(groupName, 1, (_, v) => v + 1);
            maxActiveByGroup.AddOrUpdate(groupName, currentGroup, (_, prev) => Math.Max(prev, currentGroup));

            if (currentGlobal == 3)
            {
                reachedLimit.TrySetResult();
            }

            try
            {
                await release.Task.WaitAsync(token);
                return course.CourseId.EndsWith("-1", StringComparison.Ordinal)
                    ? CapacityFull()
                    : Success();
            }
            finally
            {
                activeByGroup.AddOrUpdate(groupName, 0, (_, v) => v - 1);
                Interlocked.Decrement(ref active);
            }
        });

        var run = CreateEngine(maxConcurrency: 3).RunAsync(
            courses, transport, _ => { }, CancellationToken.None, groups);
        await reachedLimit.Task.WaitAsync(Deadline);
        release.TrySetResult();

        var results = await run.WaitAsync(Deadline);
        Assert.Equal(3, maxActive);
        Assert.All(maxActiveByGroup.Values, value => Assert.Equal(1, value));
        Assert.Equal(0, active);
        Assert.Equal(6, results.Count(snapshot => snapshot.State == CourseSelectionState.Succeeded));
    }

    [Fact]
    public async Task RunAsync_Grouped_CancellationStopsInFlightAndWaitsCleanly()
    {
        using var cancellation = new CancellationTokenSource();
        var bothStarted = NewSignal();
        var active = 0;

        var transport = new ScriptedTransport(async (_, token) =>
        {
            if (Interlocked.Increment(ref active) == 2)
            {
                bothStarted.TrySetResult();
            }

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                throw new InvalidOperationException("unreachable");
            }
            finally
            {
                Interlocked.Decrement(ref active);
            }
        });

        var run = CreateEngine(maxConcurrency: 2).RunAsync(
            [Course("A"), Course("B"), Course("C")],
            transport,
            _ => { },
            cancellation.Token,
            [
                new SelectionGroup("G1", 1, ["A"]),
                new SelectionGroup("G2", 1, ["B"]),
                new SelectionGroup("G3", 1, ["C"])
            ]);

        await bothStarted.Task.WaitAsync(Deadline);
        cancellation.Cancel();

        var results = await run.WaitAsync(Deadline);
        Assert.All(results, item => Assert.Equal(CourseSelectionState.Cancelled, item.State));
        Assert.Equal(new[] { 1, 1, 0 }, results.Select(item => item.AttemptCount));
        Assert.Equal(0, active);
    }

    [Fact]
    public async Task RunAsync_Grouped_RunsUngroupedInInputOrderAndIgnoresMissingCourseIds()
    {
        var calls = new ConcurrentQueue<string>();
        var transport = new ScriptedTransport((course, _) =>
        {
            calls.Enqueue(course.CourseId);
            return Task.FromResult(Success());
        });

        var results = await CreateEngine(maxConcurrency: 1).RunAsync(
            [Course("U1"), Course("A"), Course("U2"), Course("U3")],
            transport,
            _ => { },
            CancellationToken.None,
            [new SelectionGroup("G1", 1, ["MISSING", "A"])])
            .WaitAsync(Deadline);

        Assert.Equal(new[] { "A", "U1", "U2", "U3" }, calls.ToArray());
        Assert.All(results, item => Assert.Equal(CourseSelectionState.Succeeded, item.State));
    }

    [Fact]
    public async Task RunAsync_Grouped_UngroupedRushCapacityFullFailsImmediatelyWhileGroupLoops()
    {
        var aCalls = 0;
        var uCalls = 0;
        var delay = new RecordingDelay();
        var transport = new ScriptedTransport((course, _) =>
        {
            if (course.CourseId == "U")
            {
                uCalls++;
                return Task.FromResult(CapacityFull());
            }

            if (course.CourseId == "A")
            {
                return Task.FromResult(++aCalls >= 2 ? Success() : CapacityFull());
            }

            return Task.FromResult(CapacityFull());
        });

        var results = await CreateEngine(mode: CourseSelectionMode.Rush, delay: delay).RunAsync(
            [Course("A"), Course("B"), Course("U")],
            transport,
            _ => { },
            CancellationToken.None,
            [new SelectionGroup("G1", 1, ["A", "B"])])
            .WaitAsync(Deadline);

        Assert.Equal(1, uCalls);
        Assert.Equal(CourseSelectionState.Succeeded, results[0].State);
        Assert.Equal(CourseSelectionState.Cancelled, results[1].State);
        Assert.Equal(CourseSelectionState.Failed, results[2].State);
        Assert.Equal("课容量已满", results[2].LatestResult);
        Assert.Single(delay.Waits);
    }

    [Fact]
    public async Task RunAsync_Grouped_UngroupedTimeout5xxAndUnknownRetryNormallyWithoutStoppingGroup()
    {
        var calls = new ConcurrentDictionary<string, int>();
        var transport = new ScriptedTransport((course, _) =>
        {
            var attempt = calls.AddOrUpdate(course.CourseId, 1, (_, count) => count + 1);
            return course.CourseId switch
            {
                "U_TIMEOUT" => attempt == 1
                    ? Task.FromException<CourseSelectionAttempt>(new TimeoutException("request timeout"))
                    : Task.FromResult(Success()),
                "U_500" => Task.FromResult(attempt == 1
                    ? new CourseSelectionAttempt(HttpStatusCode.InternalServerError, "")
                    : Success()),
                "U_UNKNOWN" => Task.FromResult(JsonAttempt("新返回值")),
                _ => Task.FromResult(Success())
            };
        });

        var results = await CreateEngine(mode: CourseSelectionMode.Rush).RunAsync(
            [Course("A"), Course("B"), Course("U_TIMEOUT"), Course("U_500"), Course("U_UNKNOWN")],
            transport,
            _ => { },
            CancellationToken.None,
            [new SelectionGroup("G1", 1, ["A", "B"])])
            .WaitAsync(Deadline);

        Assert.Equal(CourseSelectionState.Succeeded, results[0].State);
        Assert.Equal(CourseSelectionState.Cancelled, results[1].State);
        Assert.Equal(0, results[1].AttemptCount);
        Assert.Equal(CourseSelectionState.Succeeded, results[2].State);
        Assert.Equal(2, results[2].AttemptCount);
        Assert.Equal(CourseSelectionState.Succeeded, results[3].State);
        Assert.Equal(2, results[3].AttemptCount);
        Assert.Equal(CourseSelectionState.Failed, results[4].State);
        Assert.Equal("新返回值", results[4].LatestResult);
        Assert.Equal(5, results[4].AttemptCount);
    }

    [Fact]
    public async Task RunAsync_Grouped_UngroupedRateLimitBlocksGroupsAndRetries()
    {
        var retryAfter = TimeSpan.FromMinutes(1);
        var blocked = NewSignal();
        var release = NewSignal();
        var calls = new ConcurrentQueue<string>();
        var uCalls = 0;

        var delay = new RecordingDelay((_, token) =>
        {
            blocked.TrySetResult();
            return release.Task.WaitAsync(token);
        });
        var transport = new ScriptedTransport((course, _) =>
        {
            calls.Enqueue(course.CourseId);
            if (course.CourseId == "A")
            {
                return Task.FromResult(CapacityFull());
            }

            if (course.CourseId == "U1")
            {
                return Task.FromResult(++uCalls == 1 ? Limited(retryAfter) : Success());
            }

            return Task.FromResult(Success());
        });

        var run = CreateEngine(maxConcurrency: 2, delay: delay).RunAsync(
            [Course("S"), Course("A"), Course("B"), Course("U1"), Course("U2")],
            transport,
            _ => { },
            CancellationToken.None,
            [
                new SelectionGroup("已满足组", 0, ["S"]),
                new SelectionGroup("G1", 1, ["A", "B"])
            ]);
        try
        {
            await blocked.Task.WaitAsync(Deadline);
            Assert.Equal(new[] { "A", "U1" }, calls.ToArray());
        }
        finally
        {
            release.TrySetResult();
        }

        var results = await run.WaitAsync(Deadline);
        Assert.Equal(retryAfter, Assert.Single(delay.Waits));
        Assert.Equal(new[] { "A", "U1", "U2", "B", "U1" }, calls.ToArray());
        Assert.Equal(CourseSelectionState.Cancelled, results[0].State);
        Assert.Equal(0, results[0].AttemptCount);
        Assert.Equal(CourseSelectionState.Cancelled, results[1].State);
        Assert.Equal(CourseSelectionState.Succeeded, results[2].State);
        Assert.Equal(CourseSelectionState.Succeeded, results[3].State);
        Assert.Equal(CourseSelectionState.Succeeded, results[4].State);
    }

    [Fact]
    public async Task RunAsync_Grouped_GroupRateLimitBlocksUngroupedAndSharesConcurrency()
    {
        var retryAfter = TimeSpan.FromMinutes(1);
        var blocked = NewSignal();
        var release = NewSignal();
        var calls = new ConcurrentQueue<string>();
        var aCalls = 0;

        var delay = new RecordingDelay((_, token) =>
        {
            blocked.TrySetResult();
            return release.Task.WaitAsync(token);
        });
        var transport = new ScriptedTransport((course, _) =>
        {
            calls.Enqueue(course.CourseId);
            if (course.CourseId == "A")
            {
                return Task.FromResult(++aCalls == 1 ? Limited(retryAfter) : Success());
            }

            return Task.FromResult(Success());
        });

        var run = CreateEngine(maxConcurrency: 2, delay: delay).RunAsync(
            [Course("A"), Course("U1"), Course("U2")],
            transport,
            _ => { },
            CancellationToken.None,
            [new SelectionGroup("G1", 1, ["A"])]);
        try
        {
            await blocked.Task.WaitAsync(Deadline);
            Assert.Equal(new[] { "A" }, calls.ToArray());
        }
        finally
        {
            release.TrySetResult();
        }

        var results = await run.WaitAsync(Deadline);
        Assert.Equal(new[] { "A", "U1", "U2", "A" }, calls.ToArray());
        Assert.All(results, item => Assert.Equal(CourseSelectionState.Succeeded, item.State));
    }

    [Fact]
    public async Task RunAsync_Grouped_GroupsAndUngroupedShareGlobalMaxConcurrency()
    {
        var reachedLimit = NewSignal();
        var release = NewSignal();
        var active = 0;
        var maxActive = 0;
        var transport = new ScriptedTransport(async (_, token) =>
        {
            var current = Interlocked.Increment(ref active);
            UpdateMax(ref maxActive, current);
            if (current == 2)
            {
                reachedLimit.TrySetResult();
            }

            try
            {
                await release.Task.WaitAsync(token);
                return Success();
            }
            finally
            {
                Interlocked.Decrement(ref active);
            }
        });

        var run = CreateEngine(maxConcurrency: 2).RunAsync(
            [Course("A"), Course("U1"), Course("U2")],
            transport,
            _ => { },
            CancellationToken.None,
            [
                new SelectionGroup("G1", 1, ["A"])
            ]);
        await reachedLimit.Task.WaitAsync(Deadline);
        release.TrySetResult();

        var results = await run.WaitAsync(Deadline);
        Assert.Equal(2, maxActive);
        Assert.Equal(0, active);
        Assert.All(results, item => Assert.Equal(CourseSelectionState.Succeeded, item.State));
    }

    [Fact]
    public async Task RunAsync_Grouped_SatisfiedGroupMemberDoesNotLeakAsUngrouped()
    {
        var calls = new ConcurrentQueue<string>();
        var transport = new ScriptedTransport((course, _) =>
        {
            calls.Enqueue(course.CourseId);
            return Task.FromResult(Success());
        });

        var results = await CreateEngine().RunAsync(
            [Course("S"), Course("U")],
            transport,
            _ => { },
            CancellationToken.None,
            [new SelectionGroup("已满足组", 0, ["S"])])
            .WaitAsync(Deadline);

        Assert.Equal(new[] { "U" }, calls.ToArray());
        Assert.Equal(CourseSelectionState.Cancelled, results[0].State);
        Assert.Equal(0, results[0].AttemptCount);
        Assert.Equal(GroupedCourseSelectionScheduler.GroupLimitReachedReason, results[0].LatestResult);
        Assert.Equal(CourseSelectionState.Succeeded, results[1].State);
    }

    [Fact]
    public async Task RunAsync_Grouped_LimitZeroOrNegativeSendsNothing()
    {
        var transport = new ScriptedTransport((_, _) => throw new InvalidOperationException("must not be called"));

        var results = await CreateEngine().RunAsync(
            [Course("A")],
            transport,
            _ => { },
            CancellationToken.None,
            [new SelectionGroup("G0", 0, ["A"])])
            .WaitAsync(Deadline);

        var final = Assert.Single(results);
        Assert.Equal(CourseSelectionState.Cancelled, final.State);
        Assert.Equal(0, final.AttemptCount);
    }

    [Fact]
    public async Task RunAsync_Grouped_DuplicateCourseAcrossGroupsThrows()
    {
        var transport = new ScriptedTransport((_, _) => Task.FromResult(Success()));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            CreateEngine().RunAsync(
                [Course("A")],
                transport,
                _ => { },
                CancellationToken.None,
                [
                    new SelectionGroup("G1", 1, ["A"]),
                    new SelectionGroup("G2", 1, ["A"])
                ]));
    }

    [Fact]
    public async Task RunAsync_Grouped_DuplicateCourseIdsWithinSameGroupDeduplicated()
    {
        var calls = new ConcurrentQueue<string>();
        var transport = new ScriptedTransport((course, _) =>
        {
            calls.Enqueue(course.CourseId);
            return Task.FromResult(course.CourseId == "A" ? CapacityFull() : Success());
        });

        var results = await CreateEngine().RunAsync(
            [Course("A"), Course("B")],
            transport,
            _ => { },
            CancellationToken.None,
            [new SelectionGroup("G1", 1, ["A", "A", "B"])])
            .WaitAsync(Deadline);

        Assert.Equal(new[] { "A", "B" }, calls.ToArray());
        Assert.Equal(CourseSelectionState.Cancelled, results[0].State);
        Assert.Equal(CourseSelectionState.Succeeded, results[1].State);
    }

    [Fact]
    public async Task RunAsync_NullOrEmptyGroupsPreservesOriginalLogic()
    {
        foreach (IReadOnlyList<SelectionGroup>? groups in new IReadOnlyList<SelectionGroup>?[] { null, [] })
        {
            var calls = 0;
            var transport = new ScriptedTransport((_, _) =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult(CapacityFull());
            });

            var results = await CreateEngine(mode: CourseSelectionMode.Rush).RunAsync(
                [Course("A")],
                transport,
                _ => { },
                CancellationToken.None,
                groups)
                .WaitAsync(Deadline);

            var final = Assert.Single(results);
            Assert.Equal(1, calls);
            Assert.Equal(CourseSelectionState.Failed, final.State);
            Assert.Equal("课容量已满", final.LatestResult);
        }
    }

    [Fact]
    public async Task RunAsync_Grouped_ProgressFaultCancelsSiblingGroupsAndRethrows()
    {
        var expected = new InvalidOperationException("progress failed");
        var active = 0;
        var progressCalls = 0;
        var transport = new ScriptedTransport(async (_, token) =>
        {
            Interlocked.Increment(ref active);
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                throw new InvalidOperationException("unreachable");
            }
            finally
            {
                Interlocked.Decrement(ref active);
            }
        });

        var fault = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateEngine(maxConcurrency: 2).RunAsync(
                    [Course("A"), Course("B")],
                    transport,
                    _ =>
                    {
                        if (Interlocked.Increment(ref progressCalls) == 2)
                        {
                            throw expected;
                        }
                    },
                    CancellationToken.None,
                    [
                        new SelectionGroup("G1", 1, ["A"]),
                        new SelectionGroup("G2", 1, ["B"])
                    ])
                .WaitAsync(Deadline));

        Assert.Same(expected, fault);
        Assert.Equal(0, active);
    }

    [Fact]
    public async Task RunAsync_Grouped_SnapshotsHaveStrictlyIncreasingVersionsAndFinalLast()
    {
        var events = new ConcurrentQueue<CourseSelectionSnapshot>();
        var aCalls = 0;
        var transport = new ScriptedTransport((course, _) =>
        {
            if (course.CourseId == "A")
            {
                return Task.FromResult(++aCalls >= 2 ? Success() : CapacityFull());
            }

            return Task.FromResult(CapacityFull());
        });

        var results = await CreateEngine(mode: CourseSelectionMode.Rush).RunAsync(
            [Course("A"), Course("B")],
            transport,
            events.Enqueue,
            CancellationToken.None,
            [new SelectionGroup("G1", 1, ["A", "B"])])
            .WaitAsync(Deadline);

        foreach (var final in results)
        {
            var published = events.Where(e => e.CourseId == final.CourseId).ToArray();
            Assert.Equal(final, published[^1]);
            Assert.True(published[^1].IsFinal);
            Assert.All(published[..^1], item => Assert.False(item.IsFinal));
            Assert.True(published.Zip(published.Skip(1), (l, r) => l.Version < r.Version).All(ok => ok));
            Assert.True(published.Zip(published.Skip(1), (l, r) => l.AttemptCount <= r.AttemptCount).All(ok => ok));
        }
    }

    private static CourseSelectionEngine CreateEngine(
        CourseSelectionMode mode = CourseSelectionMode.Rush,
        int maxConcurrency = 20,
        ICourseSelectionDelay? delay = null) =>
        new(
            new CourseSelectionResponseClassifier(new CourseSelectionModeState { Mode = mode }),
            delay ?? new ImmediateDelay(),
            new CourseSelectionOptions(1, maxConcurrency, 5));

    private static Course Course(string id) => new()
    {
        CourseId = id,
        Name = $"课程{id}"
    };

    private static CourseSelectionAttempt Success() =>
        new(HttpStatusCode.OK, "{\"code\":200,\"msg\":\"选课成功\"}");

    private static CourseSelectionAttempt CapacityFull() =>
        new(HttpStatusCode.OK, "{\"code\":500,\"msg\":\"课容量已满\"}");

    private static CourseSelectionAttempt JsonAttempt(string message) =>
        new(HttpStatusCode.OK, $"{{\"code\":500,\"msg\":\"{message}\"}}");

    private static CourseSelectionAttempt Limited(TimeSpan? retryAfter = null) =>
        new(HttpStatusCode.TooManyRequests, "", retryAfter);

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static void UpdateMax(ref int target, int value)
    {
        int observed;
        do
        {
            observed = target;
            if (observed >= value)
            {
                return;
            }
        }
        while (Interlocked.CompareExchange(ref target, value, observed) != observed);
    }

    private sealed class ImmediateDelay : ICourseSelectionDelay
    {
        public TimeSpan GetTransientDelay() => TimeSpan.Zero;

        public TimeSpan GetNetworkDelay(int failureCount) => TimeSpan.Zero;

        public TimeSpan GetRateLimitDelay(TimeSpan? retryAfter, int failureCount) =>
            retryAfter ?? TimeSpan.Zero;

        public Task WaitAsync(TimeSpan delay, CancellationToken token) =>
            Task.Delay(TimeSpan.Zero, token);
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

    private sealed class ScriptedTransport(
        Func<Course, CancellationToken, Task<CourseSelectionAttempt>> handler)
        : ICourseSelectionTransport
    {
        public Task<CourseSelectionAttempt> SendAsync(Course course, CancellationToken token) =>
            handler(course, token);
    }
}
