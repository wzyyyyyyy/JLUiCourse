using Avalonia.Controls;
using iCourse.Models;
using iCourse.Views;

namespace iCourse.Tests.Views;

[Collection("Headless UI")]
public sealed class ResumeWindowTests(HeadlessFixture app)
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public Task OnlyExplicitChoiceCanContinue(bool? choice) => app.Run(async () =>
    {
        var owner = new Window();
        var dialog = new ResumeWindow([new Course { Name = "测试课", CourseId = "T01" }], TimeSpan.FromMinutes(2));
        try
        {
            owner.Show();
            var pending = dialog.ChooseAsync(owner, CancellationToken.None);
            Assert.False(pending.IsCompleted);
            if (choice.HasValue)
            {
                dialog.Close(choice.Value);
                Assert.Equal(choice.Value, await pending.WaitAsync(TimeSpan.FromSeconds(2)));
            }
            else
            {
                dialog.Close();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(2)));
            }
        }
        finally { owner.Close(); }
    });
}
