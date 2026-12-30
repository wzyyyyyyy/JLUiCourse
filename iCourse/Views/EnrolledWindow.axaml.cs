using Avalonia.Controls;
using Avalonia.Media;
using iCourse.Models;
using iCourse.Services;

namespace iCourse.Views;

public partial class EnrolledWindow : Window
{
    private readonly IJLUiCourseApi? api;
    private bool isLoading;
    private bool isSubmitting;
    private bool isClosed;

    internal Func<Course, Task<bool>>? ConfirmWithdrawOverride { get; set; }

    public EnrolledWindow()
    {
        InitializeWindow();
        SetStatus("当前未连接选课服务。", StatusTone.Neutral);
    }

    public EnrolledWindow(IJLUiCourseApi api)
    {
        this.api = api ?? throw new ArgumentNullException(nameof(api));
        InitializeWindow();
    }

    private void InitializeWindow()
    {
        InitializeComponent();

        CourseList.SelectionChanged += (_, _) => UpdateActionStates();
        RefreshButton.Click += async (_, _) => await LoadEnrolledAsync();
        CloseButton.Click += (_, _) => Close();
        WithdrawButton.Click += async (_, _) => await WithdrawSelectedAsync();

        Opened += async (_, _) => await LoadEnrolledAsync();
        Closing += (_, args) =>
        {
            if (isSubmitting)
            {
                args.Cancel = true;
                SetStatus("正在提交退课请求，请等待结果返回后再关闭窗口。", StatusTone.Warning);
            }
        };
        Closed += (_, _) => isClosed = true;

        UpdateActionStates();
    }

    private Course? SelectedCourse => (CourseList.SelectedItem as ListBoxItem)?.Tag as Course;

    internal async Task LoadEnrolledAsync(bool preserveStatus = false)
    {
        if (api is null || isLoading || isSubmitting || isClosed)
        {
            return;
        }

        isLoading = true;
        if (!preserveStatus)
        {
            SetStatus("正在加载已选课程…", StatusTone.Neutral);
        }

        UpdateActionStates();
        try
        {
            var courses = await api.GetEnrolledAsync();
            if (isClosed)
            {
                return;
            }

            CourseList.ItemsSource = courses.Select(BuildListItem).ToArray();
            CourseList.SelectedIndex = -1;

            if (!preserveStatus)
            {
                if (courses.Count == 0)
                {
                    SetStatus("当前批次暂无已选课程。", StatusTone.Neutral);
                }
                else
                {
                    SetStatus($"已加载 {courses.Count} 门课程。请先显式选中一门课程，再点击「退选所选课程」。", StatusTone.Neutral);
                }
            }
        }
        catch (InvalidOperationException error)
        {
            if (isClosed)
            {
                return;
            }

            CourseList.ItemsSource = Array.Empty<ListBoxItem>();
            CourseList.SelectedIndex = -1;
            var message = string.IsNullOrWhiteSpace(error.Message)
                ? "加载已选课程失败，请在官网核对。"
                : error.Message.Contains("官网", StringComparison.Ordinal)
                    ? error.Message
                    : $"{error.Message}，请在官网核对。";
            SetStatus(preserveStatus ? $"{StatusText.Text}（列表刷新失败：{message}）" : message, StatusTone.Error);
        }
        catch (Exception)
        {
            if (isClosed)
            {
                return;
            }

            CourseList.ItemsSource = Array.Empty<ListBoxItem>();
            CourseList.SelectedIndex = -1;
            const string fallback = "加载已选课程失败，请稍后刷新或在官网核对。";
            SetStatus(preserveStatus ? $"{StatusText.Text}（{fallback}）" : fallback, StatusTone.Error);
        }
        finally
        {
            isLoading = false;
            if (!isClosed)
            {
                UpdateActionStates();
            }
        }
    }

