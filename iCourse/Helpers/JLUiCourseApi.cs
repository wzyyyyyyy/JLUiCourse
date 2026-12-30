using CommunityToolkit.Mvvm.Messaging;
using iCourse.Messages;
using iCourse.Models;
using iCourse.Services;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;

namespace iCourse.Helpers;

public partial class JLUiCourseApi(
    Logger logger,
    UserCredentials credentials,
    IDialogService dialogs,
    IAppLifetime lifetime,
    CourseSelectionEngine selectionEngine,
    IMessenger messenger,
    IAppPaths? paths = null) : IJLUiCourseApi
{
    private Http client = null!;
    private string username = string.Empty;
    private string password = string.Empty;
    private string uuid = string.Empty;
    private string token = string.Empty;
    private BatchInfo batch = null!;
    private IReadOnlyList<BatchInfo> availableBatches = [];
    private readonly CourseSelectionRunGuard runGuard = new();
    private readonly object cacheGate = new();
    private readonly SemaphoreSlim pollGate = new(1, 1);
    private CancellationTokenSource? pollCancellation;
    private Task pollTask = Task.CompletedTask;
    private volatile bool sessionExpired;
    private volatile bool selecting;
    private bool pollWarningShown;
    private int pendingChanges;
    private bool useFavoriteCache;
    private long cacheGeneration;
    private long nextRead, lastPublishedRead;
    private long? stoppedAt;
    private readonly HashSet<string> succeeded = new(StringComparer.Ordinal);
    private CachedFavorites? cache;
    private readonly IAppPaths? appPaths = paths;
    private readonly object groupsGate = new();
    private SelectionGroupStore? groupStore;
    private readonly Dictionary<string, HashSet<string>> sessionGroupSucceeded = new(StringComparer.Ordinal);
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ResumeLifetime = TimeSpan.FromMinutes(15);
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    public string PriorityCourseId { get; set; } = string.Empty;

    public bool GroupsEnabled
    {
        get
        {
            if (!TryGetGroupScope(out var scope))
            {
                return false;
            }

            var loaded = GetGroupStore().Load(scope.Account, scope.BatchId);
            // Treat corrupt files as enabled so callers never fall back to selecting all favorites.
            return loaded.Status == SelectionPlanStatus.Corrupt ||
                   (loaded.Status == SelectionPlanStatus.Valid && loaded.Plan.Enabled);
        }
    }

    public async Task<(IReadOnlyList<Course> Courses, SelectionPlan Plan)> GetGroupsAsync()
    {
        RequireConfirmedBatch();
        if (!TryGetGroupScope(out var scope))
        {
            throw new InvalidOperationException("请先登录并确认选课批次");
        }

        var loaded = GetGroupStore().Load(scope.Account, scope.BatchId);
        if (loaded.Status == SelectionPlanStatus.Corrupt)
        {
            throw new InvalidDataException(loaded.Error ?? "分组配置已损坏或无法读取");
        }

        var activeClient = client;
        Favorites favorites;
        try
        {
            favorites = await ReadAndCacheAsync(activeClient, scope.BatchId, CancellationToken.None);
        }
        catch (SessionExpiredException)
        {
            ExpireSession();
            throw new InvalidOperationException("登录已失效，请重新登录");
        }
        catch (FavoriteCoursesException error)
        {
            throw new InvalidOperationException($"读取收藏失败：{error.Message}");
        }

        return (favorites.Courses, loaded.Plan);
    }

    public void SaveGroups(SelectionPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        RequireConfirmedBatch();
        if (!TryGetGroupScope(out var scope))
        {
            throw new InvalidOperationException("请先登录并确认选课批次");
        }

        try
        {
            GetGroupStore().SavePlan(scope.Account, scope.BatchId, plan);
        }
        catch (SelectionGroupException error)
        {
            throw new InvalidDataException(error.Message, error);
        }
    }

    public bool UseFavoriteCache
    {
        get { lock (cacheGate) return useFavoriteCache; }
        set
        {
            lock (cacheGate)
            {
                if (useFavoriteCache == value) return;
                useFavoriteCache = value;
                InvalidateFavorites();
            }
        }
    }

    private async Task<string> FetchCaptchaAsync()
    {
        client.SetOrigin("https://icourses.jlu.edu.cn");
        client.SetReferer("https://icourses.jlu.edu.cn/xsxk/profile/index.html");

        const string captchaEndpoint = "xsxk/auth/captcha";

        var result = await client.HttpPostAsync(captchaEndpoint, null);
        var json = JObject.Parse(result);
        uuid = json["data"]?["uuid"]?.ToString() ?? string.Empty;
        var captchaImage = json["data"]?["captcha"]?.ToString() ?? string.Empty;
        return captchaImage[(captchaImage.IndexOf(',') + 1)..];
    }

    public async Task LoginAsync(string username_, string password_)
    {
        // Keep constructor compatibility without letting a network response restart the app.
        ArgumentNullException.ThrowIfNull(lifetime);
        StopSelectClass();
        await StopKeepOnlineAsync();
        InvalidateFavorites();
        client?.Dispose();
        batch = null!;
        availableBatches = [];
        token = string.Empty;
        client = new Http(TimeSpan.FromSeconds(5), logger);
        username = username_;
        password = password_;

        var captchaImage = await FetchCaptchaAsync();
        var captcha = await dialogs.ShowCaptchaAsync(captchaImage);
        if (!string.IsNullOrWhiteSpace(captcha))
        {
            await AttemptLoginAsync(captcha);
        }
    }

    public async Task<List<Course>> QueryCoursesAsync(int index, int pageMaxSize)
    {
        RequireConfirmedBatch();
        var content = new StringContent(
            $"{{\"teachingClassType\":\"ALLKC\",\"pageNumber\":{index},\"pageSize\":{pageMaxSize},\"orderBy\":\"\",\"teachingClassType\": \"XGKC\"}}",
            Encoding.UTF8, "application/json");
        var response = await client.HttpPostAsync("xsxk/elective/jlu/clazz/list", content);
        return ParseCourseListResponse(response);
    }

    public async Task<List<Course>> QueryCoursesAsync(int index, int pageMaxSize, string key)
    {
        RequireConfirmedBatch();
        var content = new StringContent(
            $"{{\"teachingClassType\":\"ALLKC\",\"pageNumber\":{index},\"pageSize\":{pageMaxSize},\"orderBy\":\"\",\"teachingClassType\": \"XGKC\",\"KEY\":\"{key}\"}}",
            Encoding.UTF8, "application/json");
        var response = await client.HttpPostAsync("xsxk/elective/jlu/clazz/list", content);
        return ParseCourseListResponse(response);
    }

    private void RequireConfirmedBatch()
    {
        if (batch is null || sessionExpired) throw new InvalidOperationException("请先确认选课批次");
    }

    public async Task AddToFavoritesAsync(Course course)
    {
        RequireConfirmedBatch();
        lock (cacheGate)
        {
            pendingChanges++;
            InvalidateFavorites();
        }
        try
        {
            client.SetReferer("https://icourses.jlu.edu.cn/xsxk/elective/grablessons?batchId=" + batch.batchId);
            client.SetOrigin("https://icourses.jlu.edu.cn");
            using var body = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                {"clazzId", course.CourseId},
                {"secretVal", course.SecretVal},
                {"clazzType", "XGKC"}
            });
            var response = await client.HttpPostAsync("xsxk/sc/clazz/add", body);
            var success = !response.TrimStart().StartsWith('<') && JObject.Parse(response)["code"]?.ToString() == "200";
            logger.WriteLine(success ? "添加收藏成功" : "添加收藏失败");
        }
        finally
        {
            lock (cacheGate)
            {
                pendingChanges--;
                InvalidateFavorites();
            }
        }
    }

    public Task SetBatchIdAsync(BatchInfo batch) => ApplyBatchAsync(batch, automatic: false);

    private async Task ApplyBatchAsync(BatchInfo batch, bool automatic)
    {
        if (sessionExpired || !runGuard.TryBegin(out _)) return;
        var elapsed = Stopwatch.StartNew();
        var stage = "暂停保活";
        void BeginStage(string next)
        {
            logger.WriteLine($"批次阶段：{stage}，耗时={elapsed.Elapsed.TotalMilliseconds:F1} ms");
            stage = next;
            elapsed.Restart();
        }

        try
        {
            if (!await SubmitBatchAsync(batch, BeginStage)) return;
        }
        catch (Exception error) when (error is SessionExpiredException or HttpRequestException { StatusCode: HttpStatusCode.Unauthorized })
        {
            ExpireSession();
            return;
        }
        catch (Exception error)
        {
            // The server may have applied the POST. Keep the login, but never reuse the old batch.
            this.batch = null!;
            logger.WriteLine($"批次状态无法确认：{error.GetType().Name}");
            var reason = error is OperationCanceledException or TimeoutException ? "请求超时" : "响应异常";
            if (!sessionExpired) messenger.Send(new BatchConfirmationPendingMessage(
                availableBatches, $"{stage}{reason}，批次状态待确认。请点击“切换批次”重新选择。"));
            return;
        }
        finally
        {
            runGuard.Complete();
            logger.WriteLine($"批次阶段：{stage}，耗时={elapsed.Elapsed.TotalMilliseconds:F1} ms");
        }

        messenger.Send(new SetBatchFinishedMessage(batch, availableBatches, automatic));
        await StartKeepOnlineAsync();
    }

    private async Task<bool> SubmitBatchAsync(BatchInfo batch, Action<string> setStage)
    {
        var resumePolling = !pollTask.IsCompleted;
        await StopKeepOnlineAsync();
        if (sessionExpired) return false;
        InvalidateFavorites();
        client.SetOrigin("https://icourses.jlu.edu.cn");
        client.SetReferer("https://icourses.jlu.edu.cn/xsxk/profile/index.html");
        client.AddHeader("Authorization", token);
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            {"batchId", batch.batchId}
        });
        setStage("设置批次");
        var response = await client.HttpPostOnceAsync("xsxk/elective/user", form);
        if (IsExpiredResponse(response)) throw new SessionExpiredException();
        var json = JObject.Parse(response);
        var code = json["code"]?.ToObject<int>() ?? throw new InvalidOperationException("批次响应缺少状态码");
        if (code != 200)
        {
            var message = "选课批次设置失败：" + (json["msg"]?.ToString() ?? "服务器未返回原因");
            logger.WriteLine("选课批次设置失败");
            if (this.batch is null)
                messenger.Send(new BatchConfirmationPendingMessage(availableBatches, $"{message}。请点击“切换批次”重新选择。"));
            else
                messenger.Send(new SystemBannerMessage(message, SystemBannerSeverity.Error));
            if (resumePolling) await StartKeepOnlineAsync();
            return false;
        }

        setStage("加载选课页面");
        client.SetReferer("https://icourses.jlu.edu.cn/xsxk/profile/index.html");
        var page = await client.HttpGetAsync("xsxk/elective/grablessons?batchId=" + batch.batchId);
        if (IsExpiredResponse(page)) throw new SessionExpiredException();
        if (string.IsNullOrWhiteSpace(page) ||
            (!page.TrimStart().StartsWith('<') && JObject.Parse(page)["code"]?.ToString() != "200"))
            throw new InvalidOperationException("选课页面未确认");
        this.batch = batch;
        credentials.LastBatchId = batch.batchId;
        logger.WriteLine("选课批次设置成功");
        return true;
    }

    public async Task StartSelectClassAsync()
    {
        var elapsed = Stopwatch.StartNew();
        if (!runGuard.TryBegin(out var runToken))
        {
            messenger.Send(new SystemBannerMessage(
                "选课任务正在进行中",
                SystemBannerSeverity.Warning));
            return;
        }

        var wasCancelled = false;
        selecting = true;
        var cacheHit = false;
        TimedTransport? transport = null;
        try
        {
            if (sessionExpired) throw new SessionExpiredException();
            var activeClient = client;
            var batchId = batch?.batchId;
            if (string.IsNullOrWhiteSpace(batchId))
            {
                messenger.Send(new SystemBannerMessage("请先确认选课批次", SystemBannerSeverity.Warning));
                return;
            }
            var hasGroupScope = TryGetGroupScope(batchId, out var groupScope);
            var preflightGroupState = hasGroupScope
                ? GetGroupStore().Load(groupScope.Account, groupScope.BatchId)
                : null;
            if (preflightGroupState?.Status == SelectionPlanStatus.Corrupt)
            {
                throw new SelectionGroupException(
                    preflightGroupState.Error ?? "分组配置已损坏，已阻止选课");
            }
            var cached = await TryReuseFavoritesAsync(activeClient, batchId, runToken);
            cacheHit = cached is not null;
            runToken.ThrowIfCancellationRequested();
            var favorites = cached ?? await ReadAndCacheAsync(activeClient, batchId, runToken);
            runToken.ThrowIfCancellationRequested();
            var generation = BeginSelectionCacheRun(activeClient, batchId);
            var groupState = hasGroupScope
                ? GetGroupStore().Load(groupScope.Account, groupScope.BatchId)
                : null;
            if (groupState?.Status == SelectionPlanStatus.Corrupt)
            {
                throw new SelectionGroupException(
                    groupState.Error ?? "分组配置已损坏，已阻止选课");
            }

            IReadOnlyList<CourseSelectionSnapshot> results;
            if (hasGroupScope && groupState is { Status: SelectionPlanStatus.Valid } validState && validState.Plan.Enabled)
            {
                var schedule = PrepareGroupedSelectionCourses(validState, groupScope, favorites);
                if (schedule is null) return;

                transport = new TimedTransport(activeClient, batchId, elapsed, ExpireSession);
                IReadOnlyList<SelectionGroup>? engineGroups = schedule.EffectiveGroups.Count > 0
                    ? schedule.EffectiveGroups
                    : null;
                results = await selectionEngine.RunAsync(
                    schedule.Courses,
                    transport,
                    snapshot =>
                    {
                        if (snapshot.State == CourseSelectionState.Succeeded)
                        {
                            RecordGroupSuccess(groupScope, snapshot.CourseId);
                        }
                        messenger.Send(new CourseSelectionStatusChangedMessage(snapshot));
                    },
                    runToken,
                    engineGroups);

                foreach (var result in results)
                {
                    if (result.State == CourseSelectionState.Succeeded)
                    {
                        RecordGroupSuccess(groupScope, result.CourseId);
                    }
                }
            }
            else
            {
                var courses = PrepareSelectionCourses(favorites);
                if (courses.Count == 0) return;

                var recordSuccess = hasGroupScope && groupState is { Status: SelectionPlanStatus.Valid };
                transport = new TimedTransport(activeClient, batchId, elapsed, ExpireSession);
                results = await selectionEngine.RunAsync(
                    courses,
                    transport,
                    snapshot =>
                    {
                        if (recordSuccess && snapshot.State == CourseSelectionState.Succeeded)
                        {
                            RecordGroupSuccess(groupScope, snapshot.CourseId);
                        }
                        messenger.Send(
                            new CourseSelectionStatusChangedMessage(snapshot));
                    },
                    runToken);

                if (recordSuccess)
                {
                    foreach (var result in results)
                    {
                        if (result.State == CourseSelectionState.Succeeded)
                        {
                            RecordGroupSuccess(groupScope, result.CourseId);
                        }
                    }
                }
            }

            wasCancelled = runToken.IsCancellationRequested;
            UpdateSelectionCache(generation, results, wasCancelled);
            LogSelectionResults(results, wasCancelled);
        }
        catch (OperationCanceledException)
        {
            wasCancelled = true;
            logger.WriteLine("选课任务已取消");
        }
        catch (SessionExpiredException)
        {
            ExpireSession();
        }
        catch (FavoriteCoursesException exception)
        {
            logger.WriteLine("读取收藏失败");
            messenger.Send(new SystemBannerMessage(
                $"读取收藏失败：{exception.Message}",
                SystemBannerSeverity.Error));
        }
        catch (SelectionGroupException exception)
        {
            logger.WriteLine($"分组选课校验失败：{exception.Message}");
            messenger.Send(new SystemBannerMessage(
                $"分组选课已阻止：{exception.Message}",
                SystemBannerSeverity.Error));
        }
        catch (Exception exception)
        {
            InvalidateFavorites();
            logger.WriteLine($"选课任务异常: {exception.GetType().Name}");
            messenger.Send(new SystemBannerMessage(
                "选课任务发生异常，请查看日志",
                SystemBannerSeverity.Error));
        }
        finally
        {
            wasCancelled |= runToken.IsCancellationRequested;
            var first = transport?.FirstSend is { } at ? $"{at.TotalMilliseconds:F1} ms" : "未提交";
            logger.WriteLine($"选课入口：收藏缓存命中={cacheHit}，启动至首次提交={first}，总耗时={elapsed.Elapsed.TotalMilliseconds:F1} ms");
            selecting = false;
            runGuard.Complete();
            messenger.Send(new CourseSelectionRunCompletedMessage(wasCancelled));
            if (sessionExpired) ShowExpiredBanner();
        }
    }

    public void StopSelectClass() => runGuard.Cancel();

    private void EnsureCurrentBatch(Http http, string batchId)
    {
        if (sessionExpired || http != client || batchId != batch?.batchId)
            throw new OperationCanceledException();
    }

    private long BeginSelectionCacheRun(Http http, string batchId)
    {
        lock (cacheGate)
        {
            EnsureCurrentBatch(http, batchId);
            stoppedAt = null;
            return cacheGeneration;
        }
    }

    private readonly record struct GroupScope(string Account, string BatchId);

    private bool TryGetGroupScope(out GroupScope scope) =>
        TryGetGroupScope(batch?.batchId, out scope);

    private bool TryGetGroupScope(string? batchId, out GroupScope scope)
    {
        var account = username?.Trim() ?? string.Empty;
        var normalizedBatch = batchId?.Trim() ?? string.Empty;
        if (sessionExpired || account.Length == 0 || normalizedBatch.Length == 0)
        {
            scope = default;
            return false;
        }

        scope = new GroupScope(account, normalizedBatch);
        return true;
    }

    private SelectionGroupStore GetGroupStore()
    {
        lock (groupsGate)
        {
            return groupStore ??= new SelectionGroupStore((appPaths ?? new AppPaths()).DataDirectory);
        }
    }

    private HashSet<string> GetCombinedSucceededCourseIds(
        GroupScope scope,
        IReadOnlySet<string> persisted)
    {
        var combined = new HashSet<string>(persisted, StringComparer.Ordinal);
        var key = SelectionGroupStore.ComputeScopeKey(scope.Account, scope.BatchId);
        lock (groupsGate)
        {
            if (sessionGroupSucceeded.TryGetValue(key, out var sessionSet))
            {
                combined.UnionWith(sessionSet);
            }
        }
        return combined;
    }

    private void RecordGroupSuccess(GroupScope scope, string courseId)
    {
        if (string.IsNullOrWhiteSpace(courseId)) return;
        var id = courseId.Trim();
        var key = SelectionGroupStore.ComputeScopeKey(scope.Account, scope.BatchId);
        lock (groupsGate)
        {
            if (!sessionGroupSucceeded.TryGetValue(key, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                sessionGroupSucceeded[key] = set;
            }
            set.Add(id);
        }

        try
        {
            GetGroupStore().RecordSucceeded(scope.Account, scope.BatchId, id);
        }
        catch (Exception error)
        {
            logger.WriteLine($"保存分组已选记录失败：{error.GetType().Name}");
        }
    }

    private void ForgetGroupSuccess(string courseId)
    {
        if (string.IsNullOrWhiteSpace(courseId)) return;
        var id = courseId.Trim();
        lock (cacheGate)
        {
            succeeded.Remove(id);
        }

        if (!TryGetGroupScope(out var scope)) return;
        var key = SelectionGroupStore.ComputeScopeKey(scope.Account, scope.BatchId);
        lock (groupsGate)
        {
            if (sessionGroupSucceeded.TryGetValue(key, out var set))
            {
                set.Remove(id);
            }
        }

        try
        {
            GetGroupStore().ForgetSucceeded(scope.Account, scope.BatchId, id);
        }
        catch (Exception error)
        {
            logger.WriteLine($"更新分组已选记录失败：{error.GetType().Name}");
        }
    }

    private SelectionGroupSchedule? PrepareGroupedSelectionCourses(
        SelectionGroupLoadResult groupState,
        GroupScope scope,
        Favorites favorites)
    {
        var combinedSucceeded = GetCombinedSucceededCourseIds(scope, groupState.SucceededCourseIds);
        var schedule = SelectionGroupStore.ResolveSchedule(
            groupState.Plan,
            favorites.Courses,
            combinedSucceeded,
            PriorityCourseId);

        if (schedule.Courses.Count == 0)
        {
            messenger.Send(new CourseSelectionRunStartedMessage([]));
            messenger.Send(new SystemBannerMessage(
                "所有分组已达到目标门数，无需继续选课",
                SystemBannerSeverity.Info));
            return null;
        }

        messenger.Send(new CourseSelectionRunStartedMessage(
            schedule.Courses.Select(CourseSelectionSnapshot.Waiting).ToList()));
        if (favorites.Invalid > 0 || favorites.Duplicates > 0)
        {
            messenger.Send(new SystemBannerMessage(
                $"已跳过无效收藏 {favorites.Invalid} 条、重复收藏 {favorites.Duplicates} 条，提交 {schedule.Courses.Count} 条候选课程（未分组 {schedule.UngroupedCount} 条）",
                SystemBannerSeverity.Warning));
        }
        else if (schedule.EffectiveGroups.Count == 0 && schedule.UngroupedCount > 0)
        {
            messenger.Send(new SystemBannerMessage(
                $"所有分组已达到目标门数，继续独立提交未分组收藏 {schedule.UngroupedCount} 条",
                SystemBannerSeverity.Info));
        }
        return schedule;
    }

    private List<Course> PrepareSelectionCourses(Favorites favorites)
    {
        var priority = PriorityCourseId?.Trim();
        var courses = favorites.Courses;
        if (!string.IsNullOrEmpty(priority))
            courses = courses.OrderByDescending(course => course.CourseId == priority).ToList();

        messenger.Send(new CourseSelectionRunStartedMessage(
            courses.Select(CourseSelectionSnapshot.Waiting).ToList()));
        if (favorites.Invalid > 0 || favorites.Duplicates > 0)
        {
            messenger.Send(new SystemBannerMessage(
                $"已跳过无效收藏 {favorites.Invalid} 条、重复收藏 {favorites.Duplicates} 条，剩余 {courses.Count} 条可选",
                SystemBannerSeverity.Warning));
        }
        else if (courses.Count == 0)
        {
            messenger.Send(new SystemBannerMessage("收藏中没有可选课程", SystemBannerSeverity.Warning));
        }
        return courses;
    }

    private void UpdateSelectionCache(long generation, IReadOnlyList<CourseSelectionSnapshot> results, bool wasCancelled)
    {
        lock (cacheGate)
        {
            if (generation != cacheGeneration || cache == null) return;
            if (!wasCancelled)
            {
                InvalidateFavorites();
                return;
            }
            stoppedAt = Clock.GetTimestamp();
            foreach (var result in results)
                if (result.State == CourseSelectionState.Succeeded) succeeded.Add(result.CourseId);
        }
    }

    private void LogSelectionResults(
        IReadOnlyList<CourseSelectionSnapshot> results,
        bool wasCancelled)
    {
        logger.WriteLine(
            $"选课{(wasCancelled ? "已取消" : "完成")}：" +
            $"成功 {results.Count(result => result.State == CourseSelectionState.Succeeded)}，" +
            $"失败 {results.Count(result => result.State == CourseSelectionState.Failed)}，" +
            $"取消 {results.Count(result => result.State == CourseSelectionState.Cancelled)}");
    }

    private List<Course> ParseCourseListResponse(string response)
    {
        if (response.StartsWith('<'))
        {
            logger.WriteLine("查询失败!");
            return [];
        }

        var json = JObject.Parse(response);

        if (json["code"]?.ToObject<int>() != 200)
        {
            logger.WriteLine("查询失败!");
            return [];
        }

        return json["data"]?["rows"] is JArray rows ? ParseFavorites(rows).Courses : [];
    }

    private async Task AttemptLoginAsync(string captcha)
    {
        var response = await PostLoginAsync(captcha);
        var json = JObject.Parse(response);

        var code = json["code"]?.ToObject<int>() ?? 0;
        var msg = json["msg"]?.ToString() ?? string.Empty;

        if (msg == "验证码错误")
        {
            logger.WriteLine("验证码错误");
            messenger.Send(new SystemBannerMessage(
                "验证码错误，请重新输入",
                SystemBannerSeverity.Warning));
            await LoginAsync(username, password);
            return;
        }

        if (code == 200 && json.ContainsKey("data"))
        {
            logger.WriteLine("登录成功");

            token = json["data"]?["token"]?.ToString() ?? string.Empty;

            sessionExpired = false;
            messenger.Send(new LoginSuccessMessage());
            await SelectLoginBatchAsync(GetBatchInfo(json));
            return;
        }

        logger.WriteLine($"登录失败，错误码：{code}");
        messenger.Send(new SystemBannerMessage(
            string.IsNullOrWhiteSpace(msg) ? "登录失败" : $"登录失败：{msg}",
            SystemBannerSeverity.Error));
    }

    internal async Task SelectLoginBatchAsync(IReadOnlyList<BatchInfo> batches)
    {
        availableBatches = batches;
        if (credentials.AutoSelectBatch && !string.IsNullOrEmpty(credentials.LastBatchId) &&
            batches.FirstOrDefault(item => item.batchId == credentials.LastBatchId) is { } match)
        {
            await ApplyBatchAsync(match, automatic: true);
            return;
        }

        var selected = await dialogs.SelectBatchAsync(batches);
        if (selected is not null) await SetBatchIdAsync(selected);
        else if (batch is null && batches.Count > 0 && !sessionExpired)
            messenger.Send(new BatchConfirmationPendingMessage(batches, "尚未选择批次，请点击“切换批次”继续。"));
    }

    private async Task<string> PostLoginAsync(string captcha)
    {
        var encryptedPassword = await new EncryptHelper(client).EncryptWithAesAsync(password);
        return await client.HttpPostAsync("xsxk/auth/login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            {"loginname", username},
            {"password", encryptedPassword},
            {"captcha", captcha},
            {"uuid", uuid}
        }));
    }

    private static List<BatchInfo> GetBatchInfo(JObject loginResponse)
    {
        var batchInfos = new List<BatchInfo>();
        loginResponse["data"]?["student"]?["electiveBatchList"]?.ToList().ForEach(batch =>
        {
            var batchInfo = new BatchInfo
            {
                batchId = batch["code"]?.ToString() ?? string.Empty,
                batchName = batch["name"]?.ToString() ?? string.Empty,
                beginTime = batch["beginTime"]?.ToString() ?? string.Empty,
                endTime = batch["endTime"]?.ToString() ?? string.Empty,
                tacticName = batch["tacticName"]?.ToString() ?? string.Empty,
                noSelectReason = batch["noSelectReason"]?.ToString() ?? string.Empty,
                typeName = batch["typeName"]?.ToString() ?? string.Empty,
                canSelect = batch["canSelect"]?.ToString() != "0"
            };
            batchInfos.Add(batchInfo);
        });
        return batchInfos;
    }

    private sealed class TimedTransport : ICourseSelectionTransport
    {
        private long firstTicks = -1;
        private readonly CourseSelectionHttpTransport inner;
        private readonly Action expire;
        public TimeSpan? FirstSend => firstTicks < 0 ? null : TimeSpan.FromTicks(firstTicks);

        public TimedTransport(Http http, string batchId, Stopwatch elapsed, Action expire)
        {
            this.expire = expire;
            inner = new CourseSelectionHttpTransport(http, batchId)
            {
                OnSending = () => Interlocked.CompareExchange(ref firstTicks, elapsed.Elapsed.Ticks, -1)
            };
        }

        public async Task<CourseSelectionAttempt> SendAsync(Course course, CancellationToken token)
        {
            var attempt = await inner.SendAsync(course, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (attempt.StatusCode == HttpStatusCode.Unauthorized ||
                (attempt.StatusCode == HttpStatusCode.OK && IsExpiredResponse(attempt.Body)))
            {
                expire();
                token.ThrowIfCancellationRequested();
            }
            return attempt;
        }
    }

    private static bool IsExpiredResponse(string response)
    {
        if (response.TrimStart().StartsWith('<')) return IsLoginForm(response);
        if (!response.Contains("登录") && !response.Contains("401")) return false;
        try
        {
            var json = JObject.Parse(response);
            return IsExpiredMessage(json["code"]?.ToString(), json["msg"]?.ToString() ?? "");
        }
        catch (Newtonsoft.Json.JsonException) { return false; }
    }

    private static bool IsLoginForm(string response) =>
        response.Contains("<form", StringComparison.OrdinalIgnoreCase) &&
        response.Contains("password", StringComparison.OrdinalIgnoreCase) &&
        response.Contains("login", StringComparison.OrdinalIgnoreCase);

    private static bool IsExpiredMessage(string? code, string message) => code == "401" ||
        (code != "200" && (message.Contains("未登录") || message.Contains("重新登录") ||
            message.Contains("登录已失效") || message.Contains("登录过期") || message.Contains("登录已过期")));

    private sealed record Favorites(List<Course> Courses, int Invalid, int Duplicates);
    private sealed record CachedFavorites(Http Client, string BatchId, long Timestamp, Favorites Value);
    private sealed class FavoriteCoursesException(string message, bool transient = false) : Exception(message)
    {
        public bool Transient { get; } = transient;
    }
    private sealed class SessionExpiredException : Exception { }

    private static Favorites ParseFavorites(JArray rows)
    {
        var courses = new List<Course>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var invalid = 0;
        var duplicates = 0;
        foreach (var row in rows)
        {
            var course = new Course(row);
            if (course.CourseId.Length == 0 || string.IsNullOrWhiteSpace(course.SecretVal)) invalid++;
            else if (!seen.Add(course.CourseId)) duplicates++;
            else courses.Add(course);
        }
        return new Favorites(courses, invalid, duplicates);
    }

    private static async Task<Favorites> ReadFavoritesAsync(Http http, string batchId, CancellationToken token)
    {
        http.SetReferer("https://icourses.jlu.edu.cn/xsxk/elective/grablessons?batchId=" + batchId);
        string response;
        try
        {
            response = await http.HttpPostAsync("xsxk/sc/clazz/list", null, token);
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new SessionExpiredException();
        }
        catch (HttpRequestException error)
        {
            throw new FavoriteCoursesException(error.StatusCode switch
            {
                HttpStatusCode.TooManyRequests => "请求受限，请稍后重试",
                HttpStatusCode.Forbidden => "访问被拒绝，请检查登录状态或权限",
                _ => "网络或服务异常，请稍后重试"
            }, error.StatusCode is null or HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout ||
               (int?)error.StatusCode >= 500);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new FavoriteCoursesException("读取超时，请稍后重试", transient: true);
        }

        token.ThrowIfCancellationRequested();
        return ParseFavoritesResponse(response);
    }

    private static Favorites ParseFavoritesResponse(string response)
    {
        if (response.TrimStart().StartsWith('<'))
        {
            if (IsLoginForm(response)) throw new SessionExpiredException();
            throw new FavoriteCoursesException("服务返回网页，可能正在维护，请稍后重试");
        }

        JObject json;
        try { json = JObject.Parse(response); }
        catch (Newtonsoft.Json.JsonException) { throw new FavoriteCoursesException("响应格式异常，请稍后重试"); }
        var code = json["code"]?.ToString();
        if (code != "200")
        {
            var message = json["msg"]?.ToString() ?? "服务器未返回原因";
            if (IsExpiredMessage(code, message)) throw new SessionExpiredException();
            throw new FavoriteCoursesException(message);
        }
        if (json["data"] is not JArray rows) throw new FavoriteCoursesException("收藏列表格式异常");
        return ParseFavorites(rows);
    }

    private void InvalidateFavorites()
    {
        lock (cacheGate)
        {
            cacheGeneration++;
            cache = null;
            stoppedAt = null;
            succeeded.Clear();
        }
    }

    private CachedFavorites? GetReusableEntryLocked(Http http, string batchId)
    {
        if (cache == null || pendingChanges != 0) return null;
        if (!useFavoriteCache && (stoppedAt is not long stop || Clock.GetElapsedTime(stop) >= CacheLifetime))
            return null;
        if (cache.Client == http && cache.BatchId == batchId) return cache;
        InvalidateFavorites();
        return null;
    }

    private async Task<Favorites?> TryReuseFavoritesAsync(Http http, string batchId, CancellationToken token)
    {
        CachedFavorites? entry;
        Favorites remaining;
        TimeSpan age;
        lock (cacheGate)
        {
            entry = GetReusableEntryLocked(http, batchId);
            if (entry == null) return null;
            remaining = entry.Value with { Courses = entry.Value.Courses.Where(c => !succeeded.Contains(c.CourseId)).ToList() };
            if (remaining.Courses.Count == 0) return null;
            age = Clock.GetElapsedTime(entry.Timestamp);
            if (age < CacheLifetime) return remaining;
            if (!useFavoriteCache || stoppedAt == null || age >= ResumeLifetime) return null;
        }

        var reuse = await dialogs.ConfirmReuseAsync(remaining.Courses, age, token);
        token.ThrowIfCancellationRequested();
        lock (cacheGate)
        {
            EnsureCurrentBatch(http, batchId);
            if (!reuse) return null;
            if (ReferenceEquals(entry, cache) && Clock.GetElapsedTime(entry.Timestamp) < ResumeLifetime)
                return remaining;
        }
        messenger.Send(new SystemBannerMessage("收藏已更新或快照已过期，请重新开始", SystemBannerSeverity.Warning));
        throw new OperationCanceledException();
    }

    private async Task<Favorites> ReadAndCacheAsync(Http http, string batchId, CancellationToken token)
    {
        long generation, read;
        lock (cacheGate)
        {
            generation = cacheGeneration;
            read = ++nextRead;
        }
        var timestamp = Clock.GetTimestamp();
        Favorites favorites;
        try { favorites = await ReadFavoritesAsync(http, batchId, token); }
        catch (FavoriteCoursesException error) when (!error.Transient)
        {
            lock (cacheGate)
                if (generation == cacheGeneration && read > lastPublishedRead) InvalidateFavorites();
            throw;
        }
        token.ThrowIfCancellationRequested();
        lock (cacheGate)
        {
            // A slower, earlier request must not undo a newer response or a local edit.
            if (generation == cacheGeneration && read > lastPublishedRead && pendingChanges == 0 &&
                !sessionExpired && http == client && batchId == batch?.batchId)
            {
                lastPublishedRead = read;
                if (favorites.Courses.Count == 0 || favorites.Invalid != 0) InvalidateFavorites();
                else cache = new CachedFavorites(http, batchId, timestamp, favorites);
            }
        }
        return favorites;
    }

    private void ExpireSession()
    {
        lock (cacheGate)
        {
            if (sessionExpired) return;
            sessionExpired = true;
            InvalidateFavorites();
        }
        var wasSelecting = selecting;
        StopSelectClass();
        messenger.Send(new SessionExpiredMessage());
        if (!wasSelecting) ShowExpiredBanner();
    }

    private void ShowExpiredBanner() => messenger.Send(new SystemBannerMessage(
        "登录已失效，请重新登录", SystemBannerSeverity.Error));

    // One poll, also usable with an in-memory handler without starting a background loop.
    internal async Task<bool> RefreshFavoritesAsync(CancellationToken token)
    {
        var batchId = batch?.batchId;
        if (sessionExpired || string.IsNullOrWhiteSpace(batchId)) return false;
        try
        {
            await ReadAndCacheAsync(client, batchId, token);
            token.ThrowIfCancellationRequested();
            pollWarningShown = false;
            return !sessionExpired;
        }
        catch (SessionExpiredException)
        {
            token.ThrowIfCancellationRequested();
            ExpireSession();
            return false;
        }
        catch (FavoriteCoursesException error)
        {
            token.ThrowIfCancellationRequested();
            if (!pollWarningShown && !selecting)
            {
                pollWarningShown = true;
                messenger.Send(new SystemBannerMessage($"保活暂时失败：{error.Message}", SystemBannerSeverity.Warning));
            }
            return true;
        }
    }

    internal async Task StartKeepOnlineAsync()
    {
        await pollGate.WaitAsync();
        try
        {
            if (!pollTask.IsCompleted || sessionExpired) return;
            pollCancellation?.Dispose();
            pollCancellation = new CancellationTokenSource();
            var token = pollCancellation.Token;
            pollWarningShown = false;
            pollTask = Task.Run(() => PollAsync(token));
        }
        finally { pollGate.Release(); }
    }

    internal async Task StopKeepOnlineAsync()
    {
        await pollGate.WaitAsync();
        try
        {
            if (pollCancellation == null) return;
            pollCancellation.Cancel();
            await pollTask;
            pollCancellation.Dispose();
            pollCancellation = null;
        }
        finally { pollGate.Release(); }
    }

    private async Task PollAsync(CancellationToken token)
    {
        try
        {
            while (await RefreshFavoritesAsync(token))
            {
                await Task.Delay(1500, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            InvalidateFavorites();
            logger.WriteLine($"保活停止：{error.GetType().Name}");
        }
    }
}
