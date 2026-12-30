using CommunityToolkit.Mvvm.Messaging;
using iCourse.Messages;
using iCourse.Models;
using iCourse.Services;
using iCourse.Tests.Fakes;
using iCourse.ViewModels;

namespace iCourse.Tests.ViewModels;

public sealed class MainWindowViewModelTests
{
    [Fact]
    public async Task Uncheck_OnlyPromptsAfterConfirmation_CancelPreservesBatchAndCanReopen()
    {
        var dialogs = new FakeDialogService();
        var (vm, messenger, api) = CreateViewModel(dialogs: dialogs);
        vm.AutoSelectBatch = true;
        vm.AutoSelectBatch = false;
        Assert.Empty(dialogs.BatchRequests);
        Assert.False(vm.SwitchBatchCommand.CanExecute(null));

        BatchInfo[] choices = [new() { batchId = "old" }, new() { batchId = "new" }];
        vm.AutoSelectBatch = true;
        messenger.Send(new SetBatchFinishedMessage(choices[0], choices));
        vm.AutoSelectBatch = false;
        Assert.Same(choices, Assert.Single(dialogs.BatchRequests));
        Assert.Empty(api.BatchChanges);
        Assert.True(vm.CanStartSelection);

        dialogs.Choice = Task.FromResult<BatchInfo?>(choices[1]);
        await vm.SwitchBatchCommand.ExecuteAsync(null);
        Assert.Equal(2, dialogs.BatchRequests.Count);
        Assert.Same(choices[1], Assert.Single(api.BatchChanges));
    }

    [Fact]
    public void AutomaticBatch_UncheckBeforeDispatch_PromptsOnceOnly()
    {
        var dialogs = new FakeDialogService();
        var dispatcher = new RecordingDispatcher();
        var (vm, messenger, _) = CreateViewModel(dispatcher: dispatcher, dialogs: dialogs);
        vm.AutoSelectBatch = true;
        var batch = new BatchInfo { batchId = "old" };
        messenger.Send(new SetBatchFinishedMessage(batch, [batch], Automatic: true));
        vm.AutoSelectBatch = false;
        Assert.Empty(dialogs.BatchRequests);
        dispatcher.Drain();
        Assert.Single(dialogs.BatchRequests);
        messenger.Send(new SetBatchFinishedMessage(batch, [batch]));
        dispatcher.Drain();
        Assert.Single(dialogs.BatchRequests);
    }

    [Fact]
    public async Task PendingBatch_RequiresManualConfirmation_CancelCanReopenAndSuccessRestoresActions()
    {
        var dialogs = new FakeDialogService();
        var (vm, messenger, api) = CreateViewModel(dialogs: dialogs);
        BatchInfo[] choices = [new() { batchId = "new" }];
        messenger.Send(new SetBatchFinishedMessage(new BatchInfo(), [new BatchInfo()]));
        messenger.Send(new BatchConfirmationPendingMessage(choices, "批次待确认"));
        Assert.False(vm.CanLogin);
        Assert.True(vm.IsBatchPickerVisible);
        Assert.True(vm.SwitchBatchCommand.CanExecute(null));
        Assert.False(vm.StartSelectCourseCommand.CanExecute(null));
        Assert.False(vm.QueryCoursesCommand.CanExecute(null));
        Assert.Empty(dialogs.BatchRequests);
        await vm.StartSelectCourseCommand.ExecuteAsync(null);
        await vm.QueryCoursesCommand.ExecuteAsync(null);
        Assert.Equal(0, api.StartCallCount);
        Assert.Equal(0, dialogs.QueryCount);
        await vm.SwitchBatchCommand.ExecuteAsync(null);
        Assert.Empty(api.BatchChanges);
        Assert.True(vm.SwitchBatchCommand.CanExecute(null));
        Assert.Equal("批次待确认", vm.BannerText);
        dialogs.Choice = Task.FromResult<BatchInfo?>(choices[0]);
        await vm.SwitchBatchCommand.ExecuteAsync(null);
        Assert.Equal(2, dialogs.BatchRequests.Count);
        Assert.All(dialogs.BatchRequests, request => Assert.Same(choices, request));
        Assert.Same(choices[0], Assert.Single(api.BatchChanges));
        Assert.False(vm.CanStartSelection);
        messenger.Send(new SetBatchFinishedMessage(choices[0], choices));
        Assert.False(vm.IsBannerVisible);
        Assert.True(vm.CanStartSelection);
        Assert.True(vm.QueryCoursesCommand.CanExecute(null));
    }

