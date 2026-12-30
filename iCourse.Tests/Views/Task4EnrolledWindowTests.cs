using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using iCourse.Models;
using iCourse.Services;
using iCourse.Views;

namespace iCourse.Tests.Views;

[Collection("Headless UI")]
public sealed class Task4EnrolledWindowTests(HeadlessFixture app)
{
    private static Course SampleCourse(string id = "JXB-001", string name = "高等数学") => new()
    {
        CourseId = id,
        Name = name,
        TeacherName = "张老师",
        ClassLocation = "周一 1-2节 逸夫楼101",
        Campus = "中心校区",
        TeachingClassType = "XGKC",
        SecretVal = "sec-1"
    };

    [Fact]
    public Task ConfirmWindow_ShowsRequiredDetailsAndDefaultsToCancel() => app.Run(() =>
    {
        var dialog = new WithdrawConfirmWindow(SampleCourse());
        try
        {
            dialog.Show();
            dialog.UpdateLayout();

            var texts = dialog.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text ?? string.Empty).ToArray();
            var joined = string.Join(" | ", texts);
            Assert.Contains("高等数学", joined, StringComparison.Ordinal);
            Assert.Contains("JXB-001", joined, StringComparison.Ordinal);
            Assert.Contains("张老师", joined, StringComparison.Ordinal);
            Assert.Contains("周一 1-2节 逸夫楼101", joined, StringComparison.Ordinal);
            Assert.Contains("名额难以恢复", joined, StringComparison.Ordinal);

            var cancel = dialog.FindControl<Button>("CancelWithdraw")!;
            var confirm = dialog.FindControl<Button>("ConfirmWithdraw")!;
            Assert.True(cancel.IsDefault);
            Assert.True(cancel.IsCancel);
            Assert.False(confirm.IsDefault);
            Assert.False(confirm.IsCancel);
        }
        finally
        {
            dialog.Close(false);
        }
    });

    [Theory]
    [InlineData("close")]
    [InlineData("escape")]
    [InlineData("enter")]
    [InlineData("cancel")]
    [InlineData("confirm")]
    public Task ConfirmWindow_OnlyExplicitConfirmReturnsTrue(string action) => app.Run(async () =>
    {
        var owner = new Window();
        var dialog = new WithdrawConfirmWindow(SampleCourse());
        try
        {
            owner.Show();
            var pending = dialog.ConfirmAsync(owner);
            Dispatcher.UIThread.RunJobs();
            Assert.False(pending.IsCompleted);

            switch (action)
            {
                case "close":
                    dialog.Close();
                    break;
                case "escape":
                    dialog.RaiseEvent(new KeyEventArgs
                    {
                        RoutedEvent = InputElement.KeyDownEvent,
                        Key = Key.Escape,
                        Source = dialog
                    });
                    break;
                case "enter":
                    dialog.FindControl<Button>("CancelWithdraw")!.RaiseEvent(
                        new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    break;
                case "cancel":
                    dialog.Close(false);
                    break;
                case "confirm":
                    dialog.Close(true);
                    break;
            }

            var confirmed = await pending.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(action == "confirm", confirmed);
        }
        finally
        {
            owner.Close();
        }
    });

    [Fact]
    public Task EnrolledWindow_ParameterlessDesignConstructorDoesNotLoadOrSubmit() => app.Run(async () =>
    {
        var window = new EnrolledWindow();
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var list = window.FindControl<ListBox>("CourseList")!;
            var refresh = window.FindControl<Button>("RefreshButton")!;
            var withdraw = window.FindControl<Button>("WithdrawButton")!;
            var close = window.FindControl<Button>("CloseButton")!;

            Assert.False(list.IsEnabled);
            Assert.False(refresh.IsEnabled);
            Assert.False(withdraw.IsEnabled);
            Assert.True(close.IsEnabled);
            Assert.Equal(0, list.ItemCount);

            await window.LoadEnrolledAsync();
            await window.WithdrawSelectedAsync();

            Assert.Equal(0, list.ItemCount);
            Assert.Contains("未连接", window.FindControl<TextBlock>("StatusText")!.Text, StringComparison.Ordinal);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task EnrolledWindow_LoadsOnOpenWithNoAutoSelectionAndSingleSelectMode() => app.Run(async () =>
    {
        var api = new FakeEnrolledApi([SampleCourse("JXB-1", "课程一"), SampleCourse("JXB-2", "课程二")]);
        var window = new EnrolledWindow(api);
        try
        {
            window.Show();
            await WaitForAsync(() => api.GetEnrolledCalls == 1 && window.FindControl<ListBox>("CourseList")!.ItemCount == 2);

            var list = window.FindControl<ListBox>("CourseList")!;
            var withdraw = window.FindControl<Button>("WithdrawButton")!;

            Assert.Equal(SelectionMode.Single, list.SelectionMode);
            Assert.Equal(-1, list.SelectedIndex);
            Assert.False(withdraw.IsEnabled);

            list.SelectedIndex = 0;
            Dispatcher.UIThread.RunJobs();
            Assert.True(withdraw.IsEnabled);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task EnrolledWindow_CancelConfirmationDoesNotCallWithdraw() => app.Run(async () =>
    {
        var api = new FakeEnrolledApi([SampleCourse()]);
        var window = new EnrolledWindow(api)
        {
            ConfirmWithdrawOverride = _ => Task.FromResult(false)
        };
        try
        {
            window.Show();
            await WaitForAsync(() => api.GetEnrolledCalls == 1);

            var list = window.FindControl<ListBox>("CourseList")!;
            list.SelectedIndex = 0;
            await window.WithdrawSelectedAsync();

            Assert.Equal(0, api.WithdrawCalls);
            Assert.Contains("已取消", window.FindControl<TextBlock>("StatusText")!.Text, StringComparison.Ordinal);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task EnrolledWindow_PreventsDuplicateSubmitAndClosingWhileSubmittingThenRefreshesOnSuccess() => app.Run(async () =>
    {
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = new FakeEnrolledApi([SampleCourse("JXB-1", "课程一")])
        {
            WithdrawHandler = _ =>
            {
                started.TrySetResult();
                return gate.Task;
            }
        };
        var window = new EnrolledWindow(api)
        {
            ConfirmWithdrawOverride = _ => Task.FromResult(true)
        };
        try
        {
            window.Show();
            await WaitForAsync(() => api.GetEnrolledCalls == 1);

            var list = window.FindControl<ListBox>("CourseList")!;
            var withdraw = window.FindControl<Button>("WithdrawButton")!;
            var refresh = window.FindControl<Button>("RefreshButton")!;
            var close = window.FindControl<Button>("CloseButton")!;
            list.SelectedIndex = 0;

            var submitTask = window.WithdrawSelectedAsync();
            await started.Task.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.False(withdraw.IsEnabled);
            Assert.False(refresh.IsEnabled);
            Assert.False(close.IsEnabled);
            Assert.False(list.IsEnabled);

            // Attempt duplicate submit and close while submitting.
            await window.WithdrawSelectedAsync();
            Assert.Equal(1, api.WithdrawCalls);

            window.Close();
            Dispatcher.UIThread.RunJobs();
            Assert.True(window.IsVisible);

            // Now complete withdrawal with success.
            api.Courses = [];
            gate.SetResult("已退课：课程一（JXB-1）");
            await submitTask.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Equal(2, api.GetEnrolledCalls);
            Assert.Equal(0, list.ItemCount);
            Assert.Contains("已退课", window.FindControl<TextBlock>("StatusText")!.Text, StringComparison.Ordinal);
        }
        finally
        {
            gate.TrySetResult("已退课");
            window.Close();
        }
    });

    [Fact]
    public Task EnrolledWindow_FailurePromptsOfficialSiteCheckWithoutRetryOrSecretLeak() => app.Run(async () =>
    {
        var api = new FakeEnrolledApi([SampleCourse("JXB-1", "课程一")])
        {
            WithdrawHandler = _ => Task.FromException<string>(new Exception("sensitive-token-leak"))
        };
        var window = new EnrolledWindow(api)
        {
            ConfirmWithdrawOverride = _ => Task.FromResult(true)
        };
        try
        {
            window.Show();
            await WaitForAsync(() => api.GetEnrolledCalls == 1);

            window.FindControl<ListBox>("CourseList")!.SelectedIndex = 0;
            await window.WithdrawSelectedAsync();

            var status = window.FindControl<TextBlock>("StatusText")!.Text ?? string.Empty;
            Assert.Equal(1, api.WithdrawCalls);
            Assert.Equal(1, api.GetEnrolledCalls);
            Assert.Contains("官网核对", status, StringComparison.Ordinal);
            Assert.Contains("勿重试", status, StringComparison.Ordinal);
            Assert.DoesNotContain("sensitive-token-leak", status, StringComparison.Ordinal);
            Assert.True(window.FindControl<Button>("CloseButton")!.IsEnabled);
        }
        finally
        {
            window.Close();
        }
    });

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Timed out waiting for UI condition.");
            }

            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }
    }

    private sealed class FakeEnrolledApi(IReadOnlyList<Course> initialCourses) : IJLUiCourseApi
    {
        public IReadOnlyList<Course> Courses { get; set; } = initialCourses;
        public int GetEnrolledCalls { get; private set; }
        public int WithdrawCalls { get; private set; }
        public Func<Course, Task<string>>? WithdrawHandler { get; set; }

        public bool UseFavoriteCache { get; set; }
        public string PriorityCourseId { get; set; } = string.Empty;

        public Task LoginAsync(string username, string password) => Task.CompletedTask;
        public Task StartSelectClassAsync() => Task.CompletedTask;
        public void StopSelectClass() { }
        public Task<List<Course>> QueryCoursesAsync(int index, int pageMaxSize) => Task.FromResult<List<Course>>([]);
        public Task<List<Course>> QueryCoursesAsync(int index, int pageMaxSize, string key) => Task.FromResult<List<Course>>([]);
        public Task AddToFavoritesAsync(Course course) => Task.CompletedTask;
        public Task SetBatchIdAsync(BatchInfo batch) => Task.CompletedTask;

        public Task<IReadOnlyList<Course>> GetEnrolledAsync()
        {
            GetEnrolledCalls++;
            return Task.FromResult(Courses);
        }

        public Task<string> WithdrawAsync(Course course)
        {
            WithdrawCalls++;
            return WithdrawHandler is not null
                ? WithdrawHandler(course)
                : Task.FromResult($"已退课：{course.Name}（{course.CourseId}）");
        }
    }
}
