using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using CommunityToolkit.Mvvm.Messaging;
using iCourse.Helpers;
using iCourse.Messages;
using iCourse.Models;
using iCourse.Services;
using iCourse.Tests.Fakes;

namespace iCourse.Tests.Helpers;

public sealed class JLUiCourseApiTests
{
    [Fact]
    public async Task LoginBatch_UncheckedWithSavedMatch_AlwaysPromptsAndCancelDoesNotSubmit()
    {
        var handler = new StaticResponseHandler("{}");
        var dialogs = new FakeDialogService();
        using var fixture = CreateFixture(handler, dialogs);
        SetPrivateField<BatchInfo?>(fixture.Api, "batch", null);
        fixture.Credentials.LastBatchId = "saved";
        BatchInfo[] choices = [new() { batchId = "saved" }];
        await fixture.Api.SelectLoginBatchAsync(choices);
        Assert.Same(choices, Assert.Single(dialogs.Requests));
        Assert.Same(choices, Assert.Single(fixture.Pending).Batches);
        Assert.Equal(0, handler.CallCount);
        Assert.Equal("saved", fixture.Credentials.LastBatchId);
    }

    [Fact]
    public async Task SwitchRejected_RestartsExistingPollAndPreservesBatch()
    {
        var handler = new BatchHandler();
        using var fixture = CreateFixture(handler);
        try
        {
            await fixture.Api.StartKeepOnlineAsync();
            await handler.Before.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await fixture.Api.SetBatchIdAsync(new BatchInfo { batchId = "rejected" });
            await handler.After.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Contains("batchId=batch", handler.LastReferer);
            Assert.Contains("未开放", Assert.Single(fixture.Banners).Text);
        }
        finally { await fixture.Api.StopKeepOnlineAsync(); }
    }