    [Fact]
    public async Task QueryInProgress_PreventsSwitchUntilDialogCloses()
    {
        var close = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dialogs = new FakeDialogService { Query = close.Task };
        var (vm, messenger, _) = CreateViewModel(dialogs: dialogs);
        messenger.Send(new SetBatchFinishedMessage(new BatchInfo()));
        var query = vm.QueryCoursesCommand.ExecuteAsync(null);
        Assert.False(vm.SwitchBatchCommand.CanExecute(null));
        await vm.SwitchBatchCommand.ExecuteAsync(null);
        Assert.Empty(dialogs.BatchRequests);
        close.SetResult();
        await query;
        Assert.True(vm.SwitchBatchCommand.CanExecute(null));
    }

    [Fact]
    public async Task SwitchBatch_ExcludesSelectionAndReentry_AndIgnoresExpiredChoice()
    {
        var choice = new TaskCompletionSource<BatchInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dialogs = new FakeDialogService { Choice = choice.Task };
        var (vm, messenger, api) = CreateViewModel(dialogs: dialogs);
        var batch = new BatchInfo { batchId = "batch" };
        messenger.Send(new SetBatchFinishedMessage(batch, [batch]));
        api.HoldStartOpen();
        var run = vm.StartSelectCourseCommand.ExecuteAsync(null);
        vm.AutoSelectBatch = true;
        vm.AutoSelectBatch = false;
        Assert.False(vm.SwitchBatchCommand.CanExecute(null));
        await vm.SwitchBatchCommand.ExecuteAsync(null);
        Assert.Empty(dialogs.BatchRequests);
        api.CompleteStart();
        await run;

        var switching = vm.SwitchBatchCommand.ExecuteAsync(null);
        Assert.False(vm.CanStartSelection);
        Assert.False(vm.QueryCoursesCommand.CanExecute(null));
        await vm.QueryCoursesCommand.ExecuteAsync(null);
        Assert.Equal(0, dialogs.QueryCount);
        await vm.StartSelectCourseCommand.ExecuteAsync(null);
        await vm.SwitchBatchCommand.ExecuteAsync(null);
        Assert.Single(dialogs.BatchRequests);
        Assert.Equal(1, api.StartCallCount);
        messenger.Send(new SessionExpiredMessage());
        choice.SetResult(batch);
        await switching;
        Assert.Empty(api.BatchChanges);
        Assert.False(vm.IsSwitchingBatch);
    }

    [Fact]
    public void InitialState_HidesProgressAndOnlyAllowsLogin()
    {
        var (viewModel, _, _) = CreateViewModel();

        Assert.False(viewModel.IsProgressVisible);
        Assert.Equal(0, viewModel.ProgressValue);
        Assert.True(viewModel.CanLogin);
        Assert.False(viewModel.AreAfterLoginButtonsVisible);
        Assert.False(viewModel.CanStartSelection);
        Assert.Empty(viewModel.CourseStatuses);
    }

    [Fact]
    public void ScavengeModeToggle_WritesThroughToSharedSelectionMode()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var mode = new CourseSelectionModeState();
        var viewModel = new MainWindowViewModel(
            new FakeApi(),
            new UserCredentials(new FakeAppPaths(root)),
            new FakeDialogService(),
            new ImmediateUiDispatcher(),
            new WeakReferenceMessenger(),
            mode);

        Assert.False(viewModel.IsScavengeMode);
        Assert.Equal(CourseSelectionMode.Rush, mode.Mode);

        viewModel.IsScavengeMode = true;
        Assert.Equal(CourseSelectionMode.Scavenge, mode.Mode);

