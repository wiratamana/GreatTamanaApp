using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using GTA.Core;

namespace GTA.App;

/// <summary>
/// The ⚙ Settings window of the top-right menu: switches for three features (all ON by default).
///   • Context shrink — the tool context_shrink and the "your context is large" notice.
///   • Workers        — a Sub Agent may dispatch Workers.
///   • Clear old tool results — old, big tool results become a short placeholder in a large context.
/// A switch is applied AT ONCE (it is read by every running loop each time it needs it) and saved to settings\features.json
/// (see <see cref="FeatureFlags"/>). There is no Save button.
/// </summary>
public sealed class FeaturesWindow : Window
{
    private readonly TextBlock _status;

    public FeaturesWindow()
    {
        Title                 = "⚙ Settings";
        Width                 = 600;
        SizeToContent         = SizeToContent.Height;
        MinWidth              = 420;
        Background            = LlmChatWindow.BgMain;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        CanResize             = true;

        var root = new StackPanel { Margin = new Thickness(22, 18, 22, 14), Spacing = 8 };

        root.Children.Add(new TextBlock
        {
            Text       = "Settings",
            FontSize   = 18,
            FontWeight = FontWeight.SemiBold,
            Foreground = LlmChatWindow.ColText,
        });
        root.Children.Add(Muted("All features are ON by default. A change is applied at once and saved. Close the window when you are done."));

        // ── Context shrink ──
        root.Children.Add(Divider());
        var shrink = MakeCheck("✂  Context shrink", FeatureFlags.ContextShrinkEnabled);
        shrink.IsCheckedChanged += (_, _) =>
        {
            FeatureFlags.ContextShrinkEnabled = shrink.IsChecked == true;
            Persist("Context shrink");
        };
        root.Children.Add(shrink);
        root.Children.Add(Muted(
            "When the prompt of a model call reaches 500,000 tokens, the AI gets a notice to call the tool context_shrink. " +
            "The tool deletes the whole history and starts a fresh one: the AI's own handover brief + your original words. " +
            "The chat window keeps everything and shows a ✂ marker. Works for the main chat, Sub Agents and Workers.\n" +
            "OFF = the tool is not offered, no notice is sent, and a call to it is refused."));
        root.Children.Add(Warn(
            "Changing this changes the tool list. A chat that is already running writes its prompt cache once again at its next " +
            "message. If you turn it OFF while a chat is already huge, that chat stays huge."));

        // ── Workers ──
        root.Children.Add(Divider());
        var workers = MakeCheck("🧰  Workers (a Sub Agent can dispatch Workers)", FeatureFlags.WorkersEnabled);
        workers.IsCheckedChanged += (_, _) =>
        {
            FeatureFlags.WorkersEnabled = workers.IsChecked == true;
            Persist("Workers");
        };
        root.Children.Add(workers);
        root.Children.Add(Muted(
            "A Sub Agent may call dispatch_sub_agent itself, to get Workers for grunt work (2 levels only: Sub Agent → Worker). " +
            "Every Sub Agent is told this automatically. Every Worker costs tokens; they are all counted in the session total.\n" +
            "OFF = a Sub Agent can not dispatch (the call is refused and the Sub Agent is told to do the work itself). " +
            "Sub Agents that the main chat dispatches are not affected."));

        // ── Clear old tool results ──
        root.Children.Add(Divider());
        var clearOld = MakeCheck("🧹  Clear old tool results (saves tokens in long chats)", FeatureFlags.ClearOldToolResultsEnabled);
        clearOld.IsCheckedChanged += (_, _) =>
        {
            FeatureFlags.ClearOldToolResultsEnabled = clearOld.IsChecked == true;
            Persist("Clear old tool results");
        };
        root.Children.Add(clearOld);
        root.Children.Add(Muted(
            $"When the context reaches about {AppConfig.TOOL_RESULT_CLEAR_TRIGGER_TOKENS:N0} tokens, the text of OLD tool results (a big read_file, a big search, ...) " +
            $"is replaced by a short placeholder. The newest {AppConfig.TOOL_RESULT_CLEAR_KEEP_LAST} results are always kept. The tool call itself stays, " +
            "so the AI knows what it did and can call the tool again if it needs the content. Results of ask_questions, Sub Agents and Gemini are never cleared. " +
            "It is done in one big batch, and only when it saves a lot.\n" +
            "OFF = the history is never changed this way. The chat window always shows everything, in both cases."));
        root.Children.Add(Warn(
            "Clearing edits the middle of the history, so the prompt cache is written once again at the next model call (cache write price, 1.25x). " +
            "After that the cache works normally again. It applies to the main chat only (not to Sub Agents and Workers)."));

        _status = new TextBlock { FontSize = 11, Foreground = LlmChatWindow.ColMuted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        root.Children.Add(_status);

        var closeBtn = new Button
        {
            Content             = "Close",
            FontSize            = 12,
            Padding             = new Thickness(18, 7, 18, 7),
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin              = new Thickness(0, 6, 0, 0),
        };
        UiTheme.StyleButton(closeBtn, LlmChatWindow.ColAccent, Brushes.White);
        closeBtn.Click += (_, _) => Close();
        root.Children.Add(closeBtn);

        Content = root;
    }

    private void Persist(string what)
    {
        string? error = FeatureFlags.Save();
        _status.Foreground = error == null ? LlmChatWindow.ColMuted : new SolidColorBrush(Color.FromRgb(230, 120, 120));
        _status.Text = error == null
            ? $"Saved ({what}). File: {FeatureFlags.FilePath}"
            : $"⚠ The switch is applied for this run, but it could NOT be saved: {error}";
    }

    private static CheckBox MakeCheck(string text, bool isChecked)
    {
        var cb = new CheckBox { Content = text, IsChecked = isChecked, FontSize = 14, FontWeight = FontWeight.SemiBold };
        UiTheme.StyleCheckBox(cb, LlmChatWindow.ColText);
        return cb;
    }

    private static TextBlock Muted(string text) => new()
    {
        Text         = text,
        FontSize     = 11.5,
        Foreground   = LlmChatWindow.ColMuted,
        TextWrapping = TextWrapping.Wrap,
        Margin       = new Thickness(26, 0, 0, 0),
    };

    private static TextBlock Warn(string text) => new()
    {
        Text         = text,
        FontSize     = 11,
        Foreground   = LlmChatWindow.ColRetryAmber,
        TextWrapping = TextWrapping.Wrap,
        Margin       = new Thickness(26, 0, 0, 0),
    };

    private static Border Divider() => new()
    {
        Height     = 1,
        Background = LlmChatWindow.ColDivider,
        Margin     = new Thickness(0, 8, 0, 4),
    };
}
