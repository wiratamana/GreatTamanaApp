using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Avalonia;
using GTA.Core;

namespace GTA.App;

// Custom args (stripped before Avalonia sees them): --screenshot-dir <path> / -sd <path>
// Teams plug-in args (read by GTA.App.Teams from the command line): --join-meeting "<yyyy-MM-dd HH:mm | HH:mm | https link>" and --meeting-debug
internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        SessionFileLogger.Initialize();

        NativeAppId.SetCurrentProcessExplicitAppUserModelId();

        SessionFileLogger.Log($"Startup args: [{string.Join(" ", args)}]");
        // Multiple instances are allowed by default. Only with --single-instance a second copy is refused.
        if (!AcquireSingleInstance(args))
        {
            const string msg = "Another instance of this app is already running. This copy exits. " +
                               "(--single-instance is set; remove it to run several instances.)";
            SessionFileLogger.Log(msg);
            Console.Error.WriteLine(msg);
            SessionFileLogger.Close();
            return 2;
        }
#if CO_WORKER_USE
        // Decrypt Credentials\app_credentials.dat (API keys) and Credentials\my_credentials.dat (user logins, optional) into memory.
        // Never throws; a bad file is reported in the log / Settings.
        SecureCredentialStore.Load();
        SessionFileLogger.Log($"App credential file: {SecureCredentialStore.AppStatus} ({SecureCredentialStore.AppStatusMessage})");
        SessionFileLogger.Log($"User credential file: {SecureCredentialStore.Status} ({SecureCredentialStore.StatusMessage})");
#endif


        var (screenshotDir, avaloniaArgs) = ExtractArg(args, "--screenshot-dir", "-sd");

        if (!string.IsNullOrWhiteSpace(screenshotDir))
        {
            App.ScreenshotOutputDir = Path.GetFullPath(screenshotDir);
            SessionFileLogger.Log($"Screenshot dir override: {App.ScreenshotOutputDir}");
        }

        int exitCode = BuildAvaloniaApp().StartWithClassicDesktopLifetime(avaloniaArgs);

        SessionFileLogger.Log($"Avalonia exit code: {exitCode}");
        SessionFileLogger.Close();
        return exitCode;
    }

    // Held for the whole process lifetime (never released on purpose).
    private static Mutex? _singleInstanceMutex;

    /// <summary>
    /// Multiple instances are allowed by default. The guard is OPT-IN: start with --single-instance
    /// (or GTA_SINGLE_INSTANCE=1) and this returns false if another instance of THIS exe path is running.
    /// Fails open: if the mutex cannot be created, the app starts anyway.
    /// </summary>
    private static bool AcquireSingleInstance(string[] args)
    {
        bool wantSingle = args.Any(a => string.Equals(a, "--single-instance", StringComparison.OrdinalIgnoreCase))
                          || Environment.GetEnvironmentVariable("GTA_SINGLE_INSTANCE") == "1";
        if (!wantSingle) return true;

        try
        {
            // One mutex per exe path, so a copy of the app in another folder is not blocked.
            string exePath = (Environment.ProcessPath ?? AppContext.BaseDirectory).ToLowerInvariant();
            string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(exePath)))[..16];
            var mutex = new Mutex(initiallyOwned: true, $"Local\\GTA.App.{key}", out bool createdNew);
            if (!createdNew)
            {
                mutex.Dispose();
                return false;
            }
            _singleInstanceMutex = mutex;
            return true;
        }
        catch (Exception ex)
        {
            SessionFileLogger.LogException("Single-instance guard failed; starting anyway", ex);
            return true;
        }
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

    /// <summary>Removes the first flag matching any of names plus its value; returns the value and the remaining args.</summary>
    private static (string? value, string[] remaining) ExtractArg(
        string[] args, params string[] names)
    {
        var nameSet   = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        var remaining = new List<string>();
        string? value = null;

        for (int i = 0; i < args.Length; i++)
        {
            if (value is null && nameSet.Contains(args[i]) && i + 1 < args.Length)
                value = args[++i];
            else
                remaining.Add(args[i]);
        }

        return (value, remaining.ToArray());
    }
}
