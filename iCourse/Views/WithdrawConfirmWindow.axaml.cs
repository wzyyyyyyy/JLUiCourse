using Avalonia.Controls;
using Avalonia.Input;
using iCourse.Models;

namespace iCourse.Views;

public partial class WithdrawConfirmWindow : Window
{
    public WithdrawConfirmWindow()
    {
        InitializeComponent();
        CancelWithdraw.Click += (_, _) => Close(false);
        ConfirmWithdraw.Click += (_, _) => Close(true);
        Opened += (_, _) => CancelWithdraw.Focus();
        KeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape)
            {
                args.Handled = true;
                Close(false);
            }
        };
    }

    public WithdrawConfirmWindow(Course course) : this()
    {
        ArgumentNullException.ThrowIfNull(course);

        CourseNameText.Text = ValueOrFallback(course.Name);
        CourseIdText.Text = ValueOrFallback(course.CourseId);
        TeacherText.Text = ValueOrFallback(course.TeacherName);
        ScheduleText.Text = FormatSchedule(course);
        ClassTypeText.Text = ValueOrFallback(course.TeachingClassType);
    }

    public async Task<bool> ConfirmAsync(Window owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var result = await ShowDialog<bool?>(owner);
        return result == true;
    }

    private static string FormatSchedule(Course course)
    {
        var location = course.ClassLocation?.Trim() ?? string.Empty;
        var campus = course.Campus?.Trim() ?? string.Empty;
        if (location.Length > 0 && campus.Length > 0 && !location.Contains(campus, StringComparison.Ordinal))
        {
            return $"{campus} · {location}";
        }

        return ValueOrFallback(location.Length > 0 ? location : campus);
    }

    private static string ValueOrFallback(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "未提供" : value.Trim();
}
