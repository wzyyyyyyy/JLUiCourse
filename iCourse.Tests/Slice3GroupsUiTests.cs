using System.Globalization;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Messaging;
using iCourse.Messages;
using iCourse.Models;
using iCourse.Services;
using iCourse.Tests.Fakes;
using iCourse.ViewModels;
using iCourse.Views;

namespace iCourse.Tests;

public sealed class Slice3GroupsUiTests
{
    private const string RiskText = "风险：严格优先级可能错过备选，略微增加组内一门都选不上的风险。";

    [Fact]
    public async Task GroupsAndEnrolled_RequireConfirmedBatchAndIdleState()
    {
        var api = new FakeGroupsApi();
        var dialogs = new FakeGroupsDialogService();
        var (vm, messenger) = CreateViewModel(api, dialogs);

        Assert.False(vm.CanEditGroups);
        Assert.False(vm.CanManageEnrolled);
        Assert.False(vm.CanCheckSchedule);
        Assert.False(vm.CanViewFavorites);
        Assert.False(vm.EditGroupsCommand.CanExecute(null));
        Assert.False(vm.ManageEnrolledCommand.CanExecute(null));
        Assert.False(vm.CheckScheduleConflictsCommand.CanExecute(null));
        Assert.False(vm.ViewFavoritesCommand.CanExecute(null));
        await vm.EditGroupsCommand.ExecuteAsync(null);
        await vm.ManageEnrolledCommand.ExecuteAsync(null);
        await vm.CheckScheduleConflictsCommand.ExecuteAsync(null);
        await vm.ViewFavoritesCommand.ExecuteAsync(null);
        Assert.Equal(0, api.GetGroupsCallCount);
        Assert.Equal(0, api.GetEnrolledCallCount);
        Assert.Equal(0, api.GetRecommendedCallCount);
        Assert.Equal(0, dialogs.ShowEnrolledCallCount);
        Assert.Equal(0, dialogs.ScheduleReportCallCount);

        messenger.Send(new BatchConfirmationPendingMessage([new BatchInfo { batchId = "b1" }], "待确认"));
        Assert.False(vm.CanEditGroups);
        Assert.False(vm.CanManageEnrolled);
        Assert.False(vm.CanCheckSchedule);

        api.GroupsEnabled = true;
        messenger.Send(new SetBatchFinishedMessage(new BatchInfo { batchId = "b1" }));
        Assert.True(vm.IsGroupsEnabled);
        Assert.True(vm.IsPriorityCourseEnabled);
        Assert.True(vm.CanEditGroups);
        Assert.True(vm.CanManageEnrolled);
        Assert.True(vm.CanCheckSchedule);
        Assert.True(vm.CanViewFavorites);
        Assert.True(vm.EditGroupsCommand.CanExecute(null));
        Assert.True(vm.ManageEnrolledCommand.CanExecute(null));
        Assert.True(vm.CheckScheduleConflictsCommand.CanExecute(null));
        Assert.True(vm.ViewFavoritesCommand.CanExecute(null));
        Assert.Contains("已启用", vm.GroupsStatusText);
        Assert.Contains("未分组照常独立选", vm.GroupsStatusText);
        Assert.True(vm.IsBannerWarning);
        Assert.Contains("未分组收藏也会一并提交", vm.BannerText);

        messenger.Send(new SessionExpiredMessage());
        Assert.False(vm.CanEditGroups);
        Assert.False(vm.CanManageEnrolled);
        Assert.False(vm.CanCheckSchedule);
        Assert.False(vm.CanViewFavorites);
    }

    [Fact]
    public async Task SaveGroups_AllowsUngroupedPriorityOnStart_AndCancelOrDisablePreserves()
    {
        var api = new FakeGroupsApi();
        var dialogs = new FakeGroupsDialogService();
        var (vm, messenger) = CreateViewModel(api, dialogs);
        messenger.Send(new SetBatchFinishedMessage(new BatchInfo { batchId = "b1" }));

        Assert.False(vm.IsGroupsEnabled);
        Assert.True(vm.IsPriorityCourseEnabled);
        Assert.Contains("未启用", vm.GroupsStatusText);

        vm.PriorityCourseId = " 00123 ";
        var enabledPlan = new SelectionPlan(true, [new SelectionGroup("通识", 1, ["c1", "c2"])]);
        dialogs.EditGroupsResult = Task.FromResult<SelectionPlan?>(enabledPlan);
        await vm.EditGroupsCommand.ExecuteAsync(null);

        Assert.Equal(1, api.GetGroupsCallCount);
        Assert.Same(enabledPlan, Assert.Single(api.SavedPlans));
        Assert.True(vm.IsGroupsEnabled);
        Assert.True(vm.IsPriorityCourseEnabled);
        Assert.Contains("未分组照常独立选", vm.GroupsStatusText);
        Assert.Contains("单班优先仅用于未分组", vm.BannerText);
        Assert.True(vm.IsBannerInfo);

        await vm.StartSelectCourseCommand.ExecuteAsync(null);
        Assert.Equal("00123", api.PriorityCourseId);
        Assert.Equal(0, api.GetEnrolledCallCount);
        Assert.Equal(0, api.GetRecommendedCallCount);

        // Cancel preserves current state and does not save.
        dialogs.EditGroupsResult = Task.FromResult<SelectionPlan?>(null);
        await vm.EditGroupsCommand.ExecuteAsync(null);
        Assert.Single(api.SavedPlans);
        Assert.True(vm.IsGroupsEnabled);

        // Disabling keeps single-class priority usable.
        var disabledPlan = new SelectionPlan(false, enabledPlan.Groups);
        dialogs.EditGroupsResult = Task.FromResult<SelectionPlan?>(disabledPlan);
        await vm.EditGroupsCommand.ExecuteAsync(null);
        Assert.Equal(2, api.SavedPlans.Count);
        Assert.False(vm.IsGroupsEnabled);
        Assert.True(vm.IsPriorityCourseEnabled);
        await vm.StartSelectCourseCommand.ExecuteAsync(null);
        Assert.Equal("00123", api.PriorityCourseId);
    }

