using iCourse.Models;
using iCourse.Tests.Fakes;
using Newtonsoft.Json;

namespace iCourse.Tests.Models;

public sealed class UserCredentialsTests : IDisposable
{
    private const string Secret = "test-only-密碼-123!";
    private readonly FakeAppPaths paths = new(Directory.CreateTempSubdirectory().FullName);

    public void Dispose() => Directory.Delete(paths.DataDirectory, recursive: true);

    [Fact]
    public void SaveAndLoad_OnlyWindowsRestoresOptedInPassword()
    {
        var credentials = new UserCredentials(paths)
        {
            Username = "u",
            AutoLogin = true,
            Password = Secret,
            LastBatchId = "b",
            AutoSelectBatch = true
        };

        var json = File.ReadAllText(paths.CredentialsFilePath);
        Assert.DoesNotContain(Secret, json);
        Assert.DoesNotContain("\"Password\"", json);
        Assert.DoesNotContain(Secret, JsonConvert.SerializeObject(credentials));
        Assert.Equal(Secret, credentials.Password);
        var loaded = new UserCredentials(paths);
        loaded.Load();

        Assert.Equal("u", loaded.Username);
        Assert.Equal(OperatingSystem.IsWindows() ? Secret : string.Empty, loaded.Password);
        Assert.Equal("b", loaded.LastBatchId);
        Assert.Equal(OperatingSystem.IsWindows(), loaded.AutoLogin);
        Assert.True(loaded.AutoSelectBatch);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AutoLoginOff_KeepsPasswordOnlyInMemory(bool previouslyEnabled)
    {
        var credentials = new UserCredentials(paths) { Username = "u", Password = Secret };
        credentials.AutoLogin = previouslyEnabled;
        credentials.AutoLogin = false;

        Assert.Equal(Secret, credentials.Password);
        var json = File.ReadAllText(paths.CredentialsFilePath);
        Assert.DoesNotContain(Secret, json);
        Assert.DoesNotContain("ProtectedPassword", json);
        var loaded = new UserCredentials(paths);
        loaded.Load();
        Assert.False(loaded.AutoLogin);
        Assert.Empty(loaded.Password);
    }

    [Theory]
    [InlineData("""{"AutoLogin":true,"Username":"u","Password":"legacy"}""")]
    [InlineData("""{"AutoLogin":true,"Username":"u","ProtectedPassword":"bad!"}""")]
    [InlineData("""{"AutoLogin":true,"Username":"u","ProtectedPassword":"AQID"}""")]
    [InlineData("{")]
    public void Load_RejectsPlaintextOrCorruptCredentials(string json)
    {
        File.WriteAllText(paths.CredentialsFilePath, json);
        var loaded = new UserCredentials(paths);
        loaded.Load();
        Assert.False(loaded.AutoLogin);
        Assert.Empty(loaded.Password);
    }
}
