using CommunityToolkit.Mvvm.ComponentModel;
using iCourse.Services;
using Newtonsoft.Json;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace iCourse.Models;

public partial class UserCredentials(IAppPaths paths) : ObservableObject
{
    private string username = string.Empty;
    private string password = string.Empty;
    private string lastBatchId = string.Empty;
    private bool autoLogin;
    private bool autoSelectBatch;

    public string Username
    {
        get => username;
        set
        {
            if (SetProperty(ref username, value))
            {
                Save();
            }
        }
    }

    [JsonIgnore, System.Text.Json.Serialization.JsonIgnore]
    public string Password
    {
        get => password;
        set
        {
            if (SetProperty(ref password, value) && autoLogin)
            {
                Save();
            }
        }
    }

    public string LastBatchId
    {
        get => lastBatchId;
        set
        {
            if (SetProperty(ref lastBatchId, value))
            {
                Save();
            }
        }
    }

    public bool AutoLogin
    {
        get => autoLogin;
        set
        {
            if (SetProperty(ref autoLogin, value && OperatingSystem.IsWindows()))
            {
                Save();
            }
        }
    }

    public bool AutoSelectBatch
    {
        get => autoSelectBatch;
        set
        {
            if (SetProperty(ref autoSelectBatch, value))
            {
                Save();
            }
        }
    }

    private void Save()
    {
        var protectedPassword = autoLogin && !string.IsNullOrEmpty(password) ? ProtectPassword() : null;
        var snapshot = new UserCredentialsSnapshot
        {
            Username = username,
            LastBatchId = lastBatchId,
            AutoSelectBatch = autoSelectBatch,
            AutoLogin = protectedPassword is not null,
            ProtectedPassword = protectedPassword
        };
        var json = JsonConvert.SerializeObject(snapshot, Formatting.Indented);
        File.WriteAllText(paths.CredentialsFilePath, json, Encoding.UTF8);
    }

    private string? ProtectPassword()
    {
        if (!OperatingSystem.IsWindows()) return null;

        var bytes = Encoding.UTF8.GetBytes(password);
        try
        {
            return Convert.ToBase64String(ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser));
        }
        catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException)
        {
            SetProperty(ref autoLogin, false, nameof(AutoLogin));
            return null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static string RestorePassword(string? encrypted)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(encrypted)) return string.Empty;

        try
        {
            var bytes = ProtectedData.Unprotect(Convert.FromBase64String(encrypted), null, DataProtectionScope.CurrentUser);
            try { return Encoding.UTF8.GetString(bytes); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or PlatformNotSupportedException)
        {
            return string.Empty;
        }
    }

    public void Load()
    {
        UserCredentialsSnapshot? loaded = null;
        if (File.Exists(paths.CredentialsFilePath))
        {
            try
            {
                var context = File.ReadAllText(paths.CredentialsFilePath, Encoding.UTF8);
                loaded = JsonConvert.DeserializeObject<UserCredentialsSnapshot>(context);
            }
            catch (JsonException)
            {
                // Invalid settings must not enable automatic login.
            }
        }

        loaded ??= new UserCredentialsSnapshot();
        username = loaded.Username ?? string.Empty;
        password = loaded.AutoLogin ? RestorePassword(loaded.ProtectedPassword) : string.Empty;
        autoLogin = !string.IsNullOrEmpty(password) && !string.IsNullOrEmpty(username);
        lastBatchId = loaded.LastBatchId ?? string.Empty;
        autoSelectBatch = loaded.AutoSelectBatch;

        OnPropertyChanged(nameof(AutoLogin));
        OnPropertyChanged(nameof(Username));
        OnPropertyChanged(nameof(Password));
        OnPropertyChanged(nameof(LastBatchId));
        OnPropertyChanged(nameof(AutoSelectBatch));
    }

    private sealed class UserCredentialsSnapshot
    {
        public string? Username { get; set; }
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string? ProtectedPassword { get; set; }
        public string? LastBatchId { get; set; }
        public bool AutoLogin { get; set; }
        public bool AutoSelectBatch { get; set; }
    }
}
