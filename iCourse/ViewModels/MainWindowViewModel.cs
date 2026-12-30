using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using iCourse.Messages;
using iCourse.Models;
using iCourse.Services;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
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
    [NotifyPropertyChangedFor(nameof(CanEditGroups))]
    [NotifyPropertyChangedFor(nameof(CanManageEnrolled))]
    [NotifyPropertyChangedFor(nameof(CanCheckSchedule))]
    [NotifyPropertyChangedFor(nameof(CanViewFavorites))]
    [NotifyCanExecuteChangedFor(nameof(QueryCoursesCommand))]
    [NotifyCanExecuteChangedFor(nameof(StartSelectCourseCommand))]
    [NotifyCanExecuteChangedFor(nameof(SwitchBatchCommand))]
    [NotifyCanExecuteChangedFor(nameof(EditGroupsCommand))]
    [NotifyCanExecuteChangedFor(nameof(ManageEnrolledCommand))]
    [NotifyCanExecuteChangedFor(nameof(CheckScheduleConflictsCommand))]
    [NotifyCanExecuteChangedFor(nameof(ViewFavoritesCommand))]
    private bool areAfterLoginButtonsVisible;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBatchPickerVisible))]
    [NotifyCanExecuteChangedFor(nameof(SwitchBatchCommand))]
    private bool isBatchPending;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartSelection))]
    [NotifyPropertyChangedFor(nameof(CanEditGroups))]
    [NotifyPropertyChangedFor(nameof(CanManageEnrolled))]
    [NotifyPropertyChangedFor(nameof(CanCheckSchedule))]
    [NotifyPropertyChangedFor(nameof(CanViewFavorites))]
    [NotifyPropertyChangedFor(nameof(CanEditSelectionOptions))]
    [NotifyPropertyChangedFor(nameof(IsPriorityCourseEnabled))]
    [NotifyCanExecuteChangedFor(nameof(QueryCoursesCommand))]
    [NotifyCanExecuteChangedFor(nameof(StartSelectCourseCommand))]
    [NotifyCanExecuteChangedFor(nameof(SwitchBatchCommand))]
    [NotifyCanExecuteChangedFor(nameof(EditGroupsCommand))]
    [NotifyCanExecuteChangedFor(nameof(ManageEnrolledCommand))]
    [NotifyCanExecuteChangedFor(nameof(CheckScheduleConflictsCommand))]
    [NotifyCanExecuteChangedFor(nameof(ViewFavoritesCommand))]
    private bool isQuerying;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartSelection))]
    [NotifyPropertyChangedFor(nameof(CanEditGroups))]
    [NotifyPropertyChangedFor(nameof(CanManageEnrolled))]
    [NotifyPropertyChangedFor(nameof(CanCheckSchedule))]
    [NotifyPropertyChangedFor(nameof(CanViewFavorites))]
    [NotifyPropertyChangedFor(nameof(CanEditSelectionOptions))]
    [NotifyPropertyChangedFor(nameof(IsPriorityCourseEnabled))]
    [NotifyCanExecuteChangedFor(nameof(QueryCoursesCommand))]
    [NotifyCanExecuteChangedFor(nameof(StartSelectCourseCommand))]
    [NotifyCanExecuteChangedFor(nameof(SwitchBatchCommand))]
    [NotifyCanExecuteChangedFor(nameof(EditGroupsCommand))]
    [NotifyCanExecuteChangedFor(nameof(ManageEnrolledCommand))]
    [NotifyCanExecuteChangedFor(nameof(CheckScheduleConflictsCommand))]
    [NotifyCanExecuteChangedFor(nameof(ViewFavoritesCommand))]
    private bool isSelectionRunning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartSelection))]
    [NotifyPropertyChangedFor(nameof(CanEditGroups))]
    [NotifyPropertyChangedFor(nameof(CanManageEnrolled))]
    [NotifyPropertyChangedFor(nameof(CanCheckSchedule))]
    [NotifyPropertyChangedFor(nameof(CanViewFavorites))]
    [NotifyPropertyChangedFor(nameof(CanEditSelectionOptions))]
    [NotifyPropertyChangedFor(nameof(IsPriorityCourseEnabled))]
    [NotifyCanExecuteChangedFor(nameof(QueryCoursesCommand))]
    [NotifyCanExecuteChangedFor(nameof(StartSelectCourseCommand))]
    [NotifyCanExecuteChangedFor(nameof(SwitchBatchCommand))]
    [NotifyCanExecuteChangedFor(nameof(EditGroupsCommand))]
    [NotifyCanExecuteChangedFor(nameof(ManageEnrolledCommand))]
    [NotifyCanExecuteChangedFor(nameof(CheckScheduleConflictsCommand))]
    [NotifyCanExecuteChangedFor(nameof(ViewFavoritesCommand))]
    private bool isSwitchingBatch;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartSelection))]
    [NotifyPropertyChangedFor(nameof(CanEditGroups))]
    [NotifyPropertyChangedFor(nameof(CanManageEnrolled))]
    [NotifyPropertyChangedFor(nameof(CanCheckSchedule))]
    [NotifyPropertyChangedFor(nameof(CanViewFavorites))]
    [NotifyPropertyChangedFor(nameof(CanEditSelectionOptions))]
    [NotifyPropertyChangedFor(nameof(IsPriorityCourseEnabled))]
    [NotifyCanExecuteChangedFor(nameof(QueryCoursesCommand))]
    [NotifyCanExecuteChangedFor(nameof(StartSelectCourseCommand))]
    [NotifyCanExecuteChangedFor(nameof(SwitchBatchCommand))]
    [NotifyCanExecuteChangedFor(nameof(EditGroupsCommand))]
    [NotifyCanExecuteChangedFor(nameof(ManageEnrolledCommand))]
    [NotifyCanExecuteChangedFor(nameof(CheckScheduleConflictsCommand))]
    [NotifyCanExecuteChangedFor(nameof(ViewFavoritesCommand))]
    private bool isEditingGroups;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartSelection))]
    [NotifyPropertyChangedFor(nameof(CanEditGroups))]
    [NotifyPropertyChangedFor(nameof(CanManageEnrolled))]
    [NotifyPropertyChangedFor(nameof(CanCheckSchedule))]
    [NotifyPropertyChangedFor(nameof(CanViewFavorites))]
    [NotifyPropertyChangedFor(nameof(CanEditSelectionOptions))]
    [NotifyPropertyChangedFor(nameof(IsPriorityCourseEnabled))]
    [NotifyCanExecuteChangedFor(nameof(QueryCoursesCommand))]
    [NotifyCanExecuteChangedFor(nameof(StartSelectCourseCommand))]
    [NotifyCanExecuteChangedFor(nameof(SwitchBatchCommand))]
    [NotifyCanExecuteChangedFor(nameof(EditGroupsCommand))]
    [NotifyCanExecuteChangedFor(nameof(ManageEnrolledCommand))]
    [NotifyCanExecuteChangedFor(nameof(CheckScheduleConflictsCommand))]
    [NotifyCanExecuteChangedFor(nameof(ViewFavoritesCommand))]
    private bool isManagingEnrolled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartSelection))]
    [NotifyPropertyChangedFor(nameof(CanEditGroups))]
    [NotifyPropertyChangedFor(nameof(CanManageEnrolled))]
    [NotifyPropertyChangedFor(nameof(CanCheckSchedule))]
    [NotifyPropertyChangedFor(nameof(CanViewFavorites))]
    [NotifyPropertyChangedFor(nameof(CanEditSelectionOptions))]
    [NotifyPropertyChangedFor(nameof(IsPriorityCourseEnabled))]
    [NotifyCanExecuteChangedFor(nameof(QueryCoursesCommand))]
    [NotifyCanExecuteChangedFor(nameof(StartSelectCourseCommand))]
    [NotifyCanExecuteChangedFor(nameof(SwitchBatchCommand))]
    [NotifyCanExecuteChangedFor(nameof(EditGroupsCommand))]
    [NotifyCanExecuteChangedFor(nameof(ManageEnrolledCommand))]
    [NotifyCanExecuteChangedFor(nameof(CheckScheduleConflictsCommand))]
    [NotifyCanExecuteChangedFor(nameof(ViewFavoritesCommand))]
    private bool isCheckingSchedule;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartSelection))]
    [NotifyPropertyChangedFor(nameof(CanEditGroups))]
    [NotifyPropertyChangedFor(nameof(CanManageEnrolled))]
    [NotifyPropertyChangedFor(nameof(CanCheckSchedule))]
    [NotifyPropertyChangedFor(nameof(CanViewFavorites))]
    [NotifyPropertyChangedFor(nameof(CanEditSelectionOptions))]
    [NotifyPropertyChangedFor(nameof(IsPriorityCourseEnabled))]
    [NotifyCanExecuteChangedFor(nameof(QueryCoursesCommand))]
    [NotifyCanExecuteChangedFor(nameof(StartSelectCourseCommand))]
    [NotifyCanExecuteChangedFor(nameof(SwitchBatchCommand))]
    [NotifyCanExecuteChangedFor(nameof(EditGroupsCommand))]
    [NotifyCanExecuteChangedFor(nameof(ManageEnrolledCommand))]
    [NotifyCanExecuteChangedFor(nameof(CheckScheduleConflictsCommand))]
    [NotifyCanExecuteChangedFor(nameof(ViewFavoritesCommand))]
    private bool isViewingFavorites;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GroupsStatusText))]
    private bool isGroupsEnabled;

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
        isGroupsEnabled = this.api.GroupsEnabled;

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

    public bool CanEditSelectionOptions =>
        !IsSelectionRunning && !IsSwitchingBatch && !IsQuerying && !IsEditingGroups && !IsManagingEnrolled && !IsCheckingSchedule && !IsViewingFavorites;

    public bool CanStartSelection => AreAfterLoginButtonsVisible && CanEditSelectionOptions;

    public bool CanEditGroups => AreAfterLoginButtonsVisible && CanEditSelectionOptions;

    public bool CanManageEnrolled => AreAfterLoginButtonsVisible && CanEditSelectionOptions;

    public bool CanCheckSchedule => AreAfterLoginButtonsVisible && CanEditSelectionOptions;

    public bool CanViewFavorites => AreAfterLoginButtonsVisible && CanEditSelectionOptions;

    public bool IsPriorityCourseEnabled => CanEditSelectionOptions;

    public string GroupsStatusText => IsGroupsEnabled
        ? "选课组：已启用（组内严格优先，未分组照常独立选）"
        : "选课组：未启用";

    public bool IsBatchPickerVisible => AreAfterLoginButtonsVisible || IsBatchPending;

    private bool CanSwitchBatch() => IsBatchPickerVisible && CanEditSelectionOptions;

    private bool CanQueryCourses() => AreAfterLoginButtonsVisible && CanEditSelectionOptions;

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
        if (!CanQueryCourses() || startInProgress != 0) return;
        IsQuerying = true;
        try { await dialogs.ShowQueryCoursesAsync(); }
        finally { IsQuerying = false; }
    }

    [RelayCommand(CanExecute = nameof(CanEditGroups))]
    private async Task EditGroups()
    {
        if (!CanEditGroups || startInProgress != 0) return;
        IsEditingGroups = true;
        try
        {
            var (courses, plan) = await api.GetGroupsAsync();
            if (sessionExpired || !AreAfterLoginButtonsVisible || IsSelectionRunning) return;
            var updated = await dialogs.EditGroupsAsync(courses, plan);
            if (updated is null || sessionExpired || !AreAfterLoginButtonsVisible || IsSelectionRunning) return;
            api.SaveGroups(updated);
            IsGroupsEnabled = updated.Enabled;
            ShowBanner(
                updated.Enabled
                    ? "已保存选课组方案：组内严格优先，未分组照常独立选；单班优先仅用于未分组。"
                    : "已关闭选课组方案，将按全部收藏选课。",
                SystemBannerSeverity.Info);
        }
        catch (Exception)
        {
            if (!sessionExpired) ShowBanner("读取或保存选课组失败，请重试。", SystemBannerSeverity.Error);
        }
        finally
        {
            IsEditingGroups = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanManageEnrolled))]
    private async Task ManageEnrolled()
    {
        if (!CanManageEnrolled || startInProgress != 0) return;
        IsManagingEnrolled = true;
        try
        {
            await dialogs.ShowEnrolledAsync(api);
        }
        catch (Exception)
        {
            if (!sessionExpired) ShowBanner("打开已选课程窗口失败，请重试。", SystemBannerSeverity.Error);
        }
        finally
        {
            IsManagingEnrolled = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanViewFavorites))]
    private async Task ViewFavorites()
    {
        if (!CanViewFavorites || startInProgress != 0) return;
        IsViewingFavorites = true;
        try
        {
            var (courses, _) = await api.GetGroupsAsync();
            if (sessionExpired || !AreAfterLoginButtonsVisible) return;
            await dialogs.ShowScheduleReportAsync("收藏课程列表", FormatFavoriteCourses(courses));
        }
        catch (Exception ex)
        {
            if (!sessionExpired)
            {
                ShowBanner($"读取收藏列表失败：{NormalizeErrorDetail(ex.Message)}。", SystemBannerSeverity.Error);
            }
        }
        finally
        {
            IsViewingFavorites = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanCheckSchedule))]
    private async Task CheckScheduleConflicts()
    {
        if (!CanCheckSchedule || startInProgress != 0) return;
        IsCheckingSchedule = true;
        try
        {
            var favoritesTask = FetchCoursesSafelyAsync(async () => (await api.GetGroupsAsync()).Courses);
            var enrolledTask = FetchCoursesSafelyAsync(() => api.GetEnrolledAsync());
            var recommendedTask = FetchCoursesSafelyAsync(() => api.GetRecommendedAsync());

            var favorites = await favoritesTask;
            var enrolled = await enrolledTask;
            var recommended = await recommendedTask;

            if (sessionExpired || !AreAfterLoginButtonsVisible) return;

            var allFailed = favorites.Warning is not null
                && enrolled.Warning is not null
                && recommended.Warning is not null;
            var anyFailed = favorites.Warning is not null
                || enrolled.Warning is not null
                || recommended.Warning is not null;

            var sections = new List<string>
            {
                BuildScheduleHeader(favorites, enrolled, recommended)
            };

            if (allFailed)
            {
                sections.Add("结论：全部课程来源均读取失败，请稍后重试或以官网课表为准。");
                ShowBanner("全部课程来源读取失败，未能检查时间冲突。", SystemBannerSeverity.Error);
            }
            else
            {
                if (anyFailed)
                {
                    ShowBanner("部分课程来源读取失败，已按已读取来源生成报告；失败来源未覆盖。", SystemBannerSeverity.Warning);
                }

                sections.Add(ScheduleAdvisor.Describe(
                    favorites.Warning is null ? favorites.Courses : null,
                    enrolled.Warning is null ? enrolled.Courses : null,
                    recommended.Warning is null ? recommended.Courses : null,
                    includeHeader: false));
                if (recommended.Warning is null)
                {
                    sections.Add(FormatRecommendedCourses(recommended.Courses));
                }
            }

            await dialogs.ShowScheduleReportAsync(
                "时间冲突检查报告",
                CleanPeriods(string.Join(Environment.NewLine + Environment.NewLine, sections)));
        }
        catch (Exception)
        {
            if (!sessionExpired) ShowBanner("检查时间冲突失败，请重试。", SystemBannerSeverity.Error);
        }
        finally
        {
            IsCheckingSchedule = false;
        }
    }

    private sealed record CourseFetchResult(IReadOnlyList<Course> Courses, string? Warning);

    private static string BuildScheduleHeader(
        CourseFetchResult favorites,
        CourseFetchResult enrolled,
        CourseFetchResult recommended)
    {
        var compared = new List<string>();
        var skipped = new List<string> { "已选课程内部" };

        if (favorites.Warning is null && enrolled.Warning is null
            && favorites.Courses.Count > 0 && enrolled.Courses.Count > 0)
            compared.Add("收藏与已选");
        else
            skipped.Add("收藏与已选");

        if (favorites.Warning is null && favorites.Courses.Count >= 2)
            compared.Add("收藏之间");
        else
            skipped.Add("收藏之间");

        if (favorites.Warning is null && recommended.Warning is null
            && favorites.Courses.Count > 0 && recommended.Courses.Count > 0)
            compared.Add("收藏与推荐（非已选）");
        else
            skipped.Add("收藏与推荐");

        if (enrolled.Warning is null && recommended.Warning is null
            && enrolled.Courses.Count > 0 && recommended.Courses.Count > 0)
            compared.Add("已选与推荐（非已选）");
        else
            skipped.Add("已选与推荐");

        if (recommended.Warning is null)
            skipped.Add("推荐课程内部");

        var sb = new StringBuilder();
        sb.AppendLine("数据来源状态：");
        sb.AppendLine($"- 收藏课程：{FormatSourceStatus(favorites, isRecommended: false)}");
        sb.AppendLine($"- 已选课程：{FormatSourceStatus(enrolled, isRecommended: false)}");
        sb.AppendLine($"- 推荐课程：{FormatSourceStatus(recommended, isRecommended: true)}");
        sb.Append(compared.Count > 0
            ? $"检查范围：仅检查{string.Join("、", compared)}；未检查{string.Join("、", skipped)}。"
            : "检查范围：本次未执行任何课程组合的冲突比较。");
        return sb.ToString();
    }

    private static string FormatSourceStatus(CourseFetchResult result, bool isRecommended)
    {
        var tag = isRecommended ? "，非已选" : string.Empty;
        if (result.Warning is not null)
        {
            return $"未读取（{result.Warning}，未覆盖{tag}）";
        }

        return $"{result.Courses.Count} 个教学班{(isRecommended ? "（非已选）" : string.Empty)}";
    }

    private static string FormatFavoriteCourses(IReadOnlyList<Course> courses)
    {
        if (courses.Count == 0)
        {
            return "当前收藏课程（只读，实时读取）：共 0 个教学班。";
        }

        var lines = courses.Select(FormatCourseDetails);
        return $"当前收藏课程（只读，实时读取，共 {courses.Count} 个教学班）：{Environment.NewLine}{string.Join(Environment.NewLine, lines)}";
    }

    private static string FormatRecommendedCourses(IReadOnlyList<Course> courses)
    {
        if (courses.Count == 0)
        {
            return "推荐课程列表（非已选）：当前无推荐课程。";
        }

        var lines = courses.Select(FormatCourseDetails);
        return $"推荐课程列表（非已选，仅供参考，共 {courses.Count} 个教学班）：{Environment.NewLine}{string.Join(Environment.NewLine, lines)}";
    }

    private static string FormatCourseDetails(Course course)
    {
        var name = string.IsNullOrWhiteSpace(course.Name) ? "未提供名称" : course.Name.Trim();
        var id = string.IsNullOrWhiteSpace(course.CourseId) ? "未提供" : course.CourseId.Trim();
        var teacher = string.IsNullOrWhiteSpace(course.TeacherName) ? "未提供" : course.TeacherName.Trim();
        var time = string.IsNullOrWhiteSpace(course.ClassLocation) ? "时间地点未提供" : course.ClassLocation.Trim();
        return $"- {name}  ·  班号：{id}  ·  教师：{teacher}  ·  时间地点：{time}";
    }

    private static string NormalizeErrorDetail(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return "未知错误";
        var cleaned = message.Trim().TrimEnd('。', '.', '，', ',', '；', ';');
        return cleaned.Length == 0 ? "未知错误" : cleaned;
    }

    private static string CleanPeriods(string text)
    {
        while (text.Contains("。。", StringComparison.Ordinal))
        {
            text = text.Replace("。。", "。", StringComparison.Ordinal);
        }

        return text.Replace("。，", "，", StringComparison.Ordinal);
    }

    private static async Task<CourseFetchResult> FetchCoursesSafelyAsync(
        Func<Task<IReadOnlyList<Course>>> fetch)
    {
        try
        {
            return new CourseFetchResult(await fetch(), null);
        }
        catch (Exception ex)
        {
            return new CourseFetchResult([], NormalizeErrorDetail(ex.Message));
        }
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
            IsGroupsEnabled = api.GroupsEnabled;
            AreAfterLoginButtonsVisible = true;
            if (IsGroupsEnabled)
            {
                ShowBanner("已启用选课组：旧方案升级后，未分组收藏也会一并提交；单班优先仅用于未分组。", SystemBannerSeverity.Warning);
            }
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
