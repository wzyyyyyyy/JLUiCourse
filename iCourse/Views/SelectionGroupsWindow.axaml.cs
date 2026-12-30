using Avalonia.Controls;
using iCourse.Models;
using System.Globalization;

namespace iCourse.Views;

public partial class SelectionGroupsWindow : Window
{
    private sealed class Draft(SelectionGroup group)
    {
        public string Title = group.Name;
        public string Count = group.Limit.ToString(CultureInfo.InvariantCulture);
        public List<string> Ids = [.. group.CourseIds];
    }

    private readonly List<Draft> groups;
    private readonly Dictionary<string, string> labels;
    private string[] available = [];
    private Draft? current;
    private bool reloading;

    public SelectionGroupsWindow() : this([], new SelectionPlan(false, []))
    {
    }

    public SelectionGroupsWindow(IReadOnlyList<Course> courses, SelectionPlan plan)
    {
        InitializeComponent();
        labels = courses.Where(c => !string.IsNullOrWhiteSpace(c.CourseId)).DistinctBy(c => c.CourseId)
            .ToDictionary(
                c => c.CourseId,
                c => string.IsNullOrWhiteSpace(c.TeacherName)
                    ? $"{c.Name}  ·  {c.CourseId}"
                    : $"{c.Name}  {c.TeacherName}  ·  {c.CourseId}");
        groups = plan.Groups.Select(g => new Draft(g)).ToList();
        EnablePlan.IsChecked = plan.Enabled;
        GroupPicker.SelectionChanged += (_, _) =>
        {
            if (!reloading) SelectGroup(GroupPicker.SelectedIndex);
        };
        GroupTitle.TextChanging += (_, _) => SyncCurrentDraft();
        TargetCount.TextChanging += (_, _) => SyncCurrentDraft();
        AddGroup.Click += (_, _) =>
        {
            var n = 1;
            while (groups.Any(g => g.Title.Trim() == $"选课组 {n}")) n++;
            groups.Add(new Draft(new SelectionGroup($"选课组 {n}", 1, [])));
            ReloadGroups(groups.Count - 1);
        };
        RemoveGroup.Click += (_, _) =>
        {
            var index = GroupPicker.SelectedIndex;
            if (index < 0 || index >= groups.Count) return;
            groups.RemoveAt(index);
            ReloadGroups(Math.Min(index, groups.Count - 1));
        };
        AvailableList.SelectionChanged += (_, _) => UpdateActions();
        MemberList.SelectionChanged += (_, _) => UpdateActions();
        AddCourse.Click += (_, _) =>
        {
            var index = AvailableList.SelectedIndex;
            if (current is null || index < 0 || index >= available.Length) return;
            current.Ids.Add(available[index]);
            RefreshLists(current.Ids.Count - 1, index);
        };
        RemoveCourse.Click += (_, _) =>
        {
            var index = MemberList.SelectedIndex;
            if (current is null || index < 0 || index >= current.Ids.Count) return;
            current.Ids.RemoveAt(index);
            RefreshLists(index, Math.Max(0, AvailableList.SelectedIndex));
        };
        MoveUp.Click += (_, _) => Move(-1);
        MoveDown.Click += (_, _) => Move(1);
        CancelPlan.Click += (_, _) => Close();
        SavePlan.Click += (_, _) => Save();
        ReloadGroups(groups.Count == 0 ? -1 : 0);
    }

    private void ReloadGroups(int index)
    {
        reloading = true;
        try
        {
            GroupPicker.ItemsSource = groups.Select(g => new TextBlock { Text = g.Title }).ToArray();
            GroupPicker.SelectedIndex = index;
        }
        finally
        {
            reloading = false;
        }
        SelectGroup(index);
    }

    private void SelectGroup(int index)
    {
        current = null;
        var draft = index >= 0 && index < groups.Count ? groups[index] : null;
        GroupTitle.Text = draft?.Title;
        TargetCount.Text = draft?.Count;
        current = draft;
        GroupFields.IsEnabled = RemoveGroup.IsEnabled = current is not null;
        RefreshLists(0);
    }

    private void RefreshLists(int selected, int left = 0)
    {
        var used = groups.SelectMany(g => g.Ids).ToHashSet();
        available = labels.Keys.Where(id => !used.Contains(id)).ToArray();
        AvailableHeader.Text = $"未分组收藏（{available.Length}）";
        AvailableList.ItemsSource = available.Select(id => labels[id]).ToArray();
        AvailableList.SelectedIndex = Math.Min(left, available.Length - 1);
        var ids = current?.Ids ?? [];
        MemberList.ItemsSource = ids.Select((id, i) => $"{i + 1}.  {labels.GetValueOrDefault(id, "收藏中缺失：" + id)}").ToArray();
        MemberList.SelectedIndex = Math.Min(selected, ids.Count - 1);
        ValidationMessage.Text = current is null ? "点击「新增组」，再从左侧加入收藏。" : "";
        UpdateActions();
    }

    private void UpdateActions()
    {
        AddCourse.IsEnabled = current is not null && AvailableList.SelectedIndex >= 0;
        var index = MemberList.SelectedIndex;
        RemoveCourse.IsEnabled = current is not null && index >= 0;
        MoveUp.IsEnabled = current is not null && index > 0;
        MoveDown.IsEnabled = current is not null && index >= 0 && index + 1 < current.Ids.Count;
    }

    private void Move(int delta)
    {
        var i = MemberList.SelectedIndex;
        var next = i + delta;
        if (current is null || i < 0 || next < 0 || next >= current.Ids.Count) return;
        var ids = current.Ids;
        (ids[i], ids[next]) = (ids[next], ids[i]);
        RefreshLists(next, AvailableList.SelectedIndex);
    }

    private void SyncCurrentDraft()
    {
        if (current is null) return;
        current.Title = GroupTitle.Text ?? "";
        current.Count = TargetCount.Text ?? "";
        if (GroupPicker.SelectedItem is TextBlock item) item.Text = current.Title;
    }

    private void Save()
    {
        SyncCurrentDraft();
        var enabled = EnablePlan.IsChecked == true;
        if (enabled && groups.Count == 0)
        {
            ValidationMessage.Text = "请至少新增一个选课组。";
            return;
        }
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var assigned = new HashSet<string>();
        var result = new List<SelectionGroup>();
        foreach (var draft in groups)
        {
            var name = draft.Title.Trim();
            var validCount = int.TryParse(draft.Count.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var limit)
                && limit > 0 && limit <= draft.Ids.Count;
            var error = name.Length == 0 || !names.Add(name) ? "请填写不重复的组名称。"
                : draft.Ids.Count == 0 ? "请加入至少一门收藏。"
                : !validCount ? $"目标门数须为 1 至 {draft.Ids.Count} 的整数。"
                : draft.Ids.Any(id => !assigned.Add(id)) ? "教学班重复，请移出重复项。"
                : enabled && draft.Ids.Any(id => !labels.ContainsKey(id)) ? "请移出收藏中缺失的教学班。" : null;
            if (error is not null)
            {
                var invalidIndex = groups.IndexOf(draft);
                if (GroupPicker.SelectedIndex != invalidIndex)
                    GroupPicker.SelectedIndex = invalidIndex;
                ValidationMessage.Text = error;
                return;
            }
            result.Add(new SelectionGroup(name, limit, [.. draft.Ids]));
        }
        Close(new SelectionPlan(enabled, [.. result]));
    }
}