    [Fact]
    public async Task ViewFavorites_ReadsLiveReadOnlyDetails_AndHandlesErrorAndExpiry()
    {
        var api = new FakeGroupsApi
        {
            Courses =
            [
                new Course { CourseId = "fav-1", Name = "大学物理", TeacherName = "李老师", ClassLocation = "1-16周 周二 1-2节" },
                new Course { CourseId = "fav-2", Name = "线性代数", TeacherName = "", ClassLocation = "" }
            ]
        };
        var dialogs = new FakeGroupsDialogService();
        var (vm, messenger) = CreateViewModel(api, dialogs);
        messenger.Send(new SetBatchFinishedMessage(new BatchInfo { batchId = "b1" }));

        await vm.ViewFavoritesCommand.ExecuteAsync(null);
        Assert.False(vm.IsViewingFavorites);
        Assert.Equal(1, api.GetGroupsCallCount);
        Assert.Empty(api.SavedPlans);
        var entry = Assert.Single(dialogs.ScheduleReports);
        Assert.Equal("收藏课程列表", entry.Title);
        Assert.Contains("共 2 个教学班", entry.Report);
        Assert.Contains("大学物理  ·  班号：fav-1  ·  教师：李老师  ·  时间地点：1-16周 周二 1-2节", entry.Report);
        Assert.Contains("线性代数  ·  班号：fav-2  ·  教师：未提供  ·  时间地点：时间地点未提供", entry.Report);

        // Live refresh picks up updated favorites immediately.
        api.Courses = [];
        await vm.ViewFavoritesCommand.ExecuteAsync(null);
        Assert.Equal(2, api.GetGroupsCallCount);
        Assert.Contains("共 0 个教学班", dialogs.ScheduleReports.Last().Report);

        // Error normalizes trailing period cleanly without "。。".
        api.FailGroups = true;
        await vm.ViewFavoritesCommand.ExecuteAsync(null);
        Assert.False(vm.IsViewingFavorites);
        Assert.True(vm.IsBannerError);
        Assert.DoesNotContain("。。", vm.BannerText);
        Assert.Contains("读取收藏列表失败：groups boom。", vm.BannerText);
        Assert.True(vm.CanViewFavorites);

        // Session expiry during fetch skips opening report.
        api.FailGroups = false;
        api.HoldScheduleFetchOpen();
        var pending = vm.ViewFavoritesCommand.ExecuteAsync(null);
        messenger.Send(new SessionExpiredMessage());
        api.CompleteScheduleFetch();
        await pending;
        Assert.Equal(2, dialogs.ScheduleReportCallCount);
        Assert.False(vm.IsViewingFavorites);
        Assert.Contains("重新登录", vm.BannerText);
    }

