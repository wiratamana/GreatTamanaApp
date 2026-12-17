using System;
using Avalonia.Threading;
using GTA.Core;

namespace GTA.App;

/// <summary>
/// Pop-up cards (bottom-right of the screen, always on top) for LLM chat events: a chat or a Task finished.
/// Same look as the Teams toasts (see <see cref="ToastCard"/>). Safe to call from any thread. Never throws.
/// </summary>
internal static class ToastNotifier
{
    private const int DefaultSeconds = 10;

    public static void Register() { }

    public static void Unregister()
    {
        try { Dispatcher.UIThread.Post(DesktopToastStack.CloseAll); }
        catch (Exception) { }
    }

    public static void ShowToast(string title, string message,
                                 ToastKind kind = ToastKind.Success, Action? onClick = null, string appLabel = "LLM Chat")
    {
        try
        {
            SessionFileLogger.Log("ToastNotifier", $"{title}: {message}");
        }
        catch (Exception)
        {
        }

        try
        {
            Dispatcher.UIThread.Post(() =>
            {
                try { DesktopToastStack.Show(appLabel, title, message, kind, null, DefaultSeconds, onClick); }
                catch (Exception) { }
            });
        }
        catch (Exception)
        {
        }
    }
}
