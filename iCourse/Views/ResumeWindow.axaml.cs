using Avalonia.Controls;
using Avalonia.Threading;
using iCourse.Models;

namespace iCourse.Views;

public partial class ResumeWindow : Window
{
    public ResumeWindow()
    {
        InitializeComponent();
        CancelChoice.Click += (_, _) => Close();
        RefreshChoice.Click += (_, _) => Close(false);
        ResumeChoice.Click += (_, _) => Close(true);
    }

    internal ResumeWindow(IReadOnlyList<Course> courses, TimeSpan age) : this()
    {
        Summary.Text = $"上次列表 · {courses.Count} 门 · {(int)age.TotalSeconds} 秒前读取";
        CourseList.Text = string.Join(Environment.NewLine, courses.Select(c => $"{c.Name}　{c.TeacherName}　{c.CourseId}"));
    }

    internal async Task<bool> ChooseAsync(Window owner, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var registration = token.Register(() => Dispatcher.UIThread.Post(() => { if (IsVisible) Close(); }));
        var result = await ShowDialog<bool?>(owner);
        token.ThrowIfCancellationRequested();
        return result ?? throw new OperationCanceledException("取消继续选课");
    }
}