    [Fact]
    public async Task CheckScheduleConflicts_IncludesRecommendedNamesAndTimes_AndHandlesSingleSourceFailure()
    {
        var api = new FakeGroupsApi
        {
            Courses = [new Course { CourseId = "f1", Name = "收藏课", ClassLocation = "1-16周 周一 1-2节" }],
            Enrolled = [new Course { CourseId = "e1", Name = "已选课", ClassLocation = "1-16周 周二 3-4节" }],
            Recommended =
            [
                new Course { CourseId = "r1", Name = "推荐高等数学", TeacherName = "王老师", ClassLocation = "1-16周 周三 5-6节 逸夫楼" },
                new Course { CourseId = "r2", Name = "推荐高等数学", TeacherName = "赵老师", ClassLocation = "1-16周 周四 7-8节 逸夫楼" }
            ]
        };
        var dialogs = new FakeGroupsDialogService();
        var (vm, messenger) = CreateViewModel(api, dialogs);
        messenger.Send(new SetBatchFinishedMessage(new BatchInfo { batchId = "b1" }));

        await vm.CheckScheduleConflictsCommand.ExecuteAsync(null);
        Assert.False(vm.IsCheckingSchedule);
        Assert.Equal(1, api.GetGroupsCallCount);
        Assert.Equal(1, api.GetEnrolledCallCount);
        Assert.Equal(1, api.GetRecommendedCallCount);
        // Full success: explicit checked vs unchecked combinations, class-level recommended details & count.
        var fullReport = Assert.Single(dialogs.ScheduleReports).Report;
        Assert.Contains("推荐课程：2 个教学班（非已选）", fullReport);
        Assert.Contains("共 2 个教学班", fullReport);
        Assert.Contains("推荐高等数学  ·  班号：r1  ·  教师：王老师  ·  时间地点：1-16周 周三 5-6节 逸夫楼", fullReport);
        Assert.Contains("推荐高等数学  ·  班号：r2  ·  教师：赵老师  ·  时间地点：1-16周 周四 7-8节 逸夫楼", fullReport);
        Assert.Contains("非已选", fullReport);
        Assert.Contains("仅检查收藏与已选", fullReport);
        Assert.Contains("未检查已选课程内部", fullReport);
        Assert.Contains("推荐课程内部", fullReport);
        Assert.DoesNotContain("。。", fullReport);
        Assert.DoesNotContain("。，", fullReport);

        // Recommended fails with NotSupportedException (trailing period trimmed) -> shown once as 未读取.
        api.FailRecommended = true;
        await vm.CheckScheduleConflictsCommand.ExecuteAsync(null);
        Assert.False(vm.IsCheckingSchedule);
        Assert.True(vm.IsBannerWarning);
        var recFailedReport = dialogs.ScheduleReports.Last().Report;
        Assert.Contains("推荐课程：未读取（推荐接口不可用，未覆盖，非已选）", recFailedReport);
        Assert.DoesNotContain("推荐课程：0 个教学班", recFailedReport);
        Assert.DoesNotContain("推荐 0 门", recFailedReport);
        Assert.Contains("推荐未读取", recFailedReport);
        Assert.DoesNotContain("推荐课程列表（非已选）：读取失败", recFailedReport);
        Assert.DoesNotContain("。。", recFailedReport);
        Assert.DoesNotContain("。，", recFailedReport);
        Assert.Contains("未检查已选课程内部", recFailedReport);
        Assert.Contains("收藏与推荐", recFailedReport);
        Assert.Contains("已选与推荐", recFailedReport);

        // Favorites fails -> shown as 未读取, still reports enrolled & recommended.
        api.FailRecommended = false;
        api.FailGroups = true;
        await vm.CheckScheduleConflictsCommand.ExecuteAsync(null);
        Assert.False(vm.IsCheckingSchedule);
        var favFailedReport = dialogs.ScheduleReports.Last().Report;
        Assert.Contains("收藏课程：未读取（groups boom，未覆盖）", favFailedReport);
        Assert.DoesNotContain("收藏课程：0 个教学班", favFailedReport);
        Assert.Contains("推荐高等数学", favFailedReport);

        // Enrolled fails -> shown as 未读取, still reports favorites & recommended.
        api.FailGroups = false;
        api.FailEnrolled = true;
        await vm.CheckScheduleConflictsCommand.ExecuteAsync(null);
        Assert.False(vm.IsCheckingSchedule);
        var enrFailedReport = dialogs.ScheduleReports.Last().Report;
        Assert.Contains("已选课程：未读取（enrolled boom，未覆盖）", enrFailedReport);
        Assert.DoesNotContain("已选课程：0 个教学班", enrFailedReport);

        // All three fail -> every source shows 未读取, zero "0 个教学班", no conflict comparison run, error banner.
        api.FailGroups = true;
        api.FailEnrolled = true;
        api.FailRecommended = true;
        await vm.CheckScheduleConflictsCommand.ExecuteAsync(null);
        Assert.False(vm.IsCheckingSchedule);
        Assert.True(vm.IsBannerError);
        var allFailedReport = dialogs.ScheduleReports.Last().Report;
        Assert.Contains("收藏课程：未读取（groups boom，未覆盖）", allFailedReport);
        Assert.Contains("已选课程：未读取（enrolled boom，未覆盖）", allFailedReport);
        Assert.Contains("推荐课程：未读取（推荐接口不可用，未覆盖，非已选）", allFailedReport);
        Assert.Contains("本次未执行任何课程组合的冲突比较", allFailedReport);
        Assert.DoesNotContain("收藏课程：0 个教学班", allFailedReport);
        Assert.DoesNotContain("已选课程：0 个教学班", allFailedReport);
        Assert.DoesNotContain("推荐课程：0 个教学班", allFailedReport);
        Assert.DoesNotContain("推荐课程列表（非已选）", allFailedReport);
        Assert.DoesNotContain("。。", allFailedReport);
        Assert.DoesNotContain("。，", allFailedReport);
    }

