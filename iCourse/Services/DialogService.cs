using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using iCourse.Models;
using iCourse.ViewModels;
using iCourse.Views;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace iCourse.Services;

public sealed class DialogService(IServiceProvider services) : IDialogService
{
    private Window? scheduleReportWindow;

    public Task<bool> ConfirmReuseAsync(IReadOnlyList<Course> courses, TimeSpan age, CancellationToken token) =>
        RunOnUiThreadAsync(() => new ResumeWindow(courses, age).ChooseAsync(GetOwnerOrThrow(), token));

    public Task<SelectionPlan?> EditGroupsAsync(IReadOnlyList<Course> courses, SelectionPlan plan) =>
        RunOnUiThreadAsync(() => new SelectionGroupsWindow(courses, plan).ShowDialog<SelectionPlan?>(GetOwnerOrThrow()));

    public Task ShowEnrolledAsync(IJLUiCourseApi api) =>
        RunOnUiThreadAsync(() => new EnrolledWindow(api).ShowDialog(GetOwnerOrThrow()));

    public Task ShowScheduleReportAsync(string title, string report) =>
        RunOnUiThreadAsync(() =>
        {
            scheduleReportWindow?.Close();

            var viewer = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new SelectableTextBlock
                {
                    Text = report,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = Brushes.White
                }
            };

            var window = new Window
            {
                Title = title,
                Width = 680,
                Height = 480,
                MinWidth = 460,
                MinHeight = 320,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Background = Brush.Parse("#20242C"),
                RequestedThemeVariant = ThemeVariant.Dark
            };

            var closeButton = new Button
            {
                Content = "关闭",
                HorizontalAlignment = HorizontalAlignment.Right,
                MinWidth = 88
            };
            closeButton.Click += (_, _) => window.Close();

            var root = new Grid
            {
                Margin = new Thickness(20),
                RowDefinitions = new RowDefinitions("*,Auto"),
                RowSpacing = 12
            };
            Grid.SetRow(viewer, 0);
            Grid.SetRow(closeButton, 1);
            root.Children.Add(viewer);
            root.Children.Add(closeButton);
            window.Content = root;

            window.Closed += (_, _) =>
            {
                if (ReferenceEquals(scheduleReportWindow, window)) scheduleReportWindow = null;
            };
            scheduleReportWindow = window;
            window.Show(GetOwnerOrThrow());
            return Task.CompletedTask;
        });

    public Task ShowMessageAsync(string title, string message)
    {
        return RunOnUiThreadAsync(async () =>
        {
            var window = new MessageWindow
            {
                DataContext = ActivatorUtilities.CreateInstance<MessageWindowViewModel>(services, title, message)
            };

            await window.ShowDialog(GetOwnerOrThrow());
        });
    }

    public Task<string?> ShowCaptchaAsync(string base64Image)
    {
        return RunOnUiThreadAsync(async () =>
        {
            var viewModel = ActivatorUtilities.CreateInstance<CaptchaWindowViewModel>(services, base64Image);
            var window = new CaptchaWindow { DataContext = viewModel };
            return await window.ShowDialog<string?>(GetOwnerOrThrow());
        });
    }

    public Task<BatchInfo?> SelectBatchAsync(IReadOnlyList<BatchInfo> batches)
    {
        return RunOnUiThreadAsync(async () =>
        {
            var viewModel = ActivatorUtilities.CreateInstance<SelectBatchViewModel>(services, batches);
            var window = new SelectBatchWindow { DataContext = viewModel };
            return await window.ShowDialog<BatchInfo?>(GetOwnerOrThrow());
        });
    }

    public Task ShowQueryCoursesAsync()
    {
        return RunOnUiThreadAsync(async () =>
        {
            var viewModel = ActivatorUtilities.CreateInstance<QueryCourseWindowViewModel>(services);
            var window = new QueryCourseWindow { DataContext = viewModel };
            await viewModel.InitializeAsync();
            await window.ShowDialog(GetOwnerOrThrow());
        });
    }

    private static Window GetOwnerOrThrow()
    {
        if (Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop &&
            desktop.MainWindow is not null)
        {
            return desktop.MainWindow;
        }

        throw new InvalidOperationException("No main window is available for modal dialogs.");
    }

    private static Task RunOnUiThreadAsync(Func<Task> action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            return action();
        }

        var taskCompletionSource = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                await action();
                taskCompletionSource.SetResult();
            }
            catch (Exception exception)
            {
                taskCompletionSource.SetException(exception);
            }
        });

        return taskCompletionSource.Task;
    }

    private static Task<T> RunOnUiThreadAsync<T>(Func<Task<T>> action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            return action();
        }

        var taskCompletionSource = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                var result = await action();
                taskCompletionSource.SetResult(result);
            }
            catch (Exception exception)
            {
                taskCompletionSource.SetException(exception);
            }
        });

        return taskCompletionSource.Task;
    }
}
