using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Text;
using CommunityToolkit.Mvvm.Messaging;
using iCourse.Helpers;
using iCourse.Messages;
using iCourse.Models;
using iCourse.Services;
using iCourse.Tests.Fakes;

namespace iCourse.Tests.Helpers;

public sealed class SelectionGroupSlice2Tests
{
    [Fact]
    public async Task InterfaceDefaults_MinimalImplementationExposesDisabledAndNotSupported()
    {
        IJLUiCourseApi api = new MinimalApi();

        Assert.False(api.GroupsEnabled);
        await Assert.ThrowsAsync<NotSupportedException>(() => api.GetGroupsAsync());
        Assert.Throws<NotSupportedException>(() => api.SaveGroups(new SelectionPlan(false, [])));
        await Assert.ThrowsAsync<NotSupportedException>(() => api.GetEnrolledAsync());
        await Assert.ThrowsAsync<NotSupportedException>(() => api.WithdrawAsync(new Course()));
    }

    [Fact]
    public void Store_IsolatesByAccountAndBatch_WithoutPlaintextIdentifiersOrCollisions()
    {
        using var dir = new TempDir();
        var store = new SelectionGroupStore(dir.Path);

        const string account = "secret-stu-20240001";
        const string batchA = "batch-alpha-2026";
        const string batchB = "batch-beta-2026";

        var key1 = SelectionGroupStore.ComputeScopeKey("a", "bc");
        var key2 = SelectionGroupStore.ComputeScopeKey("ab", "c");
        Assert.NotEqual(key1, key2);

        store.SavePlan(account, batchA, new SelectionPlan(true, [new SelectionGroup("G1", 1, ["C1", "C2"])]));
        store.RecordSucceeded(account, batchA, "C1");

        // Same account, different batch must be completely isolated.
        var otherBatch = store.Load(account, batchB);
        Assert.Equal(SelectionPlanStatus.Missing, otherBatch.Status);
        Assert.Empty(otherBatch.SucceededCourseIds);

        // Different account, same batch must be completely isolated.
        var otherAccount = store.Load("other-stu", batchA);
        Assert.Equal(SelectionPlanStatus.Missing, otherAccount.Status);
        Assert.Empty(otherAccount.SucceededCourseIds);

        var filePath = store.GetFilePath(account, batchA);
        var fileName = Path.GetFileName(filePath);
        var content = File.ReadAllText(filePath, Encoding.UTF8);

        Assert.DoesNotContain(account, fileName, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(batchA, fileName, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(account, content, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(batchA, content, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("password", content, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("token", content, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Store_MissingDoesNotCreateFiles_AndDisabledEmptyPlanIsValid()
    {
        using var dir = new TempDir();
        var store = new SelectionGroupStore(dir.Path);

        var missing = store.Load("u1", "b1");
        Assert.Equal(SelectionPlanStatus.Missing, missing.Status);
        Assert.False(missing.Plan.Enabled);
        Assert.Empty(missing.Plan.Groups);
        Assert.False(Directory.Exists(Path.Combine(dir.Path, "SelectionGroups")));

        // Recording success without any group file is a no-op and creates nothing.
        store.RecordSucceeded("u1", "b1", "C1");
        store.ForgetSucceeded("u1", "b1", "C1");
        Assert.False(Directory.Exists(Path.Combine(dir.Path, "SelectionGroups")));

        store.SavePlan("u1", "b1", new SelectionPlan(false, []));
        var loaded = store.Load("u1", "b1");
        Assert.Equal(SelectionPlanStatus.Valid, loaded.Status);
        Assert.False(loaded.Plan.Enabled);
        Assert.Empty(loaded.Plan.Groups);
    }

    [Fact]
    public void Store_ValidationRejectsEmptyDuplicatesAndInvalidLimits()
    {
        Assert.Throws<SelectionGroupException>(() =>
            SelectionGroupStore.NormalizeAndValidate(new SelectionPlan(true, [])));

        Assert.Throws<SelectionGroupException>(() =>
            SelectionGroupStore.NormalizeAndValidate(new SelectionPlan(true, [new SelectionGroup("  ", 1, ["C1"])])));

        Assert.Throws<SelectionGroupException>(() =>
            SelectionGroupStore.NormalizeAndValidate(new SelectionPlan(true, [
                new SelectionGroup("GroupA", 1, ["C1"]),
                new SelectionGroup("groupa", 1, ["C2"])
            ])));

        Assert.Throws<SelectionGroupException>(() =>
            SelectionGroupStore.NormalizeAndValidate(new SelectionPlan(true, [new SelectionGroup("G", 1, [])])));

        Assert.Throws<SelectionGroupException>(() =>
            SelectionGroupStore.NormalizeAndValidate(new SelectionPlan(true, [new SelectionGroup("G", 1, [" "])])));

        Assert.Throws<SelectionGroupException>(() =>
            SelectionGroupStore.NormalizeAndValidate(new SelectionPlan(true, [new SelectionGroup("G", 1, ["C1", "C1"])])));

        Assert.Throws<SelectionGroupException>(() =>
            SelectionGroupStore.NormalizeAndValidate(new SelectionPlan(true, [
                new SelectionGroup("G1", 1, ["C1"]),
                new SelectionGroup("G2", 1, ["C1"])
            ])));

        Assert.Throws<SelectionGroupException>(() =>
            SelectionGroupStore.NormalizeAndValidate(new SelectionPlan(true, [new SelectionGroup("G", 0, ["C1"])])));

        Assert.Throws<SelectionGroupException>(() =>
            SelectionGroupStore.NormalizeAndValidate(new SelectionPlan(true, [new SelectionGroup("G", 2, ["C1"])])));
    }

    [Fact]
    public void Store_NormalizesAndDefensivelyCopiesArrays()
    {
        using var dir = new TempDir();
        var store = new SelectionGroupStore(dir.Path);
        var ids = new[] { " C1 ", " C2 " };
        var plan = new SelectionPlan(true, [new SelectionGroup(" 主组 ", 1, ids)]);

        store.SavePlan("u1", "b1", plan);
        ids[0] = "MUTATED";

        var loaded = store.Load("u1", "b1");
        Assert.Equal(SelectionPlanStatus.Valid, loaded.Status);
        var group = Assert.Single(loaded.Plan.Groups);
        Assert.Equal("主组", group.Name);
        Assert.Equal(["C1", "C2"], group.CourseIds);
    }

    [Fact]
    public void Store_PreservesSucceededAcrossSave_AndRefusesOverwriteWhenCorrupt()
    {
        using var dir = new TempDir();
        var store = new SelectionGroupStore(dir.Path);

        store.SavePlan("u1", "b1", new SelectionPlan(true, [new SelectionGroup("G", 1, ["C1", "C2"])]));
        store.RecordSucceeded("u1", "b1", "C1");

        // Editing the plan must retain already-succeeded course records.
        store.SavePlan("u1", "b1", new SelectionPlan(true, [new SelectionGroup("G", 2, ["C1", "C2", "C3"])]));
        var reloaded = store.Load("u1", "b1");
        Assert.Contains("C1", reloaded.SucceededCourseIds);

        store.ForgetSucceeded("u1", "b1", "C1");
        Assert.Empty(store.Load("u1", "b1").SucceededCourseIds);

        // Corrupting the file must fail closed and refuse silent overwrite.
        File.WriteAllText(store.GetFilePath("u1", "b1"), "{broken-json", Encoding.UTF8);
        var corrupt = store.Load("u1", "b1");
        Assert.Equal(SelectionPlanStatus.Corrupt, corrupt.Status);
        Assert.Throws<SelectionGroupException>(() =>
            store.SavePlan("u1", "b1", new SelectionPlan(false, [])));
    }

    [Theory]
    [InlineData("""{"version":2,"enabled":false,"groups":[]}""")]
    [InlineData("""{"version":1,"enabled":"true","groups":[]}""")]
    [InlineData("""{"version":1,"enabled":true,"groups":[]}""")]
    [InlineData("""{"version":1,"enabled":true,"groups":[{"name":"G","limit":2,"courseIds":["C1"]}]}""")]
    [InlineData("""{"version":1,"enabled":true,"groups":[{"name":"G","limit":1,"courseIds":["C1","C1"]}]}""")]
    [InlineData("""{"version":1,"enabled":false,"groups":[],"succeededCourseIds":[123]}""")]
    [InlineData("""{"version":1,"enabled":false,"enabled":true,"groups":[]}""")]
    public void Store_TamperedOrInvalidSchema_ReturnsCorrupt(string rawJson)
    {
        using var dir = new TempDir();
        var store = new SelectionGroupStore(dir.Path);
        var path = store.GetFilePath("u1", "b1");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, rawJson, Encoding.UTF8);

        Assert.Equal(SelectionPlanStatus.Corrupt, store.Load("u1", "b1").Status);
    }

    [Fact]
    public void ResolveSchedule_IncludesUngrouped_ReordersOnlyUngroupedByPriority_AndPreventsGroupLeak()
    {
        var c1 = MakeCourse("C1");
        var c2 = MakeCourse("C2");
        var c3 = MakeCourse("C3");
        var c4 = MakeCourse("C4");
        var u1 = MakeCourse("U1");
        var u2 = MakeCourse("U2");
        var u3 = MakeCourse("U3");

        var plan = new SelectionPlan(true, [
            new SelectionGroup("G1", 1, ["C2", "C1"]),
            new SelectionGroup("G2", 2, ["C3", "C4"])
        ]);

        // C4 is absent from favorites and not succeeded -> must fail closed.
        Assert.Throws<SelectionGroupException>(() =>
            SelectionGroupStore.ResolveSchedule(plan, [c1, c2, c3, u1, u2], new HashSet<string>(StringComparer.Ordinal)));

        // When C4 is already succeeded (even if removed from favorites), quota is deducted and C4 is not flagged missing.
        // PriorityCourseId = "U3" only moves U3 to the front of ungrouped courses; group order stays intact.
        var schedule = SelectionGroupStore.ResolveSchedule(
            plan,
            [c1, c2, c3, u1, u2, u3],
            new HashSet<string>(StringComparer.Ordinal) { "C4" },
            priorityCourseId: "U3");

        Assert.Equal(["C2", "C1", "C3", "U3", "U1", "U2"], schedule.Courses.Select(c => c.CourseId).ToArray());
        Assert.Equal(0, schedule.SatisfiedGroups);
        Assert.Equal(3, schedule.UngroupedCount);
        Assert.Equal(2, schedule.EffectiveGroups.Count);
        Assert.Equal(["C2", "C1"], schedule.EffectiveGroups[0].CourseIds);
        Assert.Equal(1, schedule.EffectiveGroups[0].Limit);
        Assert.Equal(["C3"], schedule.EffectiveGroups[1].CourseIds);
        Assert.Equal(1, schedule.EffectiveGroups[1].Limit);

        // PriorityCourseId targeting a grouped course must not alter group order or leak it into ungrouped.
        var groupPriority = SelectionGroupStore.ResolveSchedule(
            plan,
            [c1, c2, c3, c4, u1, u2],
            new HashSet<string>(StringComparer.Ordinal) { "C2", "C4" },
            priorityCourseId: "C1");
        Assert.Equal(1, groupPriority.SatisfiedGroups);
        Assert.Equal(2, groupPriority.UngroupedCount);
        Assert.Single(groupPriority.EffectiveGroups);
        Assert.Equal("G2", groupPriority.EffectiveGroups[0].Name);
        Assert.Equal(["C3", "U1", "U2"], groupPriority.Courses.Select(c => c.CourseId).ToArray());

        // When ALL groups are satisfied, ungrouped courses still run and NO satisfied group members leak.
        var allSatisfied = SelectionGroupStore.ResolveSchedule(
            plan,
            [c1, c2, c3, c4, u1, u2],
            new HashSet<string>(StringComparer.Ordinal) { "C2", "C3", "C4" },
            priorityCourseId: "U2");
        Assert.Equal(2, allSatisfied.SatisfiedGroups);
        Assert.Empty(allSatisfied.EffectiveGroups);
        Assert.Equal(2, allSatisfied.UngroupedCount);
        Assert.Equal(["U2", "U1"], allSatisfied.Courses.Select(c => c.CourseId).ToArray());
    }

    [Fact]
    public async Task Api_GetGroupsAndSaveGroups_ReadFavoritesAndRespectScopeIsolation()
    {
        using var dir = new TempDir();
        var paths = new FakeAppPaths(dir.Path);
        var handler = new GroupTestHandler(FavoritesJson("C1", "C2", "C3"));
        using var fixture = CreateFixture(paths, handler, "stu-a", "batch-1");

        Assert.False(fixture.Api.GroupsEnabled);
        var (courses, emptyPlan) = await fixture.Api.GetGroupsAsync();
        Assert.Equal(["C1", "C2", "C3"], courses.Select(c => c.CourseId).ToArray());
        Assert.False(emptyPlan.Enabled);
        Assert.Empty(emptyPlan.Groups);

        var saved = new SelectionPlan(true, [new SelectionGroup("通识", 1, ["C1", "C2"])]);
        fixture.Api.SaveGroups(saved);
        Assert.True(fixture.Api.GroupsEnabled);

        var (_, loadedPlan) = await fixture.Api.GetGroupsAsync();
        Assert.True(loadedPlan.Enabled);
        var group = Assert.Single(loadedPlan.Groups);
        Assert.Equal("通识", group.Name);
        Assert.Equal(1, group.Limit);
        Assert.Equal(["C1", "C2"], group.CourseIds);

        // Different account on the same batch sees disabled/empty plan.
        using var otherUser = CreateFixture(paths, handler, "stu-b", "batch-1");
        Assert.False(otherUser.Api.GroupsEnabled);

        // Same account on a different batch sees disabled/empty plan.
        using var otherBatch = CreateFixture(paths, handler, "stu-a", "batch-2");
        Assert.False(otherBatch.Api.GroupsEnabled);

        // Stored files must not contain plaintext account, batch, or credential fields.
        var storageDir = Path.Combine(paths.DataDirectory, "SelectionGroups");
        foreach (var file in Directory.GetFiles(storageDir))
        {
            var name = Path.GetFileName(file);
            var text = File.ReadAllText(file, Encoding.UTF8);
            Assert.DoesNotContain("stu-a", name, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("batch-1", name, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("stu-a", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("batch-1", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("test-token", text, StringComparison.OrdinalIgnoreCase);
        }

        // Validation error translates to InvalidDataException.
        Assert.Throws<InvalidDataException>(() =>
            fixture.Api.SaveGroups(new SelectionPlan(true, [new SelectionGroup("Bad", 3, ["C1", "C2"])])));
    }

    [Fact]
    public async Task Api_StartSelect_EnabledSubmitsGroupedAndUngrouped_WithPriorityOnlyOnUngrouped()
    {
        using var dir = new TempDir();
        var paths = new FakeAppPaths(dir.Path);
        var handler = new GroupTestHandler(FavoritesJson("C1", "C2", "U1", "U2"));
        using var fixture = CreateFixture(paths, handler, "stu-a", "batch-1");
        fixture.Api.PriorityCourseId = "U2";

        // Enabled plan includes C1, C2 in G1 and leaves U1, U2 ungrouped.
        fixture.Api.SaveGroups(new SelectionPlan(true, [new SelectionGroup("G1", 2, ["C1", "C2"])]));
        await fixture.Api.StartSelectClassAsync();

        Assert.Equal(["C1", "C2", "U2", "U1"], fixture.StartedSnapshots.Select(s => s.CourseId).ToArray());
        Assert.Contains("C1", handler.SelectedCourseIds);
        Assert.Contains("C2", handler.SelectedCourseIds);
        Assert.Contains("U1", handler.SelectedCourseIds);
        Assert.Contains("U2", handler.SelectedCourseIds);

        // Disabling plan reverts to submitting all favorites (priority applied globally).
        var handler2 = new GroupTestHandler(FavoritesJson("C1", "C2", "U1"));
        using var fixture2 = CreateFixture(paths, handler2, "stu-a", "batch-1");
        fixture2.Api.PriorityCourseId = "U1";
        fixture2.Api.SaveGroups(new SelectionPlan(false, [new SelectionGroup("G1", 2, ["C1", "C2"])]));
        await fixture2.Api.StartSelectClassAsync();

        Assert.Equal(["U1", "C1", "C2"], fixture2.StartedSnapshots.Select(s => s.CourseId).ToArray());
        Assert.Equal(["C1", "C2", "U1"], handler2.SelectedCourseIds.OrderBy(id => id, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task Api_StartSelect_AllGroupsSatisfied_StillRunsUngroupedWithoutLeakingGroupMembers()
    {
        using var dir = new TempDir();
        var paths = new FakeAppPaths(dir.Path);

        // Run 1: G1 [C1, C2] limit 1 succeeds on C1; U1 succeeds too.
        var handler1 = new GroupTestHandler(FavoritesJson("C1", "C2", "U1", "U2"), succeedIds: ["C1"]);
        using (var run1 = CreateFixture(paths, handler1, "stu-indep", "batch-1"))
        {
            run1.Api.SaveGroups(new SelectionPlan(true, [new SelectionGroup("G1", 1, ["C1", "C2"])]));
            await run1.Api.StartSelectClassAsync();
        }

        // Run 2 (simulated restart): G1 is satisfied, so neither C1 nor C2 may leak even if PriorityCourseId targets C2.
        // Ungrouped U1, U2 must still run, with U2 prioritized ahead of U1.
        var handler2 = new GroupTestHandler(FavoritesJson("C1", "C2", "U1", "U2"), succeedIds: ["U2"]);
        using (var run2 = CreateFixture(paths, handler2, "stu-indep", "batch-1"))
        {
            run2.Api.PriorityCourseId = "C2";
            await run2.Api.StartSelectClassAsync();
            Assert.Equal(["U1", "U2"], run2.StartedSnapshots.Select(s => s.CourseId).ToArray());
            Assert.DoesNotContain("C1", handler2.SelectedCourseIds);
            Assert.DoesNotContain("C2", handler2.SelectedCourseIds);
            Assert.Contains("U1", handler2.SelectedCourseIds);
            Assert.Contains("U2", handler2.SelectedCourseIds);
        }

        // Run 3: PriorityCourseId = "U2" reorders ungrouped courses only.
        var handler3 = new GroupTestHandler(FavoritesJson("C1", "C2", "U1", "U2"), succeedIds: ["U2"]);
        using (var run3 = CreateFixture(paths, handler3, "stu-indep", "batch-1"))
        {
            run3.Api.PriorityCourseId = "U2";
            await run3.Api.StartSelectClassAsync();
            Assert.Equal(["U2", "U1"], run3.StartedSnapshots.Select(s => s.CourseId).ToArray());
            Assert.DoesNotContain("C1", handler3.SelectedCourseIds);
            Assert.DoesNotContain("C2", handler3.SelectedCourseIds);
        }
    }

    [Fact]
    public async Task Api_StartSelect_CorruptOrMissingCourse_FailsClosedAndNeverSelectsAll()
    {
        using var dir = new TempDir();
        var paths = new FakeAppPaths(dir.Path);

        // Missing favorite in enabled plan -> zero selection requests (neither grouped nor ungrouped), error banner.
        var missingHandler = new GroupTestHandler(FavoritesJson("C1", "C2", "U1"));
        using (var fixture = CreateFixture(paths, missingHandler, "stu-missing", "batch-1"))
        {
            fixture.Api.SaveGroups(new SelectionPlan(true, [new SelectionGroup("G1", 1, ["C1", "MISSING"])]));
            await fixture.Api.StartSelectClassAsync();

            Assert.Empty(missingHandler.SelectedCourseIds);
            var banner = Assert.Single(fixture.Banners);
            Assert.Equal(SystemBannerSeverity.Error, banner.Severity);
            Assert.Contains("MISSING", banner.Text);
        }

        // Corrupt JSON file -> GroupsEnabled stays true, GetGroupsAsync throws, selection sends zero HTTP calls.
        var store = new SelectionGroupStore(paths.DataDirectory);
        var corruptPath = store.GetFilePath("stu-corrupt", "batch-1");
        Directory.CreateDirectory(Path.GetDirectoryName(corruptPath)!);
        File.WriteAllText(corruptPath, "{not-valid-json", Encoding.UTF8);

        var corruptHandler = new GroupTestHandler(FavoritesJson("C1", "C2"));
        using (var fixture = CreateFixture(paths, corruptHandler, "stu-corrupt", "batch-1"))
        {
            Assert.True(fixture.Api.GroupsEnabled);
            await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Api.GetGroupsAsync());
            await fixture.Api.StartSelectClassAsync();

            Assert.Empty(corruptHandler.SelectedCourseIds);
            Assert.Equal(0, corruptHandler.FavoriteCalls);
            var banner = Assert.Single(fixture.Banners);
            Assert.Equal(SystemBannerSeverity.Error, banner.Severity);
        }
    }

    [Fact]
    public async Task Api_RestartAfterSuccess_DeductsQuota_AndForgetGroupSuccessRestoresQuota()
    {
        using var dir = new TempDir();
        var paths = new FakeAppPaths(dir.Path);

        // Run 1: group [C1, C2] with limit 1 succeeds on C1.
        var handler1 = new GroupTestHandler(FavoritesJson("C1", "C2"), succeedIds: ["C1"]);
        using (var run1 = CreateFixture(paths, handler1, "stu-quota", "batch-1"))
        {
            run1.Api.SaveGroups(new SelectionPlan(true, [new SelectionGroup("G1", 1, ["C1", "C2"])]));
            await run1.Api.StartSelectClassAsync();
        }

        var store = new SelectionGroupStore(paths.DataDirectory);
        Assert.Contains("C1", store.Load("stu-quota", "batch-1").SucceededCourseIds);

        // Run 2 (simulated restart with brand-new JLUiCourseApi): quota is already 0, zero submissions.
        var handler2 = new GroupTestHandler(FavoritesJson("C1", "C2"), succeedIds: ["C2"]);
        using (var run2 = CreateFixture(paths, handler2, "stu-quota", "batch-1"))
        {
            await run2.Api.StartSelectClassAsync();
            Assert.Empty(handler2.SelectedCourseIds);
            var banner = Assert.Single(run2.Banners);
            Assert.Equal(SystemBannerSeverity.Info, banner.Severity);

            // Simulate successful withdrawal of C1 via the required private hook.
            InvokeForgetGroupSuccess(run2.Api, "C1");
            Assert.Empty(store.Load("stu-quota", "batch-1").SucceededCourseIds);

            // Next run can select again after withdrawal released the quota.
            await run2.Api.StartSelectClassAsync();
            Assert.NotEmpty(handler2.SelectedCourseIds);
        }
    }

    private static Course MakeCourse(string id) => new()
    {
        CourseId = id,
        Name = $"课程-{id}",
        SecretVal = $"sec-{id}",
        TeachingClassType = "XGKC"
    };

    private static string FavoritesJson(params string[] ids)
    {
        var rows = ids.Select(id =>
            $$"""{"JXBID":"{{id}}","KCM":"课程-{{id}}","secretVal":"sec-{{id}}","teachingClassType":"XGKC","KCXZ":"选修"}""");
        return $$"""{"code":200,"data":[{{string.Join(",", rows)}}]}""";
    }

    private static void InvokeForgetGroupSuccess(JLUiCourseApi api, string courseId)
    {
        var method = typeof(JLUiCourseApi).GetMethod(
            "ForgetGroupSuccess",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Missing private method ForgetGroupSuccess.");
        method.Invoke(api, [courseId]);
    }

    private static ApiFixture CreateFixture(
        IAppPaths paths,
        HttpMessageHandler handler,
        string username,
        string batchId)
    {
        Directory.CreateDirectory(paths.LogDirectory);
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
            messenger,
            paths);
        var http = new Http(TimeSpan.FromSeconds(5), logger, handler);
        SetPrivateField(api, "client", http);
        SetPrivateField(api, "username", username);
        SetPrivateField(api, "token", "test-token");
        SetPrivateField(api, "batch", new BatchInfo { batchId = batchId });
        return new ApiFixture(api, http, logger, messenger);
    }

    private static void SetPrivateField<T>(JLUiCourseApi api, string name, T value)
    {
        var field = typeof(JLUiCourseApi).GetField(
            name,
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Missing field {name}.");
        field.SetValue(api, value);
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "jluicourse-slice2-" + Guid.NewGuid().ToString("N"));

        public TempDir() => Directory.CreateDirectory(Path);

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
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
            messenger.Register<SystemBannerMessage>(recipient, (_, msg) => Banners.Enqueue(msg));
            messenger.Register<CourseSelectionRunStartedMessage>(recipient, (_, msg) =>
            {
                StartedSnapshots = msg.Snapshots;
            });
        }

        public JLUiCourseApi Api { get; }
        public ConcurrentQueue<SystemBannerMessage> Banners { get; } = new();
        public IReadOnlyList<CourseSelectionSnapshot> StartedSnapshots { get; private set; } = [];

        public void Dispose()
        {
            messenger.UnregisterAll(recipient);
            http.Dispose();
            logger.Dispose();
        }
    }

    private sealed class GroupTestHandler(string favoritesJson, string[]? succeedIds = null) : HttpMessageHandler
    {
        private readonly HashSet<string>? succeedSet = succeedIds is null
            ? null
            : new HashSet<string>(succeedIds, StringComparer.Ordinal);
        private int favoriteCalls;
        public int FavoriteCalls => Volatile.Read(ref favoriteCalls);
        public ConcurrentQueue<string> SelectedCourseIds { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (path == "/xsxk/sc/clazz/list")
            {
                Interlocked.Increment(ref favoriteCalls);
                return Ok(favoritesJson);
            }

            if (path == "/xsxk/sc/clazz/addxk")
            {
                var body = request.Content is null
                    ? string.Empty
                    : await request.Content.ReadAsStringAsync(cancellationToken);
                var clazzId = ExtractFormValue(body, "clazzId");
                SelectedCourseIds.Enqueue(clazzId);
                if (succeedSet is null || succeedSet.Contains(clazzId))
                {
                    return Ok("""{"code":200,"msg":"选课成功"}""");
                }
                return Ok("""{"code":500,"msg":"课容量已满"}""");
            }

            return Ok("""{"code":500,"msg":"未模拟接口"}""");
        }

        private static string ExtractFormValue(string form, string key)
        {
            foreach (var part in form.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var idx = part.IndexOf('=');
                if (idx <= 0) continue;
                var name = Uri.UnescapeDataString(part[..idx].Replace('+', ' '));
                if (name == key)
                {
                    return Uri.UnescapeDataString(part[(idx + 1)..].Replace('+', ' '));
                }
            }
            return string.Empty;
        }

        private static HttpResponseMessage Ok(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private sealed class MinimalApi : IJLUiCourseApi
    {
        public bool UseFavoriteCache { get; set; }
        public string PriorityCourseId { get; set; } = string.Empty;
        public Task LoginAsync(string username, string password) => Task.CompletedTask;
        public Task StartSelectClassAsync() => Task.CompletedTask;
        public void StopSelectClass() { }
        public Task<List<Course>> QueryCoursesAsync(int index, int pageMaxSize) => Task.FromResult(new List<Course>());
        public Task<List<Course>> QueryCoursesAsync(int index, int pageMaxSize, string key) => Task.FromResult(new List<Course>());
        public Task AddToFavoritesAsync(Course course) => Task.CompletedTask;
        public Task SetBatchIdAsync(BatchInfo batch) => Task.CompletedTask;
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