    [Fact]
    public async Task MutualExclusion_ImmediateSelectionAndScheduledWaitBlockAllOtherActions()
    {
        var api = new FakeGroupsApi();
        var dialogs = new FakeGroupsDialogService();
        var (vm, messenger) = CreateViewModel(api, dialogs);
        messenger.Send(new SetBatchFinishedMessage(new BatchInfo { batchId = "b1" }));

        // Immediate selection running.
        api.HoldStartOpen();
        var run = vm.StartSelectCourseCommand.ExecuteAsync(null);
        AssertAllBlocked(vm);
        await vm.EditGroupsCommand.ExecuteAsync(null);
        await vm.ManageEnrolledCommand.ExecuteAsync(null);
        await vm.CheckScheduleConflictsCommand.ExecuteAsync(null);
        await vm.QueryCoursesCommand.ExecuteAsync(null);
        await vm.SwitchBatchCommand.ExecuteAsync(null);
        Assert.Equal(0, api.GetGroupsCallCount);
        Assert.Equal(0, api.GetEnrolledCallCount);
        Assert.Equal(0, api.GetRecommendedCallCount);
        Assert.Equal(0, dialogs.ShowEnrolledCallCount);
        Assert.Equal(0, dialogs.QueryCallCount);
        Assert.Equal(0, dialogs.BatchCallCount);
        api.CompleteStart();
        await run;
        AssertAllIdle(vm);

        // Scheduled wait active.
        vm.ScheduledStartText = "2099-12-31 23:59:59";
        var wait = vm.StartSelectCourseCommand.ExecuteAsync(null);
        Assert.True(vm.IsSelectionRunning);
        AssertAllBlocked(vm);
        await vm.EditGroupsCommand.ExecuteAsync(null);
        await vm.ManageEnrolledCommand.ExecuteAsync(null);
        await vm.CheckScheduleConflictsCommand.ExecuteAsync(null);
        await vm.QueryCoursesCommand.ExecuteAsync(null);
        await vm.SwitchBatchCommand.ExecuteAsync(null);
        Assert.Equal(0, api.GetGroupsCallCount);
        Assert.Equal(0, api.GetEnrolledCallCount);
        Assert.Equal(0, api.GetRecommendedCallCount);
        Assert.Equal(0, dialogs.ShowEnrolledCallCount);
        Assert.Equal(0, dialogs.QueryCallCount);
        Assert.Equal(0, dialogs.BatchCallCount);
        vm.StopSelectCourseCommand.Execute(null);
        await wait;
        AssertAllIdle(vm);
    }

    [Theory]
    [InlineData("groups")]
    [InlineData("enrolled")]
    [InlineData("schedule")]
    [InlineData("favorites")]
    [InlineData("query")]
    [InlineData("batch")]
    public async Task MutualExclusion_EachOperationBlocksStartScheduledAndOtherActions(string active)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var groupGate = new TaskCompletionSource<SelectionPlan?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var batchGate = new TaskCompletionSource<BatchInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = new FakeGroupsApi();
        if (active is "schedule" or "favorites") api.HoldScheduleFetchOpen();
        var dialogs = new FakeGroupsDialogService
        {
            EditGroupsResult = groupGate.Task,
            EnrolledResult = gate.Task,
            QueryResult = gate.Task,
            BatchResult = batchGate.Task
        };
        var (vm, messenger) = CreateViewModel(api, dialogs);
        messenger.Send(new SetBatchFinishedMessage(new BatchInfo { batchId = "b1" }));

        var activeTask = active switch
        {
            "groups" => vm.EditGroupsCommand.ExecuteAsync(null),
            "enrolled" => vm.ManageEnrolledCommand.ExecuteAsync(null),
            "schedule" => vm.CheckScheduleConflictsCommand.ExecuteAsync(null),
            "favorites" => vm.ViewFavoritesCommand.ExecuteAsync(null),
            "query" => vm.QueryCoursesCommand.ExecuteAsync(null),
            _ => vm.SwitchBatchCommand.ExecuteAsync(null)
        };

        AssertAllBlocked(vm);
        vm.ScheduledStartText = "2099-12-31 23:59:59";
        await vm.StartSelectCourseCommand.ExecuteAsync(null);
        await vm.EditGroupsCommand.ExecuteAsync(null);
        await vm.ManageEnrolledCommand.ExecuteAsync(null);
        await vm.CheckScheduleConflictsCommand.ExecuteAsync(null);
        await vm.ViewFavoritesCommand.ExecuteAsync(null);
        await vm.QueryCoursesCommand.ExecuteAsync(null);
        await vm.SwitchBatchCommand.ExecuteAsync(null);

        Assert.Equal(0, api.StartCallCount);
        Assert.Equal(active == "groups" ? 1 : 0, dialogs.EditGroupsCallCount);
        Assert.Equal(active == "enrolled" ? 1 : 0, dialogs.ShowEnrolledCallCount);
        Assert.Equal(active == "schedule" ? 1 : 0, api.GetEnrolledCallCount);
        Assert.Equal(active is "groups" or "schedule" or "favorites" ? 1 : 0, api.GetGroupsCallCount);
        Assert.Equal(active == "query" ? 1 : 0, dialogs.QueryCallCount);
        Assert.Equal(active == "batch" ? 1 : 0, dialogs.BatchCallCount);

