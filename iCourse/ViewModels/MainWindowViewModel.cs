using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using iCourse.Messages;
using iCourse.Models;
using iCourse.Services;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace iCourse.ViewModels;

public partial class MainWindowViewModel : ObservableObject
{
    private readonly IJLUiCourseApi api;
    private readonly UserCredentials credentials;
    private readonly IDialogService dialogs;
    private readonly IUiDispatcher dispatcher;
    private readonly CourseSelectionModeState selectionMode;
    private readonly Dictionary<string, CourseSelectionStatusItem> statusByCourseId = [];
    private int startInProgress;
    private IReadOnlyList<BatchInfo> availableBatches = [];
    private CancellationTokenSource? scheduledWait;
    private bool sessionExpired;
    private const string StartFormat = "yyyy-MM-dd HH:mm:ss";

    [ObservableProperty]
    private bool canLogin = true;

    [ObservableProperty]
    private double progressValue;

    [ObservableProperty]
    private bool isProgressVisible;

    [ObservableProperty]
    private string username = string.Empty;

    [ObservableProperty]
    private string password = string.Empty;

    [ObservableProperty]
    private bool autoLogin;

    [ObservableProperty]
    private bool autoSelectBatch;

    [ObservableProperty]
    private bool isScavengeMode;

    [ObservableProperty]
    private string scheduledStartText = string.Empty;

    [ObservableProperty]
    private string priorityCourseId = string.Empty;

    [ObservableProperty]
    private bool useFavoriteCache;

