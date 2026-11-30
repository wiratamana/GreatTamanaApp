using Avalonia.Controls;
using GTA.Tools.Impl.Teams;

namespace GTA.App.Teams;

/// <summary>
/// The one shared object that every view gets in its constructor. It owns the services and lets views talk to the
/// shell (open a chat, open the calendar, show a toast) without knowing about each other.
/// Everything here runs on the UI thread.
/// </summary>
public sealed class TeamsHub
{
    public TeamsService Service { get; } = new();
    public TeamsStore Store { get; } = new();

    /// <summary>Background check of the Activity feed + saved rooms. Created here, started/stopped by the shell (TeamsWindow).</summary>
    public NotificationPoller Notifications { get; }

    /// <summary>The Teams window (for dialogs: owner, file picker, clipboard).</summary>
    public Window Window { get; }

    /// <summary>True while the Teams window is the active (focused) window.</summary>
    public bool IsWindowActive { get; set; }

    /// <summary>
    /// Id of the room that is on screen right now (set by the chat view, null when the chat tab is not visible).
    /// The poller does not count / toast new messages of this room.
    /// </summary>
    public string? ActiveRoomId { get; set; }

    // Set by the shell (TeamsWindow). Views call the methods below, never the handlers.
    public Action<string, string?, string?, string?>? OpenChatHandler { get; set; }
    public Action<string?>? OpenCalendarHandler { get; set; }
    public Action<string, string, Action?>? ToastHandler { get; set; }

    public TeamsHub(Window window)
    {
        Window = window;
        Notifications = new NotificationPoller(this);
    }

    /// <summary>
    /// Switches to the Chats tab and shows the room. If the room is not in the local list yet, it is added first
    /// ("instantiate new"); if it is, it is just selected ("open existing").
    /// </summary>
    /// <param name="roomId">Teams room id.</param>
    /// <param name="name">Display name, used only when the room has to be added.</param>
    /// <param name="kind">Room kind, used only when the room has to be added.</param>
    /// <param name="focusMessageId">Optional message to scroll to / highlight.</param>
    public void OpenChat(string roomId, string? name = null, string? kind = null, string? focusMessageId = null)
        => OpenChatHandler?.Invoke(roomId, name, kind, focusMessageId);

    /// <summary>Switches to the Calendar tab. userEmail = also add this person (and show them) if given.</summary>
    public void OpenCalendar(string? userEmail = null) => OpenCalendarHandler?.Invoke(userEmail);

    /// <summary>Shows a toast card inside the Teams window. onClick runs when the user clicks the card.</summary>
    public void ShowToast(string title, string text, Action? onClick = null) => ToastHandler?.Invoke(title, text, onClick);
}