        gate.SetResult();
        groupGate.SetResult(null);
        batchGate.SetResult(null);
        api.CompleteScheduleFetch();
        await activeTask;
        AssertAllIdle(vm);
    }

    [Fact]
    public async Task EditGroupsAndSchedule_SessionExpiryIgnoresResultAndFailuresRestoreIdleState()
    {
        var groupGate = new TaskCompletionSource<SelectionPlan?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = new FakeGroupsApi();
        var dialogs = new FakeGroupsDialogService { EditGroupsResult = groupGate.Task };
        var (vm, messenger) = CreateViewModel(api, dialogs);
        messenger.Send(new SetBatchFinishedMessage(new BatchInfo { batchId = "b1" }));

        var editing = vm.EditGroupsCommand.ExecuteAsync(null);
        messenger.Send(new SessionExpiredMessage());
        groupGate.SetResult(new SelectionPlan(true, [new SelectionGroup("G", 1, ["c1"])]));
        await editing;
        Assert.Empty(api.SavedPlans);
        Assert.False(vm.IsEditingGroups);
        Assert.True(vm.IsBannerError);
        Assert.Contains("重新登录", vm.BannerText);

        // Session expiry during schedule fetch skips opening report.
        messenger.Send(new SetBatchFinishedMessage(new BatchInfo { batchId = "b2" }));
        api.HoldScheduleFetchOpen();
        var checking = vm.CheckScheduleConflictsCommand.ExecuteAsync(null);
        messenger.Send(new SessionExpiredMessage());
        api.CompleteScheduleFetch();
        await checking;
        Assert.Equal(0, dialogs.ScheduleReportCallCount);
        Assert.False(vm.IsCheckingSchedule);
        Assert.True(vm.IsBannerError);
        Assert.Contains("重新登录", vm.BannerText);

        // Re-confirm batch, then simulate API/dialog errors.
        messenger.Send(new SetBatchFinishedMessage(new BatchInfo { batchId = "b3" }));
        api.FailGroups = true;
        await vm.EditGroupsCommand.ExecuteAsync(null);
        Assert.False(vm.IsEditingGroups);
        Assert.True(vm.IsBannerError);
        Assert.True(vm.CanEditGroups);

        dialogs.FailEnrolled = true;
        await vm.ManageEnrolledCommand.ExecuteAsync(null);
        Assert.False(vm.IsManagingEnrolled);
        Assert.True(vm.IsBannerError);
        Assert.True(vm.CanManageEnrolled);
    }

    [Fact]
    public void LoginControl_ExposesGroupsEnrolledScheduleButtonsPriorityAndUpgradeNotice()
    {
        var document = XDocument.Load(Path.Combine(FindRepoRoot(), "iCourse", "Views", "LoginControl.axaml"));
        var buttons = document.Descendants().Where(e => e.Name.LocalName == "Button").ToList();

        var groups = Assert.Single(buttons, b => Attr(b, "Content") == "选课组");
        Assert.Equal("{Binding AreAfterLoginButtonsVisible}", Attr(groups, "IsVisible"));
        Assert.Equal("{Binding CanEditGroups}", Attr(groups, "IsEnabled"));
        Assert.Equal("{Binding EditGroupsCommand}", Attr(groups, "Command"));
        Assert.Contains(RiskText, Attr(groups, "ToolTip.Tip") ?? string.Empty);

        var enrolled = Assert.Single(buttons, b => Attr(b, "Content") == "已选课程 / 退课");
        Assert.Equal("{Binding AreAfterLoginButtonsVisible}", Attr(enrolled, "IsVisible"));
        Assert.Equal("{Binding CanManageEnrolled}", Attr(enrolled, "IsEnabled"));
        Assert.Equal("{Binding ManageEnrolledCommand}", Attr(enrolled, "Command"));

        var schedule = Assert.Single(buttons, b => Attr(b, "Content") == "检查时间冲突");
        Assert.Equal("{Binding AreAfterLoginButtonsVisible}", Attr(schedule, "IsVisible"));
        Assert.Equal("{Binding CanCheckSchedule}", Attr(schedule, "IsEnabled"));
        Assert.Equal("{Binding CheckScheduleConflictsCommand}", Attr(schedule, "Command"));

        var favorites = Assert.Single(buttons, b => Attr(b, "Content") == "读取收藏列表");
        Assert.Equal("{Binding AreAfterLoginButtonsVisible}", Attr(favorites, "IsVisible"));
        Assert.Equal("{Binding CanViewFavorites}", Attr(favorites, "IsEnabled"));
        Assert.Equal("{Binding ViewFavoritesCommand}", Attr(favorites, "Command"));

        var priorityBox = Assert.Single(
            document.Descendants(),
            e => e.Name.LocalName == "TextBox" && Attr(e, "Text") == "{Binding PriorityCourseId, Mode=TwoWay}");
        Assert.Equal("{Binding IsPriorityCourseEnabled}", Attr(priorityBox, "IsEnabled"));

        var texts = document.Descendants()
            .Where(e => e.Name.LocalName == "TextBlock")
            .Select(e => Attr(e, "Text") ?? string.Empty)
            .ToArray();
        Assert.Contains("{Binding GroupsStatusText}", texts);
        Assert.Contains(texts, t => t.Contains("未分组照常独立选") && t.Contains("单班优先仅用于未分组"));
        Assert.Contains(texts, t => t.Contains("旧方案升级后") && t.Contains("未分组收藏也会一并提交"));
        Assert.Contains(RiskText, texts);
    }

    private static void AssertAllBlocked(MainWindowViewModel vm)
    {
        Assert.False(vm.CanStartSelection);
        Assert.False(vm.CanEditGroups);
        Assert.False(vm.CanManageEnrolled);
        Assert.False(vm.CanCheckSchedule);
        Assert.False(vm.CanViewFavorites);
        Assert.False(vm.CanEditSelectionOptions);
        Assert.False(vm.IsPriorityCourseEnabled);
        Assert.False(vm.StartSelectCourseCommand.CanExecute(null));
        Assert.False(vm.EditGroupsCommand.CanExecute(null));
        Assert.False(vm.ManageEnrolledCommand.CanExecute(null));
        Assert.False(vm.CheckScheduleConflictsCommand.CanExecute(null));
        Assert.False(vm.ViewFavoritesCommand.CanExecute(null));
        Assert.False(vm.QueryCoursesCommand.CanExecute(null));
        Assert.False(vm.SwitchBatchCommand.CanExecute(null));
    }

    private static void AssertAllIdle(MainWindowViewModel vm)
    {
        Assert.True(vm.CanStartSelection);
        Assert.True(vm.CanEditGroups);
        Assert.True(vm.CanManageEnrolled);
        Assert.True(vm.CanCheckSchedule);
        Assert.True(vm.CanViewFavorites);
        Assert.True(vm.CanEditSelectionOptions);
        Assert.True(vm.IsPriorityCourseEnabled);
        Assert.True(vm.StartSelectCourseCommand.CanExecute(null));
        Assert.True(vm.EditGroupsCommand.CanExecute(null));
        Assert.True(vm.ManageEnrolledCommand.CanExecute(null));
        Assert.True(vm.CheckScheduleConflictsCommand.CanExecute(null));
        Assert.True(vm.ViewFavoritesCommand.CanExecute(null));
        Assert.True(vm.QueryCoursesCommand.CanExecute(null));
        Assert.True(vm.SwitchBatchCommand.CanExecute(null));
    }

    internal static (MainWindowViewModel ViewModel, WeakReferenceMessenger Messenger) CreateViewModel(
        FakeGroupsApi api,
        FakeGroupsDialogService dialogs)
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var messenger = new WeakReferenceMessenger();
        var vm = new MainWindowViewModel(
            api,
            new UserCredentials(new FakeAppPaths(root)),
            dialogs,
            new ImmediateUiDispatcher(),
            messenger);
        return (vm, messenger);
    }

    internal static string? Attr(XElement element, string localName) =>
        element.Attributes().SingleOrDefault(a => a.Name.LocalName == localName)?.Value;

    internal static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "iCourse.sln"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new FileNotFoundException($"Could not locate iCourse.sln from {AppContext.BaseDirectory}.");
    }

    internal sealed class FakeGroupsApi : IJLUiCourseApi
    {
        private TaskCompletionSource? startGate;
        private TaskCompletionSource? scheduleGate;

        public bool UseFavoriteCache { get; set; }
        public string PriorityCourseId { get; set; } = string.Empty;
        public bool GroupsEnabled { get; set; }
        public bool FailGroups { get; set; }
        public bool FailEnrolled { get; set; }
        public bool FailRecommended { get; set; }
        public int StartCallCount { get; private set; }
        public int GetGroupsCallCount { get; private set; }
        public int GetEnrolledCallCount { get; private set; }
        public int GetRecommendedCallCount { get; private set; }
        public List<SelectionPlan> SavedPlans { get; } = [];
        public IReadOnlyList<Course> Courses { get; set; } =
            [new Course { CourseId = "c1", Name = "高数", TeacherName = "张老师" }, new Course { CourseId = "c2", Name = "线代" }];
        public IReadOnlyList<Course> Enrolled { get; set; } = [];
        public IReadOnlyList<Course> Recommended { get; set; } = [];
        public SelectionPlan Plan { get; set; } = new(false, []);

        public Task LoginAsync(string username, string password) => Task.CompletedTask;
        public Task StartSelectClassAsync()
        {
            StartCallCount++;
            return startGate?.Task ?? Task.CompletedTask;
        }
        public void StopSelectClass() { }
        public Task<List<Course>> QueryCoursesAsync(int index, int pageMaxSize) => Task.FromResult(new List<Course>());
        public Task<List<Course>> QueryCoursesAsync(int index, int pageMaxSize, string key) => Task.FromResult(new List<Course>());
        public Task AddToFavoritesAsync(Course course) => Task.CompletedTask;
        public Task SetBatchIdAsync(BatchInfo batch) => Task.CompletedTask;

        public async Task<(IReadOnlyList<Course> Courses, SelectionPlan Plan)> GetGroupsAsync()
        {
            GetGroupsCallCount++;
            if (scheduleGate is not null) await scheduleGate.Task;
            if (FailGroups) throw new InvalidOperationException("groups boom");
            return (Courses, Plan);
        }

        public void SaveGroups(SelectionPlan plan)
        {
            if (FailGroups) throw new InvalidOperationException("save failed");
            SavedPlans.Add(plan);
            Plan = plan;
            GroupsEnabled = plan.Enabled;
        }

        public async Task<IReadOnlyList<Course>> GetEnrolledAsync()
        {
            GetEnrolledCallCount++;
            if (scheduleGate is not null) await scheduleGate.Task;
            if (FailEnrolled) throw new InvalidOperationException("enrolled boom");
            return Enrolled;
        }

        public async Task<IReadOnlyList<Course>> GetRecommendedAsync()
        {
            GetRecommendedCallCount++;
            if (scheduleGate is not null) await scheduleGate.Task;
            if (FailRecommended) throw new NotSupportedException("推荐接口不可用。");
            return Recommended;
        }

        public void HoldStartOpen() => startGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void CompleteStart() => startGate?.TrySetResult();
        public void HoldScheduleFetchOpen() => scheduleGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void CompleteScheduleFetch()
        {
            var gate = scheduleGate;
            scheduleGate = null;
            gate?.TrySetResult();
        }
    }

    internal sealed class FakeGroupsDialogService : IDialogService
    {
        public int EditGroupsCallCount { get; private set; }
        public int ShowEnrolledCallCount { get; private set; }
        public int ScheduleReportCallCount => ScheduleReports.Count;
        public int QueryCallCount { get; private set; }
        public int BatchCallCount { get; private set; }
        public bool FailEnrolled { get; set; }
        public List<(string Title, string Report)> ScheduleReports { get; } = [];
        public Task<SelectionPlan?> EditGroupsResult { get; set; } = Task.FromResult<SelectionPlan?>(null);
        public Task EnrolledResult { get; set; } = Task.CompletedTask;
        public Task QueryResult { get; set; } = Task.CompletedTask;
        public Task<BatchInfo?> BatchResult { get; set; } = Task.FromResult<BatchInfo?>(null);

        public Task<SelectionPlan?> EditGroupsAsync(IReadOnlyList<Course> courses, SelectionPlan plan)
        {
            EditGroupsCallCount++;
            return EditGroupsResult;
        }

        public Task ShowEnrolledAsync(IJLUiCourseApi api)
        {
            ShowEnrolledCallCount++;
            return FailEnrolled ? Task.FromException(new InvalidOperationException("boom")) : EnrolledResult;
        }

        public Task ShowScheduleReportAsync(string title, string report)
        {
            ScheduleReports.Add((title, report));
            return Task.CompletedTask;
        }

        public Task ShowMessageAsync(string title, string message) => Task.CompletedTask;
        public Task<string?> ShowCaptchaAsync(string base64Image) => Task.FromResult<string?>(null);

        public Task<BatchInfo?> SelectBatchAsync(IReadOnlyList<BatchInfo> batches)
        {
            BatchCallCount++;
            return BatchResult;
        }

        public Task ShowQueryCoursesAsync()
        {
            QueryCallCount++;
            return QueryResult;
        }
    }
}

