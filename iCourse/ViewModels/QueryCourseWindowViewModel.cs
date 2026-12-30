using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using iCourse.Models;
using iCourse.Services;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace iCourse.ViewModels;

public partial class QueryCourseWindowViewModel(IJLUiCourseApi api, IDialogService dialogs) : ObservableObject
{
    [ObservableProperty]
    private List<Course> courses = [];

    [ObservableProperty]
    private string queryText = string.Empty;

    [ObservableProperty]
    private bool buttonEnabled;

    [ObservableProperty]
    private int currentPage = 1;

    public Task InitializeAsync() => LoadPageAsync(CurrentPage);

    [RelayCommand]
    private async Task PreviousPage()
    {
        if (CurrentPage == 1)
        {
            return;
        }

        await LoadPageAsync(CurrentPage - 1);
    }

    [RelayCommand]
    private Task NextPage() => LoadPageAsync(CurrentPage + 1);

    [RelayCommand]
    private Task Query() => LoadPageAsync(1);

    [RelayCommand]
    private async Task AddToFavorites(Course course)
    {
        if (!ButtonEnabled) return;
        ButtonEnabled = false;
        try
        {
            await api.AddToFavoritesAsync(course);
        }
        catch (Exception)
        {
            await dialogs.ShowMessageAsync("收藏失败", "请检查登录状态和网络，确认收藏列表后再试。");
        }
        finally
        {
            ButtonEnabled = true;
        }
    }

    private async Task LoadPageAsync(int page)
    {
        ButtonEnabled = false;
        try
        {
            Courses = string.IsNullOrWhiteSpace(QueryText)
                ? await api.QueryCoursesAsync(page, 15)
                : await api.QueryCoursesAsync(page, 15, QueryText);
            CurrentPage = page;
        }
        catch (Exception)
        {
            await dialogs.ShowMessageAsync("查询失败", "请检查登录状态和网络后重试。");
        }
        finally
        {
            ButtonEnabled = true;
        }
    }
}
