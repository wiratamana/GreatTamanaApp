using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using GTA.Core;

namespace GTA.App;

/// <summary>
/// The ⚙ Settings window of the top-right menu: switches for three features (ON by default, except "Clear old tool results").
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
        root.Children.Add(Muted("All features are ON by default, except 'Clear old tool results' (it forces a full prompt-cache rewrite). A change is applied at once and saved. Close the window when you are done."));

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
            "When the prompt of a model call reaches the trigger size below, the AI gets a notice to call the tool context_shrink. " +
            "The tool deletes the whole history and starts a fresh one: the AI's own handover brief + your original words. " +
            "The chat window keeps everything and shows a ✂ marker. Works for the main chat, Sub Agents and Workers.\n" +
            "OFF = the tool is not offered, no notice is sent, and a call to it is refused."));
        root.Children.Add(ThresholdRow(
            "Trigger at (tokens):",
            () => FeatureFlags.ContextShrinkThresholdTokens,
            v  => FeatureFlags.ContextShrinkThresholdTokens = v,
            FeatureFlags.ContextShrinkThresholdMin, FeatureFlags.ContextShrinkThresholdMax,
            AppConfig.CONTEXT_SHRINK_SUGGEST_TOKENS, "Context shrink trigger"));
        root.Children.Add(Muted(
            "A change is used from the next message on. If the AI ignores the notice, it comes again after the prompt grew by another " +
            $"{AppConfig.CONTEXT_SHRINK_RESUGGEST_STEP:N0} tokens."));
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
            "When the context reaches the trigger size below, the text of OLD tool results (a big read_file, a big search, ...) " +
            $"is replaced by a short placeholder. The newest {AppConfig.TOOL_RESULT_CLEAR_KEEP_LAST} results are always kept. The tool call itself stays, " +
            "so the AI knows what it did and can call the tool again if it needs the content. Results of ask_questions, Sub Agents and Gemini are never cleared. " +
            "It is done in one big batch, and only when it saves a lot.\n" +
            "OFF = the history is never changed this way. The chat window always shows everything, in both cases."));
        root.Children.Add(ThresholdRow(
            "Trigger at (tokens):",
            () => FeatureFlags.ClearOldToolResultsThresholdTokens,
            v  => FeatureFlags.ClearOldToolResultsThresholdTokens = v,
            FeatureFlags.ClearOldToolResultsThresholdMin, FeatureFlags.ClearOldToolResultsThresholdMax,
            AppConfig.TOOL_RESULT_CLEAR_TRIGGER_TOKENS, "Clear old tool results trigger"));
        root.Children.Add(Warn(
            "Clearing edits the middle of the history, so the prompt cache is written once again at the next model call (cache write price, 1.25x). " +
            "After that the cache works normally again. It applies to the main chat only (not to Sub Agents and Workers). " +
            "A lower trigger clears more often (each time costs one cache re-write). Keep it BELOW the context shrink trigger, " +
            "or the shrink will empty the context before old results are cleared."));

        // ── VPN-aware network ──
        root.Children.Add(Divider());
        var vpn = MakeCheck("🔒  VPN-aware network (GlobalProtect)", FeatureFlags.VpnAwareProxyEnabled);
        var vpnInfo = new TextBlock
        {
            FontSize     = 11.5,
            Foreground   = LlmChatWindow.ColText,
            TextWrapping = TextWrapping.Wrap,
            Margin       = new Thickness(26, 2, 0, 2),
            Text         = "Checking ...",
        };
        void RefreshVpnInfo()
        {
            vpnInfo.Text = "Checking ...";
            System.Threading.Tasks.Task.Run(SystemProxy.DescribeRoute).ContinueWith(
                t => Avalonia.Threading.Dispatcher.UIThread.Post(() => vpnInfo.Text = t.Result),
                System.Threading.Tasks.TaskContinuationOptions.OnlyOnRanToCompletion);
        }
        vpn.IsCheckedChanged += (_, _) =>
        {
            FeatureFlags.VpnAwareProxyEnabled = vpn.IsChecked == true;
            Persist("VPN-aware network");
            RefreshVpnInfo();
        };
        root.Children.Add(vpn);
        root.Children.Add(Muted(
            "Passive: the app only looks at the Windows network adapters. When GlobalProtect (or another VPN) is connected, it checks " +
            "whether the Windows proxy can be reached. If YES, everything goes through the proxy as usual. If NO, everything that needs internet " +
            "(Claude / GPT / Gemini calls, Box, Jira, Teams, Outlook, git, cmd, python, dotnet ...) connects directly and the VPN tunnel carries it. " +
            "It follows connect / disconnect of the VPN by itself within a few seconds.\n" +
            "OFF = old behaviour: always the Windows proxy, whatever the VPN does. Without a VPN this switch changes nothing."));
        root.Children.Add(vpnInfo);
        var vpnRecheck = new Button
        {
            Content             = "Check now",
            FontSize            = 11,
            Padding             = new Thickness(10, 4, 10, 4),
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin              = new Thickness(26, 2, 0, 2),
        };
        UiTheme.StyleButton(vpnRecheck, LlmChatWindow.BgAiBubble, LlmChatWindow.ColText);
        vpnRecheck.Click += (_, _) => RefreshVpnInfo();
        root.Children.Add(vpnRecheck);
        root.Children.Add(Warn(
            "Not tested on a live GlobalProtect connection yet. A command that is already running keeps the network setting it started with."));
        RefreshVpnInfo();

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

        // The window got taller (two threshold rows): scroll instead of running off a small screen.
        MaxHeight = 860;
        Content   = new ScrollViewer
        {
            Content                       = root,
            VerticalScrollBarVisibility   = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
        };
    }

    private void Persist(string what)
    {
        string? error = FeatureFlags.Save();
        _status.Foreground = error == null ? LlmChatWindow.ColMuted : new SolidColorBrush(Color.FromRgb(230, 120, 120));
        _status.Text = error == null
            ? $"Saved ({what}). File: {FeatureFlags.FilePath}"
            : $"⚠ The switch is applied for this run, but it could NOT be saved: {error}";
    }

    /// <summary>
    /// "label [ 500,000 ] [Reset]" — a token threshold. The value is applied (and saved) when the user presses Enter or leaves the box.
    /// A bad number is refused with a red message; a number outside min..max is refused too (the old value stays).
    /// </summary>
    private Control ThresholdRow(string label, Func<int> get, Action<int> set, int min, int max, int defaultValue, string persistName)
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing     = 8,
            Margin      = new Thickness(26, 2, 0, 2),
        };

        row.Children.Add(new TextBlock
        {
            Text              = label,
            FontSize          = 12,
            Foreground        = LlmChatWindow.ColText,
            VerticalAlignment = VerticalAlignment.Center,
        });

        var box = new TextBox
        {
            Text              = get().ToString("N0"),
            Width             = 130,
            FontSize          = 12,
            VerticalAlignment = VerticalAlignment.Center,
        };
        UiTheme.StyleTextBox(box, LlmChatWindow.BgAiBubble, LlmChatWindow.ColText);
        ToolTip.SetTip(box, $"Allowed: {min:N0} – {max:N0} tokens. Default: {defaultValue:N0}. Press Enter to apply.");
        row.Children.Add(box);

        var reset = new Button
        {
            Content           = "Reset",
            FontSize          = 11,
            Padding           = new Thickness(10, 4, 10, 4),
            VerticalAlignment = VerticalAlignment.Center,
        };
        UiTheme.StyleButton(reset, LlmChatWindow.BgAiBubble, LlmChatWindow.ColText);
        ToolTip.SetTip(reset, $"Back to the default ({defaultValue:N0})");
        row.Children.Add(reset);

        var info = new TextBlock
        {
            FontSize          = 11,
            Foreground        = LlmChatWindow.ColMuted,
            VerticalAlignment = VerticalAlignment.Center,
            Text              = $"default {defaultValue:N0}",
        };
        row.Children.Add(info);

        void Apply()
        {
            string raw = (box.Text ?? string.Empty)
                .Replace(",", "").Replace("_", "").Replace(" ", "").Replace(".", "").Trim();
            if (!int.TryParse(raw, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out int value))
            {
                info.Foreground = new SolidColorBrush(Color.FromRgb(230, 120, 120));
                info.Text       = "Not a whole number — the old value is kept.";
                box.Text        = get().ToString("N0");
                return;
            }
            if (value < min || value > max)
            {
                info.Foreground = new SolidColorBrush(Color.FromRgb(230, 120, 120));
                info.Text       = $"Must be {min:N0} – {max:N0} — the old value is kept.";
                box.Text        = get().ToString("N0");
                return;
            }

            box.Text = value.ToString("N0");
            if (value == get())
            {
                info.Foreground = LlmChatWindow.ColMuted;
                info.Text       = $"default {defaultValue:N0}";
                return;
            }

            set(value);
            Persist(persistName);
            info.Foreground = LlmChatWindow.ColMuted;
            info.Text       = value == defaultValue ? "default" : $"default {defaultValue:N0}";
        }

        box.KeyDown   += (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) Apply(); };
        box.LostFocus += (_, _) => Apply();
        reset.Click   += (_, _) => { box.Text = defaultValue.ToString("N0"); Apply(); };

        return row;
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