[Collection("Headless UI")]
public sealed class Slice3SelectionGroupsWindowTests(HeadlessFixture app)
{
    private const string RiskText = "风险：严格优先级可能错过备选，略微增加组内一门都选不上的风险。";

    [Fact]
    public Task RiskNotice_EditingAndValidation_ReturnExpectedPlan() => app.Run(async () =>
    {
        Course[] courses =
        [
            new() { CourseId = "c1", Name = "高数", TeacherName = "张老师" },
            new() { CourseId = "c2", Name = "线代", TeacherName = "" }
        ];
        var owner = new Window();
        var dialog = new SelectionGroupsWindow(courses, new SelectionPlan(false, []));
        try
        {
            owner.Show();
            var pending = dialog.ShowDialog<SelectionPlan?>(owner);
            Dispatcher.UIThread.RunJobs();

            var risk = dialog.FindControl<TextBlock>("RiskNotice")!;
            Assert.Equal(RiskText, risk.Text);

            var enable = dialog.FindControl<CheckBox>("EnablePlan")!;
            Assert.Contains("未分组照常独立选", enable.Content as string);
            var addGroup = dialog.FindControl<Button>("AddGroup")!;
            var groupPicker = dialog.FindControl<ComboBox>("GroupPicker")!;
            var groupTitle = dialog.FindControl<TextBox>("GroupTitle")!;
            var targetCount = dialog.FindControl<TextBox>("TargetCount")!;
            var availableList = dialog.FindControl<ListBox>("AvailableList")!;
            var memberList = dialog.FindControl<ListBox>("MemberList")!;
            var addCourse = dialog.FindControl<Button>("AddCourse")!;
            var moveUp = dialog.FindControl<Button>("MoveUp")!;
            var validation = dialog.FindControl<TextBlock>("ValidationMessage")!;
            var save = dialog.FindControl<Button>("SavePlan")!;

            // Enabled with 0 groups fails validation.
            enable.IsChecked = true;
            Click(save);
            Assert.Contains("至少新增一个选课组", validation.Text);
            Assert.False(pending.IsCompleted);

            // Add group, rename updates picker label cleanly without throwing.
            Click(addGroup);
            groupTitle.Text = " 理科组 ";
            Assert.Equal(" 理科组 ", Assert.IsType<TextBlock>(groupPicker.SelectedItem).Text);

            // Missing teacher formats cleanly.
            var items = availableList.ItemsSource!.Cast<string>().ToArray();
            Assert.Contains("线代  ·  c2", items);

            // Add both courses and reorder second above first.
            availableList.SelectedIndex = 0;
            Click(addCourse);
            availableList.SelectedIndex = 0;
            Click(addCourse);
            memberList.SelectedIndex = 1;
            Click(moveUp);

            // Reject invalid target counts such as "+1".
            targetCount.Text = "+1";
            Click(save);
            Assert.Contains("1 至 2", validation.Text);
            Assert.False(pending.IsCompleted);

            targetCount.Text = "1";
            Click(save);
            var saved = await pending.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.NotNull(saved);
            Assert.True(saved.Enabled);
            var group = Assert.Single(saved.Groups);
            Assert.Equal("理科组", group.Name);
            Assert.Equal(1, group.Limit);
            Assert.Equal(["c2", "c1"], group.CourseIds);
        }
        finally
        {
            if (dialog.IsVisible) dialog.Close();
            owner.Close();
        }
    });

