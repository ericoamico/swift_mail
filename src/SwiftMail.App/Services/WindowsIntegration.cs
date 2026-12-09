using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using Microsoft.Win32;

namespace SwiftMail.App.Services;

/// <summary>Per-user installation, Start Menu shortcut, uninstall entry and "start with Windows" (no admin rights).</summary>
public static class WindowsIntegration
{
    public const string AppUserModelId = "SwiftMail.Desktop";
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\SwiftMail";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static string InstallDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "SwiftMail");
    public static string InstalledExePath => Path.Combine(InstallDirectory, "SwiftMail.exe");
    public static string CurrentExePath => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "SwiftMail.exe");
    private static string StartMenuShortcut => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "SwiftMail.lnk");
    private static string DesktopShortcut => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "SwiftMail.lnk");

    public static bool IsInstalledCopy => string.Equals(Path.GetFullPath(CurrentExePath), Path.GetFullPath(InstalledExePath), StringComparison.OrdinalIgnoreCase);

    /// <summary>Copies the running executable to %LOCALAPPDATA%\Programs\SwiftMail and registers shortcuts.</summary>
    public static string Install(bool desktopShortcut, string version)
    {
        Directory.CreateDirectory(InstallDirectory);
        if (!IsInstalledCopy) File.Copy(CurrentExePath, InstalledExePath, overwrite: true);
        CreateShortcut(StartMenuShortcut, InstalledExePath, "Cliente de e-mail SwiftMail");
        if (desktopShortcut) CreateShortcut(DesktopShortcut, InstalledExePath, "Cliente de e-mail SwiftMail");
        using var key = Registry.CurrentUser.CreateSubKey(UninstallKey);
        key.SetValue("DisplayName", "SwiftMail");
        key.SetValue("DisplayVersion", version);
        key.SetValue("Publisher", "SwiftMail");
        key.SetValue("DisplayIcon", InstalledExePath);
        key.SetValue("InstallLocation", InstallDirectory);
        key.SetValue("UninstallString", $"\"{InstalledExePath}\" --uninstall");
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        return InstalledExePath;
    }

    public static void UpdateInstalledVersion(string version)
    {
        using var key = Registry.CurrentUser.OpenSubKey(UninstallKey, writable: true);
        key?.SetValue("DisplayVersion", version);
    }

    /// <summary>Removes shortcuts, registry entries and (after exit) the executable. User data is kept unless requested.</summary>
    public static void Uninstall(bool removeData, string dataDirectory)
    {
        SetStartWithWindows(false);
        foreach (var lnk in new[] { StartMenuShortcut, DesktopShortcut })
            try { if (File.Exists(lnk)) File.Delete(lnk); } catch (IOException) { }
        Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, throwOnMissingSubKey: false);
        var script = $"/c timeout /t 3 /nobreak >nul & rmdir /s /q \"{InstallDirectory}\"";
        if (removeData) script += $" & rmdir /s /q \"{dataDirectory}\"";
        Process.Start(new ProcessStartInfo("cmd.exe", script) { CreateNoWindow = true, UseShellExecute = false, WindowStyle = ProcessWindowStyle.Hidden });
    }

    public static bool GetStartWithWindows()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue("SwiftMail") is string;
    }

    public static void SetStartWithWindows(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled) key.SetValue("SwiftMail", $"\"{CurrentExePath}\" --minimized");
        else key.DeleteValue("SwiftMail", throwOnMissingValue: false);
    }

    private static void CreateShortcut(string path, string target, string description)
    {
        var link = (IShellLinkW)new ShellLink();
        link.SetPath(target);
        link.SetWorkingDirectory(Path.GetDirectoryName(target)!);
        link.SetDescription(description);
        link.SetIconLocation(target, 0);
        ((IPersistFile)link).Save(path, true);
        Marshal.ReleaseComObject(link);
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink { }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszFile, int cchMaxPath, IntPtr pfd, int fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszName, int cchMaxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszDir, int cchMaxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszArgs, int cchMaxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszIconPath, int cchIconPath, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, int dwReserved);
        void Resolve(IntPtr hwnd, int fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }
}

/// <summary>Replaces the running single-file executable with a verified update and restarts.</summary>
public static class UpdateInstaller
{
    public static void ApplyAndRestart(string verifiedNewExe)
    {
        var current = WindowsIntegration.CurrentExePath;
        var backup = current + ".old";
        if (File.Exists(backup)) File.Delete(backup);
        // Windows allows renaming a running executable, but not overwriting it.
        File.Move(current, backup);
        try
        {
            File.Copy(verifiedNewExe, current, overwrite: false);
        }
        catch
        {
            File.Move(backup, current);
            throw;
        }
        Process.Start(new ProcessStartInfo(current, "--updated") { UseShellExecute = false });
    }

    /// <summary>Removes the previous executable left behind by an update.</summary>
    public static void CleanupAfterUpdate()
    {
        var backup = WindowsIntegration.CurrentExePath + ".old";
        for (var i = 0; i < 10 && File.Exists(backup); i++)
        {
            try { File.Delete(backup); }
            catch (IOException) { Thread.Sleep(500); }
            catch (UnauthorizedAccessException) { Thread.Sleep(500); }
        }
    }
}

/// <summary>Ensures one instance per user; a second launch asks the first to show its window.</summary>
public sealed class SingleInstance : IDisposable
{
    private const string Name = "SwiftMail-8C6F3B1E";
    private readonly Mutex _mutex;
    private readonly CancellationTokenSource _cts = new();
    public bool IsFirst { get; }
    public event EventHandler? ActivationRequested;

    public SingleInstance()
    {
        _mutex = new Mutex(true, $"Local\\{Name}-{Environment.UserName}", out var created);
        IsFirst = created;
        if (IsFirst) _ = ListenAsync();
    }

    private string PipeName => $"{Name}-{Environment.UserName}";

    private async Task ListenAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(PipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(_cts.Token);
                ActivationRequested?.Invoke(this, EventArgs.Empty);
            }
            catch (OperationCanceledException) { return; }
            catch (IOException) { await Task.Delay(500); }
        }
    }

    public void SignalFirstInstance()
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            client.Connect(2000);
        }
        catch (Exception) { }
    }

    public void Dispose()
    {
        _cts.Cancel();
        if (IsFirst) _mutex.ReleaseMutex();
        _mutex.Dispose();
    }
}