        viewModel.IsScavengeMode = false;
        Assert.Equal(CourseSelectionMode.Rush, mode.Mode);
    }

    [Fact]
    public void LoginWithoutConfirmedBatch_KeepsLoginAvailableAndSelectionDisabled()
    {
        var (viewModel, messenger, _) = CreateViewModel();

        messenger.Send(new LoginSuccessMessage());

        Assert.True(viewModel.CanLogin);
        Assert.False(viewModel.AreAfterLoginButtonsVisible);
        Assert.False(viewModel.CanStartSelection);
        Assert.False(viewModel.StartSelectCourseCommand.CanExecute(null));

        messenger.Send(new SystemBannerMessage("选课批次设置失败", SystemBannerSeverity.Error));

        Assert.True(viewModel.CanLogin);
        Assert.False(viewModel.CanStartSelection);
    }

    [Fact]
    public void BatchConfirmed_EnablesSelectionOnUiThread()
    {
        var dispatcher = new RecordingDispatcher();
        var (viewModel, messenger, _) = CreateViewModel(dispatcher: dispatcher);

        messenger.Send(new SetBatchFinishedMessage(new BatchInfo { batchId = "batch" }));

        Assert.Equal(1, dispatcher.PostCount);
        Assert.True(viewModel.CanLogin);
        Assert.False(viewModel.AreAfterLoginButtonsVisible);
        dispatcher.Drain();
        Assert.False(viewModel.CanLogin);
        Assert.True(viewModel.AreAfterLoginButtonsVisible);
        Assert.True(viewModel.CanStartSelection);
        Assert.True(viewModel.StartSelectCourseCommand.CanExecute(null));
    }

    [Fact]
    public void EditableCredentials_WriteThroughToInjectedCredentials()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var credentials = new UserCredentials(new FakeAppPaths(root));
        var viewModel = new MainWindowViewModel(
            new FakeApi(),
            credentials,
            new FakeDialogService(),
            new ImmediateUiDispatcher(),
            new WeakReferenceMessenger());

        viewModel.Username = "student";
        viewModel.Password = "secret";
        viewModel.AutoLogin = true;
        viewModel.AutoSelectBatch = true;

        Assert.Equal("student", credentials.Username);
        Assert.Equal("secret", credentials.Password);
        Assert.Equal(OperatingSystem.IsWindows(), credentials.AutoLogin);
        Assert.Equal(credentials.AutoLogin, viewModel.AutoLogin);
        Assert.Equal(OperatingSystem.IsWindows(), viewModel.SupportsAutoLogin);
        Assert.True(credentials.AutoSelectBatch);
    }

    [Fact]
    public void RunStartedAndRepeatedStatusChanges_KeepOneStableRowPerCourse()
    {
        var (viewModel, messenger, _) = CreateViewModel();
        messenger.Send(new CourseSelectionRunStartedMessage(
            [Snapshot("course-1", CourseSelectionState.Waiting, version: 0)]));

        var originalRow = Assert.Single(viewModel.CourseStatuses);

        messenger.Send(new CourseSelectionStatusChangedMessage(
            Snapshot("course-1", CourseSelectionState.Racing, attemptCount: 1, version: 1)));
        messenger.Send(new CourseSelectionStatusChangedMessage(
            Snapshot("course-1", CourseSelectionState.BackingOff, attemptCount: 2, version: 2)));
        messenger.Send(new CourseSelectionStatusChangedMessage(
            Snapshot("unknown", CourseSelectionState.Racing, version: 1)));

        Assert.Same(originalRow, Assert.Single(viewModel.CourseStatuses));
        Assert.Equal(CourseSelectionState.BackingOff, originalRow.State);
        Assert.Equal("退避中", originalRow.StateText);
        Assert.Equal(2, originalRow.AttemptCount);
    }

    [Fact]
    public void RacingToSucceeded_UpdatesDetailsSummaryAndProgress()
    {
        var (viewModel, messenger, _) = CreateViewModel();
        messenger.Send(new CourseSelectionRunStartedMessage(
            [Snapshot("course-1", CourseSelectionState.Waiting, version: 0)]));
        messenger.Send(new CourseSelectionStatusChangedMessage(
            Snapshot("course-1", CourseSelectionState.Racing, attemptCount: 2, elapsedSeconds: 0.4, latestResult: "正在尝试", version: 1)));
        messenger.Send(new CourseSelectionStatusChangedMessage(
            Snapshot("course-1", CourseSelectionState.Succeeded, attemptCount: 3, elapsedSeconds: 1.24, latestResult: "选课成功", version: 2)));

        var row = Assert.Single(viewModel.CourseStatuses);
        Assert.Equal("成功", row.StateText);
        Assert.Equal(3, row.AttemptCount);
        Assert.Equal("1.2 秒", row.ElapsedText);
        Assert.Equal("选课成功", row.LatestResult);
        Assert.True(row.IsSucceeded);
        Assert.False(row.IsRacing);
        Assert.Equal(1, viewModel.TotalCount);
        Assert.Equal(0, viewModel.RunningCount);
        Assert.Equal(1, viewModel.SucceededCount);
        Assert.Equal(0, viewModel.FailedCount);
        Assert.Equal(100, viewModel.ProgressValue);
    }

    [Fact]
    public void MixedCourseStates_CalculateSummaryAndFinalProgress()
    {
        var (viewModel, messenger, _) = CreateViewModel();
        messenger.Send(new CourseSelectionRunStartedMessage(
        [
            Snapshot("success", CourseSelectionState.Waiting, version: 0),
            Snapshot("failure", CourseSelectionState.Waiting, version: 0),
            Snapshot("running", CourseSelectionState.Waiting, version: 0),
            Snapshot("cancelled", CourseSelectionState.Waiting, version: 0)
        ]));

        messenger.Send(new CourseSelectionStatusChangedMessage(Snapshot("success", CourseSelectionState.Succeeded, version: 1)));
        messenger.Send(new CourseSelectionStatusChangedMessage(Snapshot("failure", CourseSelectionState.Failed, version: 1)));
        messenger.Send(new CourseSelectionStatusChangedMessage(Snapshot("running", CourseSelectionState.Racing, version: 1)));
        messenger.Send(new CourseSelectionStatusChangedMessage(Snapshot("cancelled", CourseSelectionState.Cancelled, version: 1)));

        Assert.Equal(4, viewModel.TotalCount);
        Assert.Equal(1, viewModel.RunningCount);
        Assert.Equal(1, viewModel.SucceededCount);
        Assert.Equal(1, viewModel.FailedCount);
        Assert.Equal(75, viewModel.ProgressValue);
        Assert.True(viewModel.IsProgressVisible);
    }

    [Fact]
    public void StatusItem_IgnoresStaleAndPostFinalRegressionsButAcceptsSameFinalRefresh()
    {
        var item = new CourseSelectionStatusItem(
            Snapshot("course-1", CourseSelectionState.Waiting, latestResult: "等待开始", version: 0));
        var changedProperties = new List<string?>();
        item.PropertyChanged += (_, args) => changedProperties.Add(args.PropertyName);

        item.Apply(Snapshot("course-1", CourseSelectionState.Racing, attemptCount: 2, version: 2));
        item.Apply(Snapshot("course-1", CourseSelectionState.BackingOff, attemptCount: 1, version: 1));

        Assert.Equal(CourseSelectionState.Racing, item.State);
        Assert.Equal(2, item.Version);

        item.Apply(Snapshot("course-1", CourseSelectionState.Succeeded, latestResult: "完成", version: 3));
        item.Apply(Snapshot("course-1", CourseSelectionState.Racing, latestResult: "不应回退", version: 4));

        Assert.Equal(CourseSelectionState.Succeeded, item.State);
        Assert.Equal("完成", item.LatestResult);
        Assert.Equal(3, item.Version);

        item.Apply(Snapshot("course-1", CourseSelectionState.Succeeded, attemptCount: 3, latestResult: "完成（已确认）", version: 4));

        Assert.Equal(4, item.Version);
        Assert.Equal("完成（已确认）", item.LatestResult);
        Assert.Contains(nameof(CourseSelectionStatusItem.StateText), changedProperties);
        Assert.Contains(nameof(CourseSelectionStatusItem.IsSucceeded), changedProperties);
    }

    [Fact]
    public async Task SelectionMessages_PostToDispatcherBeforeMutatingUiState()
    {
        var dispatcher = new RecordingDispatcher();
        var (viewModel, messenger, _) = CreateViewModel(dispatcher: dispatcher);
        var senderThreadId = -1;

        await Task.Run(() =>
        {
            senderThreadId = Environment.CurrentManagedThreadId;
            messenger.Send(new CourseSelectionRunStartedMessage(
                [Snapshot("course-1", CourseSelectionState.Waiting, version: 0)]));
        });

        Assert.Equal(1, dispatcher.PostCount);
        Assert.Equal(senderThreadId, Assert.Single(dispatcher.PostingThreadIds));
        Assert.Empty(viewModel.CourseStatuses);
        dispatcher.Drain();
        Assert.Single(viewModel.CourseStatuses);

        messenger.Send(new CourseSelectionStatusChangedMessage(
            Snapshot("course-1", CourseSelectionState.Racing, version: 1)));
        Assert.Equal(2, dispatcher.PostCount);
        Assert.Equal(CourseSelectionState.Waiting, viewModel.CourseStatuses[0].State);
        dispatcher.Drain();
        Assert.Equal(CourseSelectionState.Racing, viewModel.CourseStatuses[0].State);

        messenger.Send(new SystemBannerMessage("请稍候", SystemBannerSeverity.Warning));
        Assert.Equal(3, dispatcher.PostCount);
        Assert.False(viewModel.IsBannerVisible);
        dispatcher.Drain();
        Assert.True(viewModel.IsBannerVisible);

        messenger.Send(new CourseSelectionRunCompletedMessage(false));
        Assert.Equal(4, dispatcher.PostCount);
        Assert.True(viewModel.IsSelectionRunning);
        dispatcher.Drain();
        Assert.False(viewModel.IsSelectionRunning);
    }

    [Fact]
    public void BannerMessages_RunStartAndCancellation_UpdateBannerState()
    {
        var (viewModel, messenger, _) = CreateViewModel();

        messenger.Send(new SystemBannerMessage("网络拥堵", SystemBannerSeverity.Warning));
        Assert.True(viewModel.IsBannerVisible);
        Assert.Equal("网络拥堵", viewModel.BannerText);

        messenger.Send(new CourseSelectionRunStartedMessage(
            [Snapshot("course-1", CourseSelectionState.Waiting, version: 0)]));
        Assert.False(viewModel.IsBannerVisible);
        Assert.Equal(string.Empty, viewModel.BannerText);

        messenger.Send(new CourseSelectionRunCompletedMessage(true));
        Assert.True(viewModel.IsBannerVisible);
        Assert.Equal("选课任务已停止", viewModel.BannerText);

        messenger.Send(new SystemBannerMessage(string.Empty));
        Assert.False(viewModel.IsBannerVisible);
    }

    [Theory]
    [InlineData(SystemBannerSeverity.Info, true, false, false)]
    [InlineData(SystemBannerSeverity.Warning, false, true, false)]
    [InlineData(SystemBannerSeverity.Error, false, false, true)]
    public void BannerSeverity_ExposesExactlyOneSemanticFlag(
        SystemBannerSeverity severity,
        bool expectedInfo,
        bool expectedWarning,
        bool expectedError)
    {
        var (viewModel, messenger, _) = CreateViewModel();

        messenger.Send(new SystemBannerMessage("状态说明", severity));

        Assert.Equal(expectedInfo, viewModel.IsBannerInfo);
        Assert.Equal(expectedWarning, viewModel.IsBannerWarning);
        Assert.Equal(expectedError, viewModel.IsBannerError);
    }

    [Fact]
    public void BannerSeverityChanges_NotifyAllSemanticFlags()
    {
        var (viewModel, messenger, _) = CreateViewModel();
        var changedProperties = new List<string?>();
        viewModel.PropertyChanged += (_, args) => changedProperties.Add(args.PropertyName);

        messenger.Send(new SystemBannerMessage("网络拥堵", SystemBannerSeverity.Warning));

        Assert.Contains("IsBannerInfo", changedProperties);
        Assert.Contains("IsBannerWarning", changedProperties);
        Assert.Contains("IsBannerError", changedProperties);
    }

    [Fact]
    public async Task FailedRequests_ShowFeedbackAndRestoreControls()
    {
        var api = new FakeApi { FailRequests = true };
        var (vm, _, _) = CreateViewModel(api);
        vm.Username = "student";
        vm.Password = "password";
        await vm.LoginCommand.ExecuteAsync(null);
        Assert.True(vm.IsBannerError);
        Assert.True(vm.CanLogin);

        var dialogs = new FakeDialogService();
        var query = new QueryCourseWindowViewModel(api, dialogs);
        await query.InitializeAsync();
        Assert.True(query.ButtonEnabled);
        await query.NextPageCommand.ExecuteAsync(null);
        Assert.Equal(1, query.CurrentPage);
        Assert.True(query.ButtonEnabled);
        await query.AddToFavoritesCommand.ExecuteAsync(new Course());
        Assert.True(query.ButtonEnabled);
        Assert.Equal(new[] { "查询失败", "查询失败", "收藏失败" }, dialogs.Titles);
    }

    [Fact]
    public void ScheduledTime_UsesBeijingOffsetRegardlessOfDeviceZone()
    {
        Assert.True(MainWindowViewModel.TryParseBeijingTime("2030-01-01 00:01:02", out var target));
        Assert.Equal(new DateTimeOffset(2029, 12, 31, 16, 1, 2, TimeSpan.Zero), target);
    }

    [Theory]
    [InlineData("09:00", "yyyy-MM-dd HH:mm:ss")]
    [InlineData("2099-02-30 09:00:00", "yyyy-MM-dd HH:mm:ss")]
    [InlineData("2000-01-01 09:00:00", "已过")]
    public async Task InvalidSchedule_DoesNotStart(string schedule, string error)
    {
        var (vm, messenger, api) = CreateViewModel();
        messenger.Send(new SetBatchFinishedMessage(new BatchInfo { batchId = "batch" }));
        vm.ScheduledStartText = schedule;
        await vm.StartSelectCourseCommand.ExecuteAsync(null);

        Assert.Equal(0, api.StartCallCount);
        Assert.True(vm.CanStartSelection);
        Assert.True(vm.IsBannerError);
        Assert.Contains(error, vm.BannerText);
    }

    [Fact]
    public async Task ScheduledWait_RejectsDuplicatesAndCanBeStoppedBeforeStarting()
    {
        var (vm, messenger, api) = CreateViewModel();
        messenger.Send(new SetBatchFinishedMessage(new BatchInfo { batchId = "batch" }));
        vm.ScheduledStartText = "2099-12-31 23:59:59";
        var pending = vm.StartSelectCourseCommand.ExecuteAsync(null);
        Assert.True(vm.IsSelectionRunning);
        Assert.Contains("北京时间", vm.BannerText);
        Assert.False(vm.CanStartSelection);
        await vm.StartSelectCourseCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(3));
        vm.StopSelectCourseCommand.Execute(null);
        await pending.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(0, api.StartCallCount);
        Assert.Equal(0, api.StopCallCount);
        Assert.True(vm.CanStartSelection);
        Assert.Contains("取消", vm.BannerText);
        vm.ScheduledStartText = "";
        await vm.StartSelectCourseCommand.ExecuteAsync(null);
        Assert.Equal(1, api.StartCallCount);
    }

    [Fact]
    public async Task SessionExpiry_CancelsWaitAndPreservesLoginPrompt()
    {
        var (vm, messenger, api) = CreateViewModel();
        messenger.Send(new SetBatchFinishedMessage(new BatchInfo { batchId = "batch" }));
        vm.ScheduledStartText = "2099-12-31 23:59:59";
        var pending = vm.StartSelectCourseCommand.ExecuteAsync(null);
        messenger.Send(new SessionExpiredMessage());
        await pending.WaitAsync(TimeSpan.FromSeconds(3));
        messenger.Send(new CourseSelectionRunCompletedMessage(true));

        Assert.Equal(0, api.StartCallCount);
        Assert.True(vm.CanLogin);
        Assert.False(vm.CanStartSelection);
        Assert.True(vm.IsBannerError);
        Assert.Contains("重新登录", vm.BannerText);
        messenger.Send(new SetBatchFinishedMessage(new BatchInfo { batchId = "new" }));
        Assert.True(vm.CanStartSelection);
        Assert.False(vm.IsBannerVisible);
    }

    [Fact]
    public async Task ImmediateStart_UsesOptInCacheAndTrimmedPriorityAndResetsBoth()
    {
        var (vm, messenger, api) = CreateViewModel();
        messenger.Send(new SetBatchFinishedMessage(new BatchInfo { batchId = "batch" }));
        Assert.False(vm.UseFavoriteCache);
        Assert.Empty(vm.ScheduledStartText);
        vm.UseFavoriteCache = true;
        Assert.True(api.UseFavoriteCache);
        vm.PriorityCourseId = "  00123  ";
        await vm.StartSelectCourseCommand.ExecuteAsync(null);
        Assert.Equal("00123", api.PriorityCourseId);
        Assert.True(api.UseFavoriteCache);

        vm.UseFavoriteCache = false;
        vm.PriorityCourseId = " ";
        await vm.StartSelectCourseCommand.ExecuteAsync(null);
        Assert.False(api.UseFavoriteCache);
        Assert.Empty(api.PriorityCourseId);
        Assert.Equal(2, api.StartCallCount);
    }

    [Fact]
    public async Task StartWhileFavoritePrefetchIsPending_ShowsInfoAndRejectsDuplicate()
    {
        var api = new FakeApi();
        api.HoldStartOpen();
        var (viewModel, messenger, _) = CreateViewModel(api: api);
        messenger.Send(new SetBatchFinishedMessage(new BatchInfo { batchId = "batch" }));
        messenger.Send(new SystemBannerMessage("旧错误", SystemBannerSeverity.Error));

        var firstStart = viewModel.StartSelectCourseCommand.ExecuteAsync(null);

        try
        {
            Assert.True(viewModel.IsSelectionRunning);
            Assert.True(viewModel.IsBannerVisible);
            Assert.Equal("正在读取收藏课程…", viewModel.BannerText);
            Assert.Equal(SystemBannerSeverity.Info, viewModel.BannerSeverity);
            Assert.True(viewModel.IsBannerInfo);

            await viewModel.StartSelectCourseCommand.ExecuteAsync(null);
            Assert.Equal(1, api.StartCallCount);
        }
        finally
        {
            api.CompleteStart();
            await firstStart;
        }
    }

    [Fact]
    public async Task StartPreventsDuplicatesStopDelegatesAndCanStartTracksBatchAndRun()
    {
        var api = new FakeApi();
        api.HoldStartOpen();
        var (viewModel, messenger, _) = CreateViewModel(api: api);

        messenger.Send(new SetBatchFinishedMessage(new BatchInfo { batchId = "batch" }));
        Assert.False(viewModel.CanLogin);
        Assert.True(viewModel.AreAfterLoginButtonsVisible);
        Assert.True(viewModel.CanStartSelection);

        var firstStart = viewModel.StartSelectCourseCommand.ExecuteAsync(null);
        Assert.True(viewModel.IsSelectionRunning);
        Assert.False(viewModel.CanStartSelection);

        await viewModel.StartSelectCourseCommand.ExecuteAsync(null);
        Assert.Equal(1, api.StartCallCount);

        viewModel.StopSelectCourseCommand.Execute(null);
        Assert.Equal(1, api.StopCallCount);

        api.CompleteStart();
        await firstStart;

        Assert.False(viewModel.IsSelectionRunning);
        Assert.True(viewModel.CanStartSelection);
    }

    [Fact]
    public void EmptyRun_HasZeroProgressAndHiddenProgressBar()
    {
        var (viewModel, messenger, _) = CreateViewModel();

        messenger.Send(new CourseSelectionRunStartedMessage([]));

        Assert.Equal(0, viewModel.TotalCount);
        Assert.Equal(0, viewModel.ProgressValue);
        Assert.False(viewModel.IsProgressVisible);
    }

    private static (MainWindowViewModel ViewModel, WeakReferenceMessenger Messenger, FakeApi Api) CreateViewModel(
        FakeApi? api = null,
        IUiDispatcher? dispatcher = null,
        FakeDialogService? dialogs = null)
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        api ??= new FakeApi();
        dispatcher ??= new ImmediateUiDispatcher();
        var messenger = new WeakReferenceMessenger();
        var credentials = new UserCredentials(new FakeAppPaths(root));
        var viewModel = new MainWindowViewModel(
            api,
            credentials,
            dialogs ?? new FakeDialogService(),
            dispatcher,
            messenger);

        return (viewModel, messenger, api);
    }

    private static CourseSelectionSnapshot Snapshot(
        string courseId,
        CourseSelectionState state,
        int attemptCount = 0,
        double elapsedSeconds = 0,
        string latestResult = "状态更新",
        long version = 0) =>
        new(
            courseId,
            $"课程 {courseId}",
            state,
            attemptCount,
            TimeSpan.FromSeconds(elapsedSeconds),
            latestResult,
            version);

    private sealed class RecordingDispatcher : IUiDispatcher
    {
        private readonly Queue<Action> actions = new();

        public int PostCount { get; private set; }
        public List<int> PostingThreadIds { get; } = [];

        public void Post(Action action)
        {
            PostCount++;
            PostingThreadIds.Add(Environment.CurrentManagedThreadId);
            actions.Enqueue(action);
        }

        public void Drain()
        {
            while (actions.TryDequeue(out var action))
            {
                action();
            }
        }
    }

    private sealed class FakeApi : IJLUiCourseApi
    {
        private TaskCompletionSource<bool>? startCompletion;
        public bool UseFavoriteCache { get; set; }
        public string PriorityCourseId { get; set; } = string.Empty;

        public int StartCallCount { get; private set; }
        public int StopCallCount { get; private set; }

        public bool FailRequests { get; init; }
        public Task AddToFavoritesAsync(Course course) => FailRequests ? Task.FromException(new TimeoutException()) : Task.CompletedTask;
        public Task LoginAsync(string username, string password) => FailRequests ? Task.FromException(new TimeoutException()) : Task.CompletedTask;
        public Task<List<Course>> QueryCoursesAsync(int index, int pageMaxSize) => FailRequests
            ? Task.FromException<List<Course>>(new TimeoutException())
            : Task.FromResult(new List<Course>());
        public Task<List<Course>> QueryCoursesAsync(int index, int pageMaxSize, string key) => Task.FromResult(new List<Course>());
        public List<BatchInfo> BatchChanges { get; } = [];
        public Task SetBatchIdAsync(BatchInfo batch)
        {
            BatchChanges.Add(batch);
            return Task.CompletedTask;
        }

        public Task StartSelectClassAsync()
        {
            StartCallCount++;
            return startCompletion?.Task ?? Task.CompletedTask;
        }

        public void StopSelectClass()
        {
            StopCallCount++;
        }

        public void HoldStartOpen()
        {
            startCompletion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public void CompleteStart()
        {
            startCompletion?.SetResult(true);
        }
    }

    private sealed class FakeDialogService : IDialogService
    {
        public List<IReadOnlyList<BatchInfo>> BatchRequests { get; } = [];
        public Task<BatchInfo?> Choice { get; set; } = Task.FromResult<BatchInfo?>(null);
        public Task<BatchInfo?> SelectBatchAsync(IReadOnlyList<BatchInfo> batches)
        {
            BatchRequests.Add(batches);
            return Choice;
        }
        public Task<string?> ShowCaptchaAsync(string base64Image) => Task.FromResult<string?>(null);
        public List<string> Titles { get; } = [];
        public Task ShowMessageAsync(string title, string message)
        {
            Titles.Add(title);
            return Task.CompletedTask;
        }
        public int QueryCount { get; private set; }
        public Task Query { get; init; } = Task.CompletedTask;
        public Task ShowQueryCoursesAsync()
        {
            QueryCount++;
            return Query;
        }
    }
}
