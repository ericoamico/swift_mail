namespace SwiftMail.Infrastructure;

/// <summary>Locations of every file SwiftMail writes. Everything lives under one per-user data directory.</summary>
public sealed class AppPaths
{
    public string DataDirectory { get; }
    public string DatabasePath => Path.Combine(DataDirectory, "swiftmail.db");
    public string LogsDirectory => Path.Combine(DataDirectory, "logs");
    public string AttachmentCacheDirectory => Path.Combine(DataDirectory, "attachments");
    public string UpdatesDirectory => Path.Combine(DataDirectory, "updates");
    public string BackupsDirectory => Path.Combine(DataDirectory, "backups");
    public string WebViewDataDirectory => Path.Combine(DataDirectory, "webview");
    /// <summary>Optional OAuth client configuration (never shipped with the app).</summary>
    public string OAuthConfigPath => Path.Combine(DataDirectory, "oauth-clients.json");

    public AppPaths(string? dataDirectory = null)
    {
        DataDirectory = dataDirectory
            ?? Environment.GetEnvironmentVariable("SWIFTMAIL_DATA_DIR")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SwiftMail");
    }

    public void EnsureCreated()
    {
        foreach (var dir in new[] { DataDirectory, LogsDirectory, AttachmentCacheDirectory, UpdatesDirectory, BackupsDirectory })
            Directory.CreateDirectory(dir);
    }
}
