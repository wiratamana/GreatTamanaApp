#if CO_WORKER_USE
using System.Threading.Tasks;
using GTA.Core;

namespace GTA.App;

/// <summary>CO_WORKER_USE only: Settings window (encrypted credentials + additional system prompt). See SettingsWindow.</summary>
public partial class LlmChatWindow
{
    /// <summary>Opens the modal Settings window.</summary>
    internal async Task OpenSettingsWindowAsync()
    {
        var win = new SettingsWindow();
        bool saved = await win.ShowDialog<bool>(this);
        AppendLog(saved
            ? "[Settings] Settings saved (credentials encrypted; additional prompt in Credentials\\additional_system_prompt.txt)."
            : "[Settings] Closed without saving.");
    }

    /// <summary>
    /// Startup check.
    ///  - app_credentials.dat (API keys) missing or damaged: the AI cannot be called. Settings cannot fix that, so only a clear log line is written.
    ///  - my_credentials.dat is OPTIONAL: missing or empty never opens Settings. The matching tool just reports "credential is not set" when it is used.
    ///  - Settings opens on its own only when my_credentials.dat exists but cannot be read (the window shows why).
    /// </summary>
    internal async Task PromptForCredentialsIfNeededAsync()
    {
        if (SecureCredentialStore.AppStatus != SecureStoreStatus.Ok)
            AppendLog("[Settings] ⚠ " + SecureCredentialStore.AppStatusMessage +
                      " Get a complete release (the Credentials folder must contain app_credentials.dat).");

        if (SecureCredentialStore.Status == SecureStoreStatus.Corrupt)
        {
            AppendLog("[Settings] " + SecureCredentialStore.StatusMessage);
            await OpenSettingsWindowAsync();
            return;
        }

        if (SecureCredentialStore.UserCredentialsIncomplete())
            AppendLog("[Settings] Some service logins are empty. Services that need them cannot be used " +
                      "until you enter them (sidebar > Settings).");
    }
}
#endif