    partial void OnUseFavoriteCacheChanged(bool value) => api.UseFavoriteCache = value;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartSelection))]
    [NotifyPropertyChangedFor(nameof(IsBatchPickerVisible))]
    [NotifyCanExecuteChangedFor(nameof(QueryCoursesCommand))]
    [NotifyCanExecuteChangedFor(nameof(StartSelectCourseCommand))]
    [NotifyCanExecuteChangedFor(nameof(SwitchBatchCommand))]
    private bool areAfterLoginButtonsVisible;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBatchPickerVisible))]
    [NotifyCanExecuteChangedFor(nameof(SwitchBatchCommand))]
    private bool isBatchPending;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(QueryCoursesCommand))]
    [NotifyCanExecuteChangedFor(nameof(SwitchBatchCommand))]
    private bool isQuerying;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartSelection))]
    [NotifyCanExecuteChangedFor(nameof(StartSelectCourseCommand))]
    [NotifyCanExecuteChangedFor(nameof(SwitchBatchCommand))]
    private bool isSelectionRunning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartSelection))]
    [NotifyCanExecuteChangedFor(nameof(QueryCoursesCommand))]
    [NotifyCanExecuteChangedFor(nameof(StartSelectCourseCommand))]
    [NotifyCanExecuteChangedFor(nameof(SwitchBatchCommand))]
    private bool isSwitchingBatch;

    [ObservableProperty]
    private int totalCount;

    [ObservableProperty]
    private int runningCount;

    [ObservableProperty]
    private int succeededCount;

    [ObservableProperty]
    private int failedCount;

    [ObservableProperty]
    private string bannerText = string.Empty;

    [ObservableProperty]
    private bool isBannerVisible;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBannerInfo))]
    [NotifyPropertyChangedFor(nameof(IsBannerWarning))]
    [NotifyPropertyChangedFor(nameof(IsBannerError))]
    private SystemBannerSeverity bannerSeverity;

    public MainWindowViewModel(
        IJLUiCourseApi api,
        UserCredentials credentials,
        IDialogService dialogs,
        IUiDispatcher dispatcher,
        IMessenger messenger,
        CourseSelectionModeState? selectionMode = null)
    {
        this.api = api;
        this.credentials = credentials;
        this.dialogs = dialogs;
        this.dispatcher = dispatcher;
        this.selectionMode = selectionMode ?? new CourseSelectionModeState();

        IsScavengeMode = this.selectionMode.IsScavenge;

        AutoLogin = credentials.AutoLogin;
        AutoSelectBatch = credentials.AutoSelectBatch;

        messenger.Register<SetBatchFinishedMessage>(this, BatchSelectionFinished);
        messenger.Register<BatchConfirmationPendingMessage>(this, BatchConfirmationPending);
        messenger.Register<SessionExpiredMessage>(this, SessionExpired);
        messenger.Register<CourseSelectionRunStartedMessage>(this, CourseSelectionRunStarted);
        messenger.Register<CourseSelectionStatusChangedMessage>(this, CourseSelectionStatusChanged);
        messenger.Register<CourseSelectionRunCompletedMessage>(this, CourseSelectionRunCompleted);
        messenger.Register<SystemBannerMessage>(this, SystemBannerReceived);

        if (credentials.AutoLogin && !string.IsNullOrEmpty(credentials.Username) && !string.IsNullOrEmpty(credentials.Password))
        {
            Username = credentials.Username;
            Password = credentials.Password;
            _ = LoginCommand.ExecuteAsync(null);
        }
    }

    public ObservableCollection<CourseSelectionStatusItem> CourseStatuses { get; } = [];

    public bool CanStartSelection => AreAfterLoginButtonsVisible && !IsSelectionRunning && !IsSwitchingBatch;

    public bool IsBatchPickerVisible => AreAfterLoginButtonsVisible || IsBatchPending;

    private bool CanSwitchBatch() => IsBatchPickerVisible && !IsSelectionRunning && !IsSwitchingBatch && !IsQuerying;

    private bool CanQueryCourses() => AreAfterLoginButtonsVisible && !IsSwitchingBatch && !IsQuerying;

    public bool SupportsAutoLogin => OperatingSystem.IsWindows();

    public bool IsBannerInfo => BannerSeverity == SystemBannerSeverity.Info;

    public bool IsBannerWarning => BannerSeverity == SystemBannerSeverity.Warning;

    public bool IsBannerError => BannerSeverity == SystemBannerSeverity.Error;

    partial void OnIsScavengeModeChanged(bool value) =>
        selectionMode.Mode = value
            ? CourseSelectionMode.Scavenge
            : CourseSelectionMode.Rush;

    [RelayCommand]
    private async Task Login()
    {
        if (string.IsNullOrWhiteSpace(Username) || string.IsNullOrWhiteSpace(Password))
        {
            await dialogs.ShowMessageAsync("提示", "请输入账号或密码!");
            return;
        }

        try
        {
            await api.LoginAsync(Username, Password);
        }
        catch (Exception)
        {
            dispatcher.Post(() => ShowBanner("登录失败，请检查网络后重试。", SystemBannerSeverity.Error));
        }
    }

    [RelayCommand(CanExecute = nameof(CanSwitchBatch))]
    private async Task SwitchBatch()
    {
        if (!CanSwitchBatch() || startInProgress != 0) return;
        IsSwitchingBatch = true;
        try
        {
            var choices = availableBatches;
            var selected = await dialogs.SelectBatchAsync(choices);
            if (selected is not null && ReferenceEquals(choices, availableBatches) && !IsSelectionRunning && !sessionExpired)
                await api.SetBatchIdAsync(selected);
        }
        catch (Exception)
        {
            if (!sessionExpired) ShowBanner("切换批次失败，请重试。", SystemBannerSeverity.Error);
        }
        finally
        {
            IsSwitchingBatch = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanStartSelection))]
    private async Task StartSelectCourse()
    {
        if (!CanStartSelection || Interlocked.CompareExchange(ref startInProgress, 1, 0) != 0)
        {
            return;
        }

        try
        {
            var schedule = ScheduledStartText?.Trim();
            if (!string.IsNullOrEmpty(schedule))
            {
                if (!TryParseBeijingTime(schedule, out var target))
                {
                    dispatcher.Post(() => ShowBanner($"请按 {StartFormat} 输入北京时间。", SystemBannerSeverity.Error));
                    return;
                }

                if (target <= DateTimeOffset.UtcNow)
                {
                    dispatcher.Post(() => ShowBanner("定时启动时间已过，请输入未来的北京时间。", SystemBannerSeverity.Error));
                    return;
                }

                if (!await WaitForStartAsync(target, schedule))
                {
                    return;
                }
            }

            api.PriorityCourseId = PriorityCourseId?.Trim() ?? string.Empty;
            api.UseFavoriteCache = UseFavoriteCache;
            dispatcher.Post(() =>
            {
                IsSelectionRunning = true;
                ShowBanner("正在读取收藏课程…", SystemBannerSeverity.Info);
            });
            await api.StartSelectClassAsync();
        }
        finally
        {
            dispatcher.Post(() =>
            {
                IsSelectionRunning = false;
                Interlocked.Exchange(ref startInProgress, 0);
            });
        }
    }

    internal static bool TryParseBeijingTime(string text, out DateTimeOffset target) =>
        DateTimeOffset.TryParseExact(text + " +08:00", StartFormat + " zzz",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out target);

    private async Task<bool> WaitForStartAsync(DateTimeOffset target, string schedule)
    {
        using var wait = new CancellationTokenSource();
        scheduledWait = wait;
        try
        {
            dispatcher.Post(() =>
            {
                IsSelectionRunning = true;
                ShowBanner($"等待定时启动：北京时间 {schedule}（按本机时钟）。点击“停止选课”可取消。", SystemBannerSeverity.Info);
            });

            // Periodically recheck the wall clock after sleep or a clock adjustment.
            while (true)
            {
                wait.Token.ThrowIfCancellationRequested();
                var remaining = target - DateTimeOffset.UtcNow;
                if (remaining <= TimeSpan.Zero)
                {
                    return true;
                }

                await Task.Delay((int)Math.Clamp(Math.Ceiling(remaining.TotalMilliseconds), 1, 1000), wait.Token);
            }
        }
        catch (OperationCanceledException) when (wait.IsCancellationRequested)
        {
            dispatcher.Post(() =>
            {
                if (!sessionExpired) ShowBanner("已取消定时启动", SystemBannerSeverity.Warning);
            });
            return false;
        }
        finally
        {
            scheduledWait = null;
        }
    }

    [RelayCommand]
    private void StopSelectCourse()
    {
        if (scheduledWait is { } wait)
        {
            wait.Cancel();
            return;
        }

        api.StopSelectClass();
    }

    [RelayCommand(CanExecute = nameof(CanQueryCourses))]
    private async Task QueryCourses()
    {
        if (!CanQueryCourses()) return;
        IsQuerying = true;
        try { await dialogs.ShowQueryCoursesAsync(); }
        finally { IsQuerying = false; }
    }

    private void BatchConfirmationPending(object recipient, BatchConfirmationPendingMessage message)
    {
        dispatcher.Post(() =>
        {
            sessionExpired = false;
            availableBatches = message.Batches;
            AreAfterLoginButtonsVisible = false;
            IsBatchPending = true;
            CanLogin = false;
            ShowBanner(message.Reason, SystemBannerSeverity.Warning);
        });
    }

    private void SessionExpired(object recipient, SessionExpiredMessage message)
    {
        dispatcher.Post(() =>
        {
            sessionExpired = true;
            availableBatches = [];
            IsBatchPending = false;
            AreAfterLoginButtonsVisible = false;
            CanLogin = true;
            scheduledWait?.Cancel();
            ShowBanner("登录已失效，请重新登录", SystemBannerSeverity.Error);
        });
    }

    private void BatchSelectionFinished(object recipient, SetBatchFinishedMessage message)
    {
        dispatcher.Post(() =>
        {
            if (sessionExpired || IsBatchPending) ClearBanner();
            sessionExpired = false;
            IsBatchPending = false;
            if (message.Batches is not null) availableBatches = message.Batches;
            CanLogin = false;
            AreAfterLoginButtonsVisible = true;
            // The checkbox can change during the automatic request or before this UI callback.
            if (message.Automatic && !AutoSelectBatch) _ = SwitchBatch();
        });
    }

    private void CourseSelectionRunStarted(object recipient, CourseSelectionRunStartedMessage message)
    {
        dispatcher.Post(() =>
        {
            CourseStatuses.Clear();
            statusByCourseId.Clear();

            foreach (var snapshot in message.Snapshots)
            {
                if (statusByCourseId.ContainsKey(snapshot.CourseId))
                {
                    continue;
                }

                var row = new CourseSelectionStatusItem(snapshot);
                statusByCourseId.Add(row.CourseId, row);
                CourseStatuses.Add(row);
            }

            IsSelectionRunning = true;
            IsProgressVisible = CourseStatuses.Count > 0;
            ClearBanner();
            RecalculateSummary();
        });
    }

    private void CourseSelectionStatusChanged(object recipient, CourseSelectionStatusChangedMessage message)
    {
        dispatcher.Post(() =>
        {
            if (statusByCourseId.TryGetValue(message.Snapshot.CourseId, out var row))
            {
                row.Apply(message.Snapshot);
                RecalculateSummary();
            }
        });
    }

    private void CourseSelectionRunCompleted(object recipient, CourseSelectionRunCompletedMessage message)
    {
        dispatcher.Post(() =>
        {
            IsSelectionRunning = false;
            if (message.WasCancelled && !sessionExpired)
            {
                ShowBanner("选课任务已停止", SystemBannerSeverity.Warning);
            }
        });
    }

    private void SystemBannerReceived(object recipient, SystemBannerMessage message)
    {
        dispatcher.Post(() =>
        {
            if (string.IsNullOrWhiteSpace(message.Text))
            {
                ClearBanner();
                return;
            }

            ShowBanner(message.Text, message.Severity);
        });
    }

    private void RecalculateSummary()
    {
        TotalCount = CourseStatuses.Count;
        RunningCount = CourseStatuses.Count(row => row.State is
            CourseSelectionState.Waiting or
            CourseSelectionState.Racing or
            CourseSelectionState.BackingOff);
        SucceededCount = CourseStatuses.Count(row => row.State == CourseSelectionState.Succeeded);
        FailedCount = CourseStatuses.Count(row => row.State == CourseSelectionState.Failed);

        var finalCount = CourseStatuses.Count(row => row.State is
            CourseSelectionState.Succeeded or
            CourseSelectionState.Failed or
            CourseSelectionState.Cancelled);
        ProgressValue = TotalCount == 0 ? 0 : (double)finalCount / TotalCount * 100;
    }

    private void ShowBanner(string text, SystemBannerSeverity severity)
    {
        BannerText = text;
        BannerSeverity = severity;
        IsBannerVisible = true;
    }

    private void ClearBanner()
    {
        BannerText = string.Empty;
        BannerSeverity = SystemBannerSeverity.Info;
        IsBannerVisible = false;
    }

    partial void OnUsernameChanged(string value) => credentials.Username = value;

    partial void OnPasswordChanged(string value) => credentials.Password = value;

    partial void OnAutoLoginChanged(bool value)
    {
        credentials.AutoLogin = value;
        AutoLogin = credentials.AutoLogin;
    }

    partial void OnAutoSelectBatchChanged(bool value)
    {
        credentials.AutoSelectBatch = value;
        if (!value && CanStartSelection) _ = SwitchBatch();
    }
}