    internal async Task WithdrawSelectedAsync()
    {
        if (api is null || isLoading || isSubmitting || isClosed)
        {
            return;
        }

        var course = SelectedCourse;
        if (course is null)
        {
            SetStatus("请先显式选中一门已选课程。", StatusTone.Warning);
            return;
        }

        var confirmed = ConfirmWithdrawOverride is not null
            ? await ConfirmWithdrawOverride(course)
            : await new WithdrawConfirmWindow(course).ConfirmAsync(this);

        if (isClosed || isLoading || isSubmitting)
        {
            return;
        }

        if (!confirmed)
        {
            SetStatus("已取消退课操作。", StatusTone.Neutral);
            return;
        }

        if (!ReferenceEquals(SelectedCourse, course))
        {
            SetStatus("所选课程已变化，已取消本次退课提交。", StatusTone.Warning);
            return;
        }

        isSubmitting = true;
        SetStatus("正在提交退课，请勿关闭窗口…", StatusTone.Warning);
        UpdateActionStates();

        var succeeded = false;
        try
        {
            var resultMessage = await api.WithdrawAsync(course);
            succeeded = true;
            if (!isClosed)
            {
                CourseList.SelectedIndex = -1;
                SetStatus(string.IsNullOrWhiteSpace(resultMessage) ? "退课成功。" : resultMessage, StatusTone.Success);
            }
        }
        catch (InvalidOperationException error)
        {
            if (!isClosed)
            {
                CourseList.SelectedIndex = -1;
                var message = string.IsNullOrWhiteSpace(error.Message)
                    ? "退课失败，结果未确认，请勿重试，请在官网核对。"
                    : error.Message.Contains("官网核对", StringComparison.Ordinal)
                        ? error.Message
                        : $"{error.Message}，请勿重试，请在官网核对。";
                SetStatus(message, StatusTone.Error);
            }
        }
        catch (Exception)
        {
            if (!isClosed)
            {
                CourseList.SelectedIndex = -1;
                SetStatus("退课失败，结果未确认，请勿重试，请前往官网核对。", StatusTone.Error);
            }
        }
        finally
        {
            isSubmitting = false;
            if (!isClosed)
            {
                UpdateActionStates();
            }
        }

        if (succeeded && !isClosed)
        {
            await LoadEnrolledAsync(preserveStatus: true);
        }
    }

    private void UpdateActionStates()
    {
        var hasApi = api is not null;
        CourseList.IsEnabled = hasApi && !isLoading && !isSubmitting;
        RefreshButton.IsEnabled = hasApi && !isLoading && !isSubmitting;
        CloseButton.IsEnabled = !isSubmitting;
        WithdrawButton.IsEnabled = hasApi && !isLoading && !isSubmitting && SelectedCourse is not null;
    }

    private void SetStatus(string text, StatusTone tone)
    {
        StatusText.Text = text;
        StatusText.Foreground = tone switch
        {
            StatusTone.Success => Brush.Parse("#71D39A"),
            StatusTone.Warning => Brush.Parse("#F4CC91"),
            StatusTone.Error => Brush.Parse("#FF9696"),
            _ => Brush.Parse("#B8C0CC")
        };
    }

    private static ListBoxItem BuildListItem(Course course)
    {
        var title = string.IsNullOrWhiteSpace(course.Name) ? course.CourseId : course.Name;
        var teacher = string.IsNullOrWhiteSpace(course.TeacherName) ? "未提供" : course.TeacherName.Trim();
        var schedule = string.IsNullOrWhiteSpace(course.ClassLocation) ? "未提供" : course.ClassLocation.Trim();
        var classType = string.IsNullOrWhiteSpace(course.TeachingClassType) ? "未提供" : course.TeachingClassType.Trim();

        var content = new StackPanel
        {
            Spacing = 2,
            Margin = new Avalonia.Thickness(4, 3),
            Children =
            {
                new TextBlock
                {
                    Text = $"{title}  ·  班号：{course.CourseId}",
                    Foreground = Brushes.White,
                    FontWeight = FontWeight.SemiBold,
                    TextWrapping = TextWrapping.Wrap
                },
                new TextBlock
                {
                    Text = $"教师：{teacher}  ·  时间地点：{schedule}  ·  类型：{classType}",
                    Foreground = Brush.Parse("#B8C0CC"),
                    TextWrapping = TextWrapping.Wrap
                }
            }
        };

        return new ListBoxItem
        {
            Tag = course,
            Content = content
        };
    }

    private enum StatusTone
    {
        Neutral,
        Success,
        Warning,
        Error
    }
}
