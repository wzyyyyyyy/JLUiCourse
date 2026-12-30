using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Web;
using CommunityToolkit.Mvvm.Messaging;
using iCourse.Helpers;
using iCourse.Messages;
using iCourse.Models;
using iCourse.Services;
using iCourse.Tests.Fakes;

namespace iCourse.Tests.Helpers;

public sealed class Task4WithdrawalApiTests
{
    [Fact]
    public async Task GetEnrolledAsync_PostsWithoutParamsAndParsesRequiredFields()
    {
        const string body = """
            {
              "code": 200,
              "data": [
                {
                  "JXBID": " JXB-001 ",
                  "KCM": "高等数学",
                  "SKJS": "张老师",
                  "teachingClassType": "XGKC",
                  "secretVal": "old-secret-1",
                  "YPSJDD": "周一 1-2节 逸夫楼101",
                  "XQ": "中心校区"
                }
              ]
            }
            """;
        var handler = new RecordingHandler(_ => JsonResponse(body));
        using var fixture = CreateFixture(handler);

        var courses = await fixture.Api.GetEnrolledAsync();

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("/xsxk/elective/select", request.Path);
        Assert.True(string.IsNullOrEmpty(request.Body));

        var course = Assert.Single(courses);
        Assert.Equal("JXB-001", course.CourseId);
        Assert.Equal("高等数学", course.Name);
        Assert.Equal("张老师", course.TeacherName);
        Assert.Equal("XGKC", course.TeachingClassType);
        Assert.Equal("old-secret-1", course.SecretVal);
        Assert.Equal("周一 1-2节 逸夫楼101", course.ClassLocation);
        Assert.Equal("中心校区", course.Campus);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "")]
    [InlineData(HttpStatusCode.OK, "{\"code\":401,\"msg\":\"未登录\"}")]
    [InlineData(HttpStatusCode.OK, "{\"code\":500,\"msg\":\"登录已过期\"}")]
    [InlineData(HttpStatusCode.OK, "<form><input type='password' name='login'></form>")]
    public async Task GetEnrolledAsync_ExpiredSessionExpiresWithoutLeakingRawBody(HttpStatusCode status, string body)
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(status) { Content = new StringContent(body) });
        using var fixture = CreateFixture(handler);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Api.GetEnrolledAsync());

        Assert.Contains("登录", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("<form", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Single(fixture.Expired);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("not-json")]
    [InlineData("<html><body>secret-html</body></html>")]
    [InlineData("{\"code\":500,\"msg\":\"secret-reason\"}")]
    [InlineData("{\"code\":200,\"data\":{}}")]
    public async Task GetEnrolledAsync_InvalidResponseThrowsSafeExceptionAndDoesNotRetry(string body)
    {
        var handler = new RecordingHandler(_ => JsonResponse(body));
        using var fixture = CreateFixture(handler);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Api.GetEnrolledAsync());

        Assert.Contains("官网核对", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task WithdrawAsync_ValidCourse_RequeriesUsesFreshSecretInvalidatesCacheAndReturnsChineseMessage()
    {
        var selectCalls = 0;
        var handler = new RecordingHandler(req =>
        {
            if (req.Path == "/xsxk/elective/select")
            {
                selectCalls++;
                var secret = selectCalls == 1 ? "stale-secret" : "fresh-secret-xyz";
                return JsonResponse($$"""
                    {
                      "code": 200,
                      "data": [
                        {
                          "JXBID": "JXB-100",
                          "KCM": "大学物理",
                          "SKJS": "李老师",
                          "teachingClassType": "TJKC",
                          "secretVal": "{{secret}}"
                        }
                      ]
                    }
                    """);
            }

            if (req.Path == "/xsxk/elective/clazz/del")
            {
                return JsonResponse("""{"code":200,"msg":"退课成功"}""");
            }

            throw new InvalidOperationException($"Unexpected path {req.Path}");
        });

        using var fixture = CreateFixture(handler);
        var loaded = await fixture.Api.GetEnrolledAsync();
        var course = Assert.Single(loaded);
        var beforeGeneration = GetCacheGeneration(fixture.Api);

        var message = await fixture.Api.WithdrawAsync(course);

        Assert.Contains("已退课", message, StringComparison.Ordinal);
        Assert.Contains("大学物理", message, StringComparison.Ordinal);
        Assert.Contains("JXB-100", message, StringComparison.Ordinal);
        Assert.Equal(beforeGeneration + 1, GetCacheGeneration(fixture.Api));

        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal("/xsxk/elective/select", handler.Requests[0].Path);
        Assert.Equal("/xsxk/elective/select", handler.Requests[1].Path);
        var del = handler.Requests[2];
        Assert.Equal(HttpMethod.Post, del.Method);
        Assert.Equal("/xsxk/elective/clazz/del", del.Path);

        var form = ParseForm(del.Body);
        Assert.Equal("TJKC", form["clazzType"]);
        Assert.Equal("JXB-100", form["clazzId"]);
        Assert.Equal("fresh-secret-xyz", form["secretVal"]);
        Assert.Equal("yxkcyx", form["source"]);

        // Reusing the same loaded Course instance after success must be rejected without extra HTTP requests.
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Api.WithdrawAsync(course));
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task WithdrawAsync_RejectsUntrackedMutatedOtherBatchAndOtherSessionCourses()
    {
        var handler = new RecordingHandler(_ => JsonResponse("""
            {
              "code": 200,
              "data": [
                {
                  "JXBID": "JXB-1",
                  "KCM": "课程A",
                  "SKJS": "老师A",
                  "teachingClassType": "XGKC",
                  "secretVal": "sec-1"
                }
              ]
            }
            """));
        using var fixture = CreateFixture(handler);
        var loaded = await fixture.Api.GetEnrolledAsync();
        var original = Assert.Single(loaded);

        // 1. Freshly constructed object with identical values must be rejected.
        var forged = new Course
        {
            CourseId = original.CourseId,
            Name = original.Name,
            TeacherName = original.TeacherName,
            TeachingClassType = original.TeachingClassType,
            SecretVal = original.SecretVal
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Api.WithdrawAsync(forged));

        // 2. Mutated TeachingClassType must be rejected.
        original.TeachingClassType = "OTHER";
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Api.WithdrawAsync(original));
        original.TeachingClassType = "XGKC";

        // 3. Batch change invalidates previously loaded object.
        SetPrivateField(fixture.Api, "batch", new BatchInfo { batchId = "batch-2" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Api.WithdrawAsync(original));

        // 4. Token/session change invalidates previously loaded object.
        SetPrivateField(fixture.Api, "batch", new BatchInfo { batchId = "batch" });
        SetPrivateField(fixture.Api, "token", "new-session-token");
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Api.WithdrawAsync(original));

        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""[{"JXBID":"JXB-1","KCM":"A","SKJS":"T","teachingClassType":"XGKC","secretVal":"s1"},{"JXBID":"JXB-1","KCM":"A","SKJS":"T","teachingClassType":"XGKC","secretVal":"s2"}]""")]
    [InlineData("""[{"JXBID":"JXB-1","KCM":"A","SKJS":"T","teachingClassType":"OTHER","secretVal":"s1"}]""")]
    [InlineData("""[{"JXBID":"JXB-1","KCM":"A","SKJS":"T","teachingClassType":"XGKC","secretVal":""}]""")]
    [InlineData("""[{"JXBID":"JXB-1","KCM":"A","SKJS":"T","teachingClassType":"","secretVal":"s1"}]""")]
    public async Task WithdrawAsync_RequeryMismatchMissingOrDuplicateNeverPostsDelete(string freshDataArray)
    {
        var selectCalls = 0;
        var handler = new RecordingHandler(req =>
        {
            if (req.Path == "/xsxk/elective/select")
            {
                selectCalls++;
                return selectCalls == 1
                    ? JsonResponse("""{"code":200,"data":[{"JXBID":"JXB-1","KCM":"A","SKJS":"T","teachingClassType":"XGKC","secretVal":"s0"}]}""")
                    : JsonResponse($$"""{"code":200,"data":{{freshDataArray}}}""");
            }

            throw new InvalidOperationException("clazz/del must not be called");
        });

        using var fixture = CreateFixture(handler);
        var course = Assert.Single(await fixture.Api.GetEnrolledAsync());

        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Api.WithdrawAsync(course));
        Assert.DoesNotContain(handler.Requests, r => r.Path == "/xsxk/elective/clazz/del");
    }

    [Fact]
    public async Task WithdrawAsync_InitialDuplicateOrMissingFieldIsRejectedWithoutRequeryOrDelete()
    {
        var handler = new RecordingHandler(_ => JsonResponse("""
            {
              "code": 200,
              "data": [
                {"JXBID":"DUP-1","KCM":"A","SKJS":"T","teachingClassType":"XGKC","secretVal":"s1"},
                {"JXBID":"DUP-1","KCM":"A","SKJS":"T","teachingClassType":"XGKC","secretVal":"s2"},
                {"JXBID":"NOSEC","KCM":"B","SKJS":"T","teachingClassType":"XGKC","secretVal":""}
              ]
            }
            """));
        using var fixture = CreateFixture(handler);
        var courses = await fixture.Api.GetEnrolledAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Api.WithdrawAsync(courses[0]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Api.WithdrawAsync(courses[2]));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task WithdrawAsync_MissingKcmIsStillDisplayedButRejectedWithoutRequeryOrDelete()
    {
        var handler = new RecordingHandler(_ => JsonResponse("""
            {
              "code": 200,
              "data": [
                {"JXBID":"NO-KCM","SKJS":"王老师","teachingClassType":"XGKC","secretVal":"s-no-kcm","YPSJDD":"周二 3-4节"},
                {"JXBID":"BLANK-KCM","KCM":"   ","SKJS":"赵老师","teachingClassType":"XGKC","secretVal":"s-blank-kcm","YPSJDD":"周三 1-2节"}
              ]
            }
            """));
        using var fixture = CreateFixture(handler);

        var courses = await fixture.Api.GetEnrolledAsync();

        Assert.Equal(2, courses.Count);
        Assert.Equal("NO-KCM", courses[0].CourseId);
        Assert.Equal("BLANK-KCM", courses[1].CourseId);

        var missingError = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Api.WithdrawAsync(courses[0]));
        var blankError = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Api.WithdrawAsync(courses[1]));

        Assert.Contains("KCM", missingError.Message, StringComparison.Ordinal);
        Assert.Contains("官网核对", missingError.Message, StringComparison.Ordinal);
        Assert.Contains("KCM", blankError.Message, StringComparison.Ordinal);
        Assert.Contains("官网核对", blankError.Message, StringComparison.Ordinal);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("""[{"JXBID":"JXB-1","SKJS":"张老师","teachingClassType":"XGKC","secretVal":"s1","YPSJDD":"周一 1-2节"}]""")]
    [InlineData("""[{"JXBID":"JXB-1","KCM":"   ","SKJS":"张老师","teachingClassType":"XGKC","secretVal":"s1","YPSJDD":"周一 1-2节"}]""")]
    [InlineData("""[{"JXBID":"JXB-1","KCM":"线性代数","SKJS":"张老师","teachingClassType":"XGKC","secretVal":"s1","YPSJDD":"周一 1-2节"}]""")]
    [InlineData("""[{"JXBID":"JXB-1","KCM":"高等数学","SKJS":"李老师","teachingClassType":"XGKC","secretVal":"s1","YPSJDD":"周一 1-2节"}]""")]
    [InlineData("""[{"JXBID":"JXB-1","KCM":"高等数学","SKJS":"张老师","teachingClassType":"XGKC","secretVal":"s1","YPSJDD":"周四 5-6节"}]""")]
    public async Task WithdrawAsync_RequeryChangedNameTeacherScheduleOrMissingKcmNeverPostsDelete(string freshDataArray)
    {
        var selectCalls = 0;
        var handler = new RecordingHandler(req =>
        {
            if (req.Path == "/xsxk/elective/select")
            {
                selectCalls++;
                return selectCalls == 1
                    ? JsonResponse("""{"code":200,"data":[{"JXBID":"JXB-1","KCM":"高等数学","SKJS":"张老师","teachingClassType":"XGKC","secretVal":"s0","YPSJDD":"周一 1-2节"}]}""")
                    : JsonResponse($$"""{"code":200,"data":{{freshDataArray}}}""");
            }

            throw new InvalidOperationException("clazz/del must not be called");
        });

        using var fixture = CreateFixture(handler);
        var course = Assert.Single(await fixture.Api.GetEnrolledAsync());

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Api.WithdrawAsync(course));
        Assert.Contains("官网核对", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(handler.Requests, r => r.Path == "/xsxk/elective/clazz/del");
    }

    [Fact]
    public async Task WithdrawAsync_MutatedNameTeacherOrScheduleIsRejectedWithoutRequeryOrDelete()
    {
        var handler = new RecordingHandler(_ => JsonResponse("""
            {"code":200,"data":[{"JXBID":"JXB-1","KCM":"高等数学","SKJS":"张老师","teachingClassType":"XGKC","secretVal":"s0","YPSJDD":"周一 1-2节"}]}
            """));
        using var fixture = CreateFixture(handler);
        var course = Assert.Single(await fixture.Api.GetEnrolledAsync());

        course.Name = "被修改的课程";
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Api.WithdrawAsync(course));
        course.Name = "高等数学";

        course.TeacherName = "被修改的教师";
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Api.WithdrawAsync(course));
        course.TeacherName = "张老师";

        course.ClassLocation = "周五 7-8节";
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Api.WithdrawAsync(course));

        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task WithdrawAsync_MutexPreventsConcurrentSelectionOrWithdrawal()
    {
        var handler = new RecordingHandler(_ => JsonResponse("""
            {"code":200,"data":[{"JXBID":"JXB-9","KCM":"C","SKJS":"T","teachingClassType":"XGKC","secretVal":"s9"}]}
            """));
        using var fixture = CreateFixture(handler);
        var course = Assert.Single(await fixture.Api.GetEnrolledAsync());

        var guard = (CourseSelectionRunGuard)GetPrivateField(fixture.Api, "runGuard")!;
        Assert.True(guard.TryBegin(out _));
        try
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Api.WithdrawAsync(course));
            Assert.Contains("正在进行", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            guard.Complete();
        }

        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "server-secret-500")]
    [InlineData(HttpStatusCode.OK, "{\"code\":500,\"msg\":\"bad secretVal=fresh-secret-99\"}")]
    [InlineData(HttpStatusCode.OK, "{\"code\":200,\"data\":false}")]
    [InlineData(HttpStatusCode.OK, "{\"code\":200,\"msg\":\"退课失败\"}")]
    [InlineData(HttpStatusCode.OK, "{\"msg\":\"missing-code\"}")]
    [InlineData(HttpStatusCode.OK, "<html>502 Bad Gateway</html>")]
    [InlineData(HttpStatusCode.OK, "not-json")]
    public async Task WithdrawAsync_FailureOrAmbiguousResponseNeverRetriesOrLeaksOrInvalidatesCache(
        HttpStatusCode status, string delBody)
    {
        var handler = new RecordingHandler(req =>
        {
            if (req.Path == "/xsxk/elective/select")
            {
                return JsonResponse("""
                    {"code":200,"data":[{"JXBID":"JXB-7","KCM":"D","SKJS":"T","teachingClassType":"XGKC","secretVal":"fresh-secret-99"}]}
                    """);
            }

            return new HttpResponseMessage(status) { Content = new StringContent(delBody) };
        });

        using var fixture = CreateFixture(handler);
        var course = Assert.Single(await fixture.Api.GetEnrolledAsync());
        var beforeGeneration = GetCacheGeneration(fixture.Api);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Api.WithdrawAsync(course));

        Assert.Contains("官网核对", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("fresh-secret-99", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("server-secret-500", error.Message, StringComparison.Ordinal);
        Assert.Single(handler.Requests, r => r.Path == "/xsxk/elective/clazz/del");
        Assert.Equal(beforeGeneration, GetCacheGeneration(fixture.Api));

        // After an uncertain delete attempt, the same loaded object cannot be resubmitted.
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Api.WithdrawAsync(course));
        Assert.Single(handler.Requests, r => r.Path == "/xsxk/elective/clazz/del");
    }

    [Fact]
    public async Task WithdrawAsync_BoundedTimeoutCancelsSingleAttemptWithoutRetry()
    {
        var handler = new RecordingHandler(async (req, ct) =>
        {
            if (req.Path == "/xsxk/elective/select")
            {
                return JsonResponse("""
                    {"code":200,"data":[{"JXBID":"JXB-T","KCM":"超时课","SKJS":"T","teachingClassType":"XGKC","secretVal":"sec-t"}]}
                    """);
            }

            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return JsonResponse("""{"code":200}""");
        });

        using var fixture = CreateFixture(handler, TimeSpan.FromSeconds(10));
        fixture.Api.WithdrawalTimeout = TimeSpan.FromMilliseconds(150);
        var course = Assert.Single(await fixture.Api.GetEnrolledAsync());

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Api.WithdrawAsync(course))
            .WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Contains("超时", error.Message, StringComparison.Ordinal);
        Assert.Contains("官网核对", error.Message, StringComparison.Ordinal);
        Assert.Single(handler.Requests, r => r.Path == "/xsxk/elective/clazz/del");
    }

    private static ApiFixture CreateFixture(HttpMessageHandler handler, TimeSpan? httpTimeout = null)
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "Logs"));
        var paths = new FakeAppPaths(root);
        var logger = new Logger(paths);
        logger.Initialize();
        var messenger = new StrongReferenceMessenger();
        var credentials = new UserCredentials(paths);
        var api = new JLUiCourseApi(
            logger,
            credentials,
            new FakeDialogService(),
            new FakeAppLifetime(),
            new CourseSelectionEngine(
                new CourseSelectionResponseClassifier(),
                new AggressiveCourseSelectionDelay(),
                new CourseSelectionOptions()),
            messenger);
        var http = new Http(httpTimeout ?? TimeSpan.FromSeconds(5), logger, handler);
        SetPrivateField(api, "client", http);
        SetPrivateField(api, "token", "test-token");
        SetPrivateField(api, "batch", new BatchInfo { batchId = "batch" });
        return new ApiFixture(api, http, logger, messenger);
    }

    private static long GetCacheGeneration(JLUiCourseApi api) =>
        (long)GetPrivateField(api, "cacheGeneration")!;

    private static object? GetPrivateField(JLUiCourseApi api, string name)
    {
        var field = typeof(JLUiCourseApi).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Missing field {name}.");
        return field.GetValue(api);
    }

    private static void SetPrivateField<T>(JLUiCourseApi api, string name, T value)
    {
        var field = typeof(JLUiCourseApi).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Missing field {name}.");
        field.SetValue(api, value);
    }

    private static Dictionary<string, string> ParseForm(string body)
    {
        var query = HttpUtility.ParseQueryString(body);
        return query.AllKeys
            .Where(key => key is not null)
            .ToDictionary(key => key!, key => query[key] ?? string.Empty, StringComparer.Ordinal);
    }

    private static HttpResponseMessage JsonResponse(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private sealed record RecordedRequest(HttpMethod Method, string Path, string Body);

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly Func<RecordedRequest, CancellationToken, Task<HttpResponseMessage>> responder;

        public RecordingHandler(Func<RecordedRequest, HttpResponseMessage> syncResponder)
            : this((req, _) => Task.FromResult(syncResponder(req)))
        {
        }

        public RecordingHandler(Func<RecordedRequest, CancellationToken, Task<HttpResponseMessage>> responder)
        {
            this.responder = responder;
        }

        public List<RecordedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            var recorded = new RecordedRequest(request.Method, request.RequestUri?.AbsolutePath ?? string.Empty, body);
            lock (Requests)
            {
                Requests.Add(recorded);
            }

            return await responder(recorded, cancellationToken);
        }
    }

    private sealed class ApiFixture : IDisposable
    {
        private readonly object recipient = new();
        private readonly Http http;
        private readonly Logger logger;
        private readonly IMessenger messenger;

        public ApiFixture(JLUiCourseApi api, Http http, Logger logger, IMessenger messenger)
        {
            Api = api;
            this.http = http;
            this.logger = logger;
            this.messenger = messenger;
            messenger.Register<SessionExpiredMessage>(recipient, (_, message) => Expired.Enqueue(message));
        }

        public JLUiCourseApi Api { get; }
        public ConcurrentQueue<SessionExpiredMessage> Expired { get; } = new();

        public void Dispose()
        {
            messenger.UnregisterAll(recipient);
            http.Dispose();
            logger.Dispose();
        }
    }

    private sealed class FakeDialogService : IDialogService
    {
        public Task ShowMessageAsync(string title, string message) => Task.CompletedTask;
        public Task<string?> ShowCaptchaAsync(string base64Image) => Task.FromResult<string?>(null);
        public Task<BatchInfo?> SelectBatchAsync(IReadOnlyList<BatchInfo> batches) => Task.FromResult<BatchInfo?>(null);
        public Task ShowQueryCoursesAsync() => Task.CompletedTask;
    }

    private sealed class FakeAppLifetime : IAppLifetime
    {
        public void Shutdown() { }
        public void Restart() { }
    }
}