    [Fact]
    public Task Cancel_ReturnsNull() => app.Run(async () =>
    {
        var owner = new Window();
        var dialog = new SelectionGroupsWindow([], new SelectionPlan(false, []));
        try
        {
            owner.Show();
            var pending = dialog.ShowDialog<SelectionPlan?>(owner);
            Click(dialog.FindControl<Button>("CancelPlan")!);
            Assert.Null(await pending.WaitAsync(TimeSpan.FromSeconds(2)));
        }
        finally
        {
            if (dialog.IsVisible) dialog.Close();
            owner.Close();
        }
    });

    [Fact]
    public Task LoginControl_LoggedInGroupsEnabled_FitsDefaultMainWindowSidebarWithoutScrolling() => app.Run(() =>
    {
        var mainWindowDoc = XDocument.Load(Path.Combine(
            Slice3GroupsUiTests.FindRepoRoot(), "iCourse", "Views", "MainWindow.axaml"));
        var rootGrid = Assert.Single(
            mainWindowDoc.Descendants(),
            e => e.Name.LocalName == "Grid" && e.Elements().Any(child => child.Name.LocalName == "LoginControl"));

        var columnDefs = Slice3GroupsUiTests.Attr(rootGrid, "ColumnDefinitions")!;
        var leftWidth = double.Parse(columnDefs.Split(',')[0].Trim(), CultureInfo.InvariantCulture);
        var margin = Thickness.Parse(Slice3GroupsUiTests.Attr(rootGrid, "Margin")!);
        var controlHeight = 600 - (margin.Top + margin.Bottom);

        var api = new Slice3GroupsUiTests.FakeGroupsApi { GroupsEnabled = true };
        var dialogs = new Slice3GroupsUiTests.FakeGroupsDialogService();
        var (vm, messenger) = Slice3GroupsUiTests.CreateViewModel(api, dialogs);
        messenger.Send(new SetBatchFinishedMessage(new BatchInfo { batchId = "b1" }));
        Assert.True(vm.AreAfterLoginButtonsVisible);
        Assert.True(vm.IsGroupsEnabled);

        var control = new LoginControl { DataContext = vm };
        var window = new Window
        {
            Width = leftWidth,
            Height = controlHeight,
            Content = control
        };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.Equal(leftWidth, window.ClientSize.Width, precision: 1);
            Assert.Equal(controlHeight, window.ClientSize.Height, precision: 1);

            var scroller = Assert.Single(
                control.GetVisualDescendants().OfType<ScrollViewer>(),
                s => s.TemplatedParent is null);
            Assert.True(
                scroller.Extent.Height <= scroller.Viewport.Height + 0.5,
                $"Settings ScrollViewer requires scrolling at {leftWidth}x{controlHeight}: " +
                $"Extent.Height={scroller.Extent.Height:F2}, Viewport.Height={scroller.Viewport.Height:F2}.");
            Assert.True(
                scroller.Extent.Width <= scroller.Viewport.Width + 1,
                $"Settings ScrollViewer overflows horizontally at {leftWidth}x{controlHeight}: " +
                $"Extent.Width={scroller.Extent.Width:F2}, Viewport.Width={scroller.Viewport.Width:F2}.");

            var buttons = control.GetVisualDescendants().OfType<Button>().ToArray();
            string[] requiredActions =
            [
                "切换批次",
                "开始选课",
                "查询课程",
                "读取收藏列表",
                "检查时间冲突",
                "选课组",
                "已选课程 / 退课"
            ];
            foreach (var label in requiredActions)
            {
                var button = Assert.Single(buttons, b => b.Content as string == label);
                Assert.True(button.IsEffectivelyVisible, $"Button '{label}' is not visible.");
                var topLeft = button.TranslatePoint(default, control);
                Assert.NotNull(topLeft);
                var bounds = new Rect(topLeft.Value, button.Bounds.Size);
                Assert.True(bounds.Width > 0 && bounds.Height > 0, $"Button '{label}' has empty bounds {bounds}.");
                Assert.True(
                    bounds.Left >= -0.5 && bounds.Top >= -0.5
                    && bounds.Right <= control.Bounds.Width + 0.5
                    && bounds.Bottom <= control.Bounds.Height + 0.5,
                    $"Button '{label}' bounds {bounds} exceed LoginControl size {control.Bounds.Size}.");
            }

            foreach (var hidden in new[] { "登录", "停止选课" })
            {
                var button = Assert.Single(buttons, b => b.Content as string == hidden);
                Assert.False(button.IsEffectivelyVisible, $"Button '{hidden}' should be hidden when idle after login.");
            }
        }
        finally
        {
            window.Close();
        }
    });

    private static void Click(Button button) =>
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
}