    [Fact]
    public async Task SwitchUncertain_KeepsSessionAndBlocksSelection()
    {
        var handler = new StaticResponseHandler("not-json");
        using var fixture = CreateFixture(handler);
        await fixture.Api.SetBatchIdAsync(new BatchInfo { batchId = "unknown" });
        Assert.Contains("待确认", Assert.Single(fixture.Pending).Reason);
        Assert.Empty(fixture.Expired);
        Assert.Empty(fixture.Confirmed);
        await fixture.Api.StartSelectClassAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Api.QueryCoursesAsync(1, 10));
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Api.QueryCoursesAsync(1, 10, "key"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Api.AddToFavoritesAsync(new Course()));
        Assert.Equal(1, handler.CallCount);
    }

    [Theory]
    [InlineData(false, "设置批次")]
    [InlineData(true, "加载选课页面")]
    public async Task AutomaticBatch_Uncertain_OnlyManualRetryConfirms(bool failPage, string stage)
    {
        var handler = new RetryBatchHandler(failPage);
        var dialogs = new FakeDialogService();
        using var fixture = CreateFixture(handler, dialogs);
        SetPrivateField<BatchInfo?>(fixture.Api, "batch", null);
        fixture.Credentials.AutoSelectBatch = true;
        fixture.Credentials.LastBatchId = "saved";
        BatchInfo[] choices = [new() { batchId = "saved" }, new() { batchId = "new" }];
        try
        {
            await fixture.Api.SelectLoginBatchAsync(choices);
            Assert.Equal(1, handler.Submissions);
            Assert.Empty(dialogs.Requests);
            Assert.Empty(fixture.Expired);
            Assert.Empty(fixture.Confirmed);
            var pending = Assert.Single(fixture.Pending);
            Assert.Same(choices, pending.Batches);
            Assert.Contains(stage, pending.Reason);
            Assert.DoesNotContain("sensitive", pending.Reason);
            Assert.Equal("saved", fixture.Credentials.LastBatchId);

            await fixture.Api.SetBatchIdAsync(choices[1]);
            Assert.Equal(2, handler.Submissions);
            Assert.Same(choices[1], Assert.Single(fixture.Confirmed).BatchInfo);
            Assert.Equal("new", fixture.Credentials.LastBatchId);
        }
        finally { await fixture.Api.StopKeepOnlineAsync(); }
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "")]
    [InlineData(HttpStatusCode.OK, "{\"code\":401}")]
    [InlineData(HttpStatusCode.OK, "{\"code\":500,\"msg\":\"登录已过期\"}")]
    [InlineData(HttpStatusCode.OK, "<form id='login'><input type='password'></form>")]
    public async Task BatchExpired_RequiresLoginInsteadOfRetry(HttpStatusCode status, string body)
    {
        var handler = new StaticResponseHandler(body, status);
        using var fixture = CreateFixture(handler);
        await fixture.Api.SetBatchIdAsync(new BatchInfo { batchId = "expired" });
        await fixture.Api.SetBatchIdAsync(new BatchInfo { batchId = "blocked" });
        Assert.Equal(1, handler.CallCount);
        Assert.Single(fixture.Expired);
        Assert.Empty(fixture.Pending);
        Assert.Contains("重新登录", Assert.Single(fixture.Banners).Text);
    }

    [Fact]
    public async Task SetBatchIdAsync_BusinessFailurePreservesBatchAndDoesNotInitializeSelection()
    {
        var handler = new StaticResponseHandler("{\"code\":500,\"msg\":\"该批次尚未开放\"}");
        using var fixture = CreateFixture(handler);
        var previousBatch = typeof(JLUiCourseApi).GetField("batch", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(fixture.Api);

        await fixture.Api.SetBatchIdAsync(new BatchInfo { batchId = "rejected-batch" });

        var banner = Assert.Single(fixture.Banners);
        Assert.Equal("选课批次设置失败：该批次尚未开放", banner.Text);
        Assert.Equal(SystemBannerSeverity.Error, banner.Severity);
        Assert.Same(previousBatch, typeof(JLUiCourseApi).GetField("batch", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(fixture.Api));
        Assert.Equal("/xsxk/elective/user", Assert.Single(handler.Paths));
    }

    [Fact]
    public async Task StartSelectClassAsync_StopCancelsFavoritePrefetchAndCompletesOnce()
    {
        var handler = new ReleasableFavoriteHandler();
        using var fixture = CreateFixture(handler);

        var run = fixture.Api.StartSelectClassAsync();
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(1));
        await fixture.Api.SetBatchIdAsync(new BatchInfo { batchId = "blocked" });
        Assert.False(handler.SawCancellation);
        fixture.Api.StopSelectClass();

        try
        {
            var completed = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(1)));
            Assert.Same(run, completed);
            await run;
        }
        finally
        {
            handler.Release.TrySetResult();
            await run.WaitAsync(TimeSpan.FromSeconds(1));
        }

        Assert.Equal(1, handler.CallCount);
        Assert.True(handler.SawCancellation);
        var completion = Assert.Single(fixture.Completed);
        Assert.True(completion.WasCancelled);
    }

    [Fact]
    public async Task StartSelectClassAsync_FavoriteBusinessFailureSendsSpecificError()
    {
        var handler = new StaticResponseHandler(
            "{\"code\":500,\"msg\":\"收藏服务不可用\"}");
        using var fixture = CreateFixture(handler);

        await fixture.Api.StartSelectClassAsync();

        var banner = Assert.Single(fixture.Banners);
        Assert.Equal("读取收藏失败：收藏服务不可用", banner.Text);
        Assert.Equal(SystemBannerSeverity.Error, banner.Severity);
        Assert.Single(fixture.Completed);
    }

    [Fact]
    public async Task StartSelectClassAsync_EmptyFavoritesClearsRowsBeforeWarningAndCompletion()
    {
        var handler = new StaticResponseHandler(
            "{\"code\":200,\"data\":[]}");
        using var fixture = CreateFixture(handler);

        await fixture.Api.StartSelectClassAsync();

        var started = Assert.Single(fixture.Started);
        Assert.Empty(started.Snapshots);
        var banner = Assert.Single(fixture.Banners);
        Assert.Equal("收藏中没有可选课程", banner.Text);
        Assert.Equal(SystemBannerSeverity.Warning, banner.Severity);
        var completed = Assert.Single(fixture.Completed);
        Assert.False(completed.WasCancelled);
        Assert.Equal(["started", "banner", "completed"], fixture.Events);
        Assert.Equal(1, handler.CallCount);
        Assert.Equal("/xsxk/sc/clazz/list", Assert.Single(handler.Paths));
    }

    private static ApiFixture CreateFixture(HttpMessageHandler handler, FakeDialogService? dialogs = null)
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
            dialogs ?? new FakeDialogService(),
            new FakeAppLifetime(),
            new CourseSelectionEngine(
                new CourseSelectionResponseClassifier(),
                new AggressiveCourseSelectionDelay(),
                new CourseSelectionOptions()),
            messenger);
        var http = new Http(TimeSpan.FromSeconds(5), logger, handler);
        SetPrivateField(api, "client", http);
        SetPrivateField(api, "token", "test-token");
        SetPrivateField(api, "batch", new BatchInfo { batchId = "batch" });
        return new ApiFixture(api, http, logger, messenger) { Credentials = credentials };
    }

    private static void SetPrivateField<T>(JLUiCourseApi api, string name, T value)
    {
        var field = typeof(JLUiCourseApi).GetField(
            name,
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Missing field {name}.");
        field.SetValue(api, value);
    }

    private sealed class ApiFixture : IDisposable
    {
        private readonly object recipient = new();
        private readonly Http http;
        private readonly Logger logger;
        private readonly IMessenger messenger;

        public ApiFixture(
            JLUiCourseApi api,
            Http http,
            Logger logger,
            IMessenger messenger)
        {
            Api = api;
            this.http = http;
            this.logger = logger;
            this.messenger = messenger;
            messenger.Register<BatchConfirmationPendingMessage>(recipient, (_, message) => Pending.Enqueue(message));
            messenger.Register<SetBatchFinishedMessage>(recipient, (_, message) => Confirmed.Enqueue(message));
            messenger.Register<SessionExpiredMessage>(recipient, (_, message) => Expired.Enqueue(message));
            messenger.Register<SystemBannerMessage>(
                recipient,
                (_, message) =>
                {
                    Banners.Enqueue(message);
                    Events.Enqueue("banner");
                });
            messenger.Register<CourseSelectionRunStartedMessage>(
                recipient,
                (_, message) =>
                {
                    Started.Enqueue(message);
                    Events.Enqueue("started");
                });
            messenger.Register<CourseSelectionRunCompletedMessage>(
                recipient,
                (_, message) =>
                {
                    Completed.Enqueue(message);
                    Events.Enqueue("completed");
                });
        }

        public JLUiCourseApi Api { get; }
        public required UserCredentials Credentials { get; init; }

        public ConcurrentQueue<SystemBannerMessage> Banners { get; } = new();
        public ConcurrentQueue<BatchConfirmationPendingMessage> Pending { get; } = new();
        public ConcurrentQueue<SetBatchFinishedMessage> Confirmed { get; } = new();
        public ConcurrentQueue<SessionExpiredMessage> Expired { get; } = new();

        public ConcurrentQueue<CourseSelectionRunStartedMessage> Started { get; } = new();

        public ConcurrentQueue<CourseSelectionRunCompletedMessage> Completed { get; } = new();

        public ConcurrentQueue<string> Events { get; } = new();

        public void Dispose()
        {
            messenger.UnregisterAll(recipient);
            http.Dispose();
            logger.Dispose();
        }
    }

    private sealed class ReleasableFavoriteHandler : HttpMessageHandler
    {
        private int callCount;

        public int CallCount => Volatile.Read(ref callCount);

        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool SawCancellation { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref callCount);
            Started.TrySetResult();
            var cancellation = Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            var completed = await Task.WhenAny(cancellation, Release.Task);
            if (completed == cancellation)
            {
                try
                {
                    await cancellation;
                }
                catch (OperationCanceledException)
                {
                    SawCancellation = true;
                    throw;
                }
            }

            return Response("{\"code\":200,\"data\":[]}");
        }
    }

    private sealed class BatchHandler : HttpMessageHandler
    {
        public TaskCompletionSource Before { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource After { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string LastReferer { get; private set; } = string.Empty;
        private bool rejected;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri?.AbsolutePath == "/xsxk/elective/user")
            {
                rejected = true;
                return Task.FromResult(Response("""{"code":500,"msg":"未开放"}"""));
            }
            LastReferer = request.Headers.Referrer?.ToString() ?? string.Empty;
            (rejected ? After : Before).TrySetResult();
            return Task.FromResult(Response("""{"code":200,"data":[]}"""));
        }
    }

    private sealed class RetryBatchHandler(bool failPage) : HttpMessageHandler
    {
        public int Submissions { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri?.AbsolutePath == "/xsxk/elective/user")
            {
                if (++Submissions == 1 && !failPage) throw new TaskCanceledException("sensitive");
                return Task.FromResult(Response("""{"code":200}"""));
            }
            if (request.RequestUri?.AbsolutePath == "/xsxk/elective/grablessons")
                return Task.FromResult(Response(Submissions == 1 ? "sensitive" : "<html></html>"));
            return Task.FromResult(Response("""{"code":200,"data":[]}"""));
        }
    }

    private sealed class StaticResponseHandler(string body, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        private int callCount;

        public int CallCount => Volatile.Read(ref callCount);

        public ConcurrentQueue<string> Paths { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref callCount);
            Paths.Enqueue(request.RequestUri?.AbsolutePath ?? string.Empty);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    private static HttpResponseMessage Response(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private sealed class FakeDialogService : IDialogService
    {
        public Task ShowMessageAsync(string title, string message) => Task.CompletedTask;
        public Task<string?> ShowCaptchaAsync(string base64Image) => Task.FromResult<string?>(null);
        public List<IReadOnlyList<BatchInfo>> Requests { get; } = [];
        public Task<BatchInfo?> SelectBatchAsync(IReadOnlyList<BatchInfo> batches)
        {
            Requests.Add(batches);
            return Task.FromResult<BatchInfo?>(null);
        }
        public Task ShowQueryCoursesAsync() => Task.CompletedTask;
    }

    private sealed class FakeAppLifetime : IAppLifetime
    {
        public void Shutdown()
        {
        }

        public void Restart()
        {
        }
    }
}
