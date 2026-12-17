using Avalonia.Controls;

namespace GTA.App.Teams;

/// <summary>
/// Entry point found by GTA.App (AppPluginHost) when GTA.App.Teams.dll is next to the exe.
/// The main window shows the button; a click opens (or re-activates) the Teams window.
/// </summary>
public sealed class TeamsPlugin : IAppSubWindowPlugin
{
    public string Id => "teams";
    public string ButtonText => "💬 Teams";
    public string ToolTipText => "Open Teams: chats, notifications and calendar";

    public TeamsPlugin()
    {
        // "--join-meeting <time or link>" on the command line joins a meeting right after start-up.
        MeetingAutoJoin.StartIfRequested();
    }

    public Window CreateWindow() => new TeamsWindow();
}
