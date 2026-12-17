using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using GTA.Tools.Impl.Teams;

namespace GTA.App.Teams;

/// <summary>
/// One open chat: header, message list, composer. Loads the newest messages, loads older ones on request,
/// refreshes by timer while it is active, sends / edits messages.
/// </summary>
internal sealed class ChatPane : UserControl
{
    private enum ScrollMode { None, Bottom, Keep, Prepend }

    private const int PageSize = 50;
    private const int RefreshCount = 30;
    private static readonly TimeSpan RunGap = TimeSpan.FromMinutes(5);

    private readonly TeamsHub _hub;
    private readonly Action<SavedRoom> _onRemove;

    // header
    private readonly ContentControl _avatarHost = new() { Width = 40, Height = 40 };
    private readonly TextBlock _title;
    private readonly TextBlock _subtitle;
    private readonly Button _refreshBtn;
    private readonly Button _moreBtn;

    // body
    private readonly Grid _chatGrid;
    private readonly Control _emptyState;
    private readonly ScrollViewer _scroll;
    private readonly Border _content;
    private readonly StackPanel _panel = new();
    private readonly Border _olderHost;
    private readonly Button _olderButton;
    private readonly TextBlock _loadingText;
    private readonly Border _errorBanner;
    private readonly TextBlock _errorText;
    private readonly Button _errorRetry;
    private readonly Button _newPill;

    // composer
    private readonly Border _composerCard;
    private readonly TextBox _input;
    private readonly Button _attachBtn;
    private readonly Button _mdBtn;
    private readonly Button _sendBtn;
    private readonly Border _editBanner;
    private readonly WrapPanel _chips;
    private readonly TextBlock _composerError;
    private readonly TextBlock _sendingText;

    // state
    private readonly DispatcherTimer _timer = new();
    private readonly HashSet<string> _keys = new();
    private readonly Dictionary<string, MessageRow> _rows = new();
    private readonly Dictionary<string, string> _drafts = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _files = new();

    private List<TeamsMessage> _messages = new();
    private TeamsMessage? _lastBuilt;
    private string? _roomId;
    private string _avatarKey = "";
    private int _version;
    private bool _hasMore;
    private bool _active;
    private bool _attached;
    private bool _atBottom = true;
    private bool _showSender = true;
    private bool _refreshing;
    private bool _initialLoading;
    private bool _loadingOlder;
    private bool _sending;
    private bool _mdOn = true;
    private double _bubbleMax = 560;
    private DateTime _stickUntil = DateTime.MinValue;
    private string? _connProblem;
    private Action? _errorRetryAction;

    private TeamsMessage? _editing;
    private string _preEditText = "";

    public ChatPane(TeamsHub hub, Action<SavedRoom> onRemove)
    {
        _hub = hub;
        _onRemove = onRemove;

        // ── Header ────────────────────────────────────────────────────────
        _title = TeamsTheme.Label("", 16, TeamsTheme.Text, FontWeight.SemiBold);
        _subtitle = TeamsTheme.Label("", 12, TeamsTheme.Muted);
        var titleStack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(_title);
        titleStack.Children.Add(_subtitle);

        _refreshBtn = TeamsTheme.IconButton("↻", "Refresh now");
        _refreshBtn.Click += (_, _) => _ = RefreshAsync(true);
        _moreBtn = TeamsTheme.IconButton("⋯", "Room actions");
        _moreBtn.Click += (_, _) =>
        {
            SavedRoom? r = Room;
            if (r == null) return;
            RoomActions.BuildMenu(_hub, r, _onRemove).Open(_moreBtn);
        };

        var headerButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        headerButtons.Children.Add(_refreshBtn);
        headerButtons.Children.Add(_moreBtn);

        var headerGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        _avatarHost.Margin = new Thickness(0, 0, 12, 0);
        Grid.SetColumn(_avatarHost, 0);
        Grid.SetColumn(titleStack, 1);
        Grid.SetColumn(headerButtons, 2);
        headerGrid.Children.Add(_avatarHost);
        headerGrid.Children.Add(titleStack);
        headerGrid.Children.Add(headerButtons);

        var header = new Border
        {
            Background = TeamsTheme.BgWindow,
            BorderBrush = TeamsTheme.Divider,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(20, 12, 14, 12),
            Child = headerGrid,
        };

        // ── Message list ──────────────────────────────────────────────────
        _olderButton = TeamsTheme.SecondaryButton("Load older messages", 12);
        _olderButton.HorizontalAlignment = HorizontalAlignment.Center;
        _olderButton.Click += (_, _) => _ = LoadOlderAsync();
        _olderHost = new Border { Padding = new Thickness(0, 10), Child = _olderButton, IsVisible = false };

        _content = new Border { Padding = new Thickness(0, 8, 0, 12), Child = _panel };
        _scroll = new ScrollViewer
        {
            Content = _content,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        _scroll.ScrollChanged += OnScrollChanged;
        _scroll.SizeChanged += (_, e) => UpdateBubbleMax(e.NewSize.Width);

        _loadingText = TeamsTheme.Label("Loading messages…", 13, TeamsTheme.Muted);
        _loadingText.HorizontalAlignment = HorizontalAlignment.Center;
        _loadingText.VerticalAlignment = VerticalAlignment.Center;
        _loadingText.IsVisible = false;

        _errorText = new TextBlock { FontSize = 12.5, Foreground = TeamsTheme.Text, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        _errorRetry = TeamsTheme.SecondaryButton("Retry", 12);
        _errorRetry.Click += (_, _) => _errorRetryAction?.Invoke();
        Button errorClose = TeamsTheme.IconButton("✕", "Dismiss", 28);
        errorClose.Click += (_, _) => _errorBanner!.IsVisible = false;
        var errorGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
        _errorText.Margin = new Thickness(0, 0, 10, 0);
        _errorRetry.Margin = new Thickness(0, 0, 4, 0);
        Grid.SetColumn(_errorText, 0);
        Grid.SetColumn(_errorRetry, 1);
        Grid.SetColumn(errorClose, 2);
        errorGrid.Children.Add(_errorText);
        errorGrid.Children.Add(_errorRetry);
        errorGrid.Children.Add(errorClose);
        _errorBanner = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(46, 224, 96, 96)),
            BorderBrush = TeamsTheme.Danger,
            BorderThickness = new Thickness(1),
            CornerRadius = TeamsTheme.RadiusSmall,
            Padding = new Thickness(12, 8),
            Margin = new Thickness(16, 10, 16, 0),
            VerticalAlignment = VerticalAlignment.Top,
            IsVisible = false,
            Child = errorGrid,
        };

        _newPill = TeamsTheme.PrimaryButton("↓  New messages", 12);
        _newPill.CornerRadius = TeamsTheme.RadiusPill;
        _newPill.HorizontalAlignment = HorizontalAlignment.Center;
        _newPill.VerticalAlignment = VerticalAlignment.Bottom;
        _newPill.Margin = new Thickness(0, 0, 0, 12);
        _newPill.IsVisible = false;
        _newPill.Click += (_, _) =>
        {
            _newPill.IsVisible = false;
            ScrollToBottomSoon();
        };

        var body = new Grid { Background = TeamsTheme.BgWindow };
        body.Children.Add(_scroll);
        body.Children.Add(_loadingText);
        body.Children.Add(_errorBanner);
        body.Children.Add(_newPill);

        // ── Composer ──────────────────────────────────────────────────────
        _editBanner = BuildEditBanner();
        _chips = new WrapPanel { IsVisible = false };

        _input = TeamsTheme.Input("Message…   (Enter = send, Shift+Enter = new line)", multiline: true);
        _input.MinHeight = 38;
        _input.MaxHeight = 150;
        _input.BorderThickness = new Thickness(0);
        _input.Padding = new Thickness(8, 9);
        UiTheme.StyleTextBox(_input, Brushes.Transparent, TeamsTheme.Text,
            hoverBackground: Brushes.Transparent, focusBackground: Brushes.Transparent,
            borderBrush: Brushes.Transparent, focusBorderBrush: Brushes.Transparent);
        _input.Resources["TextControlBorderThemeThickness"] = new Thickness(0);
        _input.Resources["TextControlBorderThemeThicknessFocused"] = new Thickness(0);
        _input.TextChanged += (_, _) => UpdateSend();
        _input.AddHandler(InputElement.KeyDownEvent, OnInputKeyDown, RoutingStrategies.Tunnel);
        _input.GotFocus += (_, _) => _composerCard!.BorderBrush = TeamsTheme.Accent;
        _input.LostFocus += (_, _) => _composerCard!.BorderBrush = TeamsTheme.Divider;

        _attachBtn = TeamsTheme.IconButton("📎", "Attach files (up to 5)", 38);
        _attachBtn.VerticalAlignment = VerticalAlignment.Bottom;
        _attachBtn.Click += (_, _) => _ = PickFilesAsync();

        _mdBtn = new Button
        {
            Content = "MD",
            FontSize = 11,
            FontWeight = FontWeight.Bold,
            Padding = new Thickness(8, 4),
            CornerRadius = TeamsTheme.RadiusSmall,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 6, 5),
        };
        _mdBtn.Click += (_, _) =>
        {
            _mdOn = !_mdOn;
            UpdateMdVisual();
        };
        UpdateMdVisual();

        _sendBtn = new Button
        {
            Content = "➤",
            Width = 38,
            Height = 38,
            FontSize = 15,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(19),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            IsEnabled = false,
        };
        UiTheme.StyleButton(_sendBtn, TeamsTheme.Accent, Brushes.White, disabledBackground: TeamsTheme.BgActive);
        ToolTip.SetTip(_sendBtn, "Send (Enter)");
        _sendBtn.Click += (_, _) => _ = SendAsync();

        var inputRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto") };
        Grid.SetColumn(_attachBtn, 0);
        Grid.SetColumn(_input, 1);
        Grid.SetColumn(_mdBtn, 2);
        Grid.SetColumn(_sendBtn, 3);
        inputRow.Children.Add(_attachBtn);
        inputRow.Children.Add(_input);
        inputRow.Children.Add(_mdBtn);
        inputRow.Children.Add(_sendBtn);

        _composerError = TeamsTheme.ErrorLine();
        _composerError.Margin = new Thickness(8, 0, 8, 2);
        _sendingText = TeamsTheme.Label("Sending…", 11.5, TeamsTheme.Muted);
        _sendingText.Margin = new Thickness(8, 0, 8, 2);
        _sendingText.IsVisible = false;

        var composerStack = new StackPanel { Spacing = 6 };
        composerStack.Children.Add(_editBanner);
        composerStack.Children.Add(_chips);
        composerStack.Children.Add(inputRow);
        composerStack.Children.Add(_composerError);
        composerStack.Children.Add(_sendingText);

        _composerCard = new Border
        {
            Background = TeamsTheme.BgInput,
            BorderBrush = TeamsTheme.Divider,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(8, 6),
            Child = composerStack,
        };
        var composerHost = new Border { Background = TeamsTheme.BgWindow, Padding = new Thickness(16, 6, 16, 14), Child = _composerCard };

        // ── Whole pane ────────────────────────────────────────────────────
        _chatGrid = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        Grid.SetRow(header, 0);
        Grid.SetRow(body, 1);
        Grid.SetRow(composerHost, 2);
        _chatGrid.Children.Add(header);
        _chatGrid.Children.Add(body);
        _chatGrid.Children.Add(composerHost);
        _chatGrid.IsVisible = false;

        _emptyState = TeamsTheme.EmptyState("💬", "Select a chat",
            "Pick a room on the left, or add one with the ＋ button. You can also click a notification to open its chat.");

        var root = new Grid { Background = TeamsTheme.BgWindow };
        root.Children.Add(_chatGrid);
        root.Children.Add(_emptyState);
        Content = root;

        _timer.Tick += async (_, _) =>
        {
            _timer.Interval = PollInterval();
            await RefreshAsync(false);
        };
        AttachedToVisualTree += (_, _) =>
        {
            _attached = true;
            UpdateTimer();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _attached = false;
            UpdateTimer();
        };
    }

    // ── Public API ───────────────────────────────────────────────────────────

    private SavedRoom? Room => _roomId == null ? null : _hub.Store.FindRoom(_roomId);

    /// <summary>Shows a room (null = empty pane). Showing the room that is already open only moves the focus.</summary>
    public void ShowRoom(SavedRoom? room, string? focusMessageId)
    {
        if (room != null && string.Equals(room.Id, _roomId, StringComparison.OrdinalIgnoreCase))
        {
            RefreshHeader();
            if (!string.IsNullOrEmpty(focusMessageId)) _ = FocusMessageAsync(focusMessageId, _version);
            else Dispatcher.UIThread.Post(() => _input.Focus());
            return;
        }

        SaveDraft();
        _editing = null;
        _editBanner.IsVisible = false;
        _version++;
        _roomId = room?.Id;
        _messages = new List<TeamsMessage>();
        _keys.Clear();
        _rows.Clear();
        _lastBuilt = null;
        _hasMore = false;
        _initialLoading = false;
        _loadingOlder = false;
        _connProblem = null;
        _avatarKey = "";
        _panel.Children.Clear();
        _errorBanner.IsVisible = false;
        _newPill.IsVisible = false;
        _loadingText.IsVisible = false;
        _files.Clear();
        RenderChips();
        ShowComposerError(null);

        if (room == null)
        {
            _chatGrid.IsVisible = false;
            _emptyState.IsVisible = true;
            _input.Text = "";
            UpdateTimer();
            return;
        }

        _chatGrid.IsVisible = true;
        _emptyState.IsVisible = false;
        _showSender = room.Kind != "self"; // like Teams: avatar + name above the message of the other person, also in 1:1 chats
        RefreshHeader();
        _input.Text = _drafts.TryGetValue(room.Id, out string? draft) ? draft : "";
        UpdateSend();
        UpdateTimer();
        Dispatcher.UIThread.Post(() => _input.Focus());
        _ = LoadInitialAsync(_version, focusMessageId);
    }

    /// <summary>The shell shows / hides the Chats tab.</summary>
    public void SetActive(bool active)
    {
        _active = active;
        UpdateTimer();
        if (active && _roomId != null)
        {
            if (_messages.Count > 0) MarkReadIfNeeded(true);
            _ = RefreshAsync(false);
        }
    }

    /// <summary>Updates name, kind and pinned / muted marks after the store changed.</summary>
    public void RefreshHeader()
    {
        SavedRoom? r = Room;
        if (r == null) return;

        _title.Text = r.Name;
        if (_connProblem != null)
        {
            _subtitle.Text = "⚠ Connection problem, retrying…";
            _subtitle.Foreground = TeamsTheme.Warn;
            ToolTip.SetTip(_subtitle, _connProblem);
        }
        else
        {
            _subtitle.Text = RoomVisuals.KindLabel(r.Kind) + (r.Pinned ? "  ·  Pinned" : "") + (r.Muted ? "  ·  Muted" : "");
            _subtitle.Foreground = TeamsTheme.Muted;
            ToolTip.SetTip(_subtitle, null);
        }

        string key = r.Kind + "|" + r.Name;
        if (key != _avatarKey)
        {
            _avatarKey = key;
            _avatarHost.Content = RoomVisuals.Avatar(r.Kind, r.Name, 40);
        }

        bool showSender = r.Kind != "self";
        if (showSender != _showSender)
        {
            _showSender = showSender;
            if (_messages.Count > 0) RebuildAll(ScrollMode.Keep);
        }
    }

    // ── Loading ──────────────────────────────────────────────────────────────

    private async Task EnsureSelfAsync()
    {
        if (_hub.Service.Self != null) return;
        try
        {
            await _hub.Service.GetSelfAsync();
        }
        catch
        {
            // without it, my own messages just show on the left side
        }
    }

    private async Task LoadInitialAsync(int version, string? focusMessageId)
    {
        string? roomId = _roomId;
        if (roomId == null) return;

        _initialLoading = true;
        _loadingText.IsVisible = true;
        _errorBanner.IsVisible = false;
        try
        {
            Task selfTask = EnsureSelfAsync();
            List<TeamsMessage> list = await _hub.Service.GetMessagesAsync(roomId, null, null, PageSize);
            await selfTask;
            if (version != _version) return;

            ReplaceAll(list, list.Count >= PageSize, ScrollMode.Bottom);
            AfterNewData(true);
            if (!string.IsNullOrEmpty(focusMessageId)) await FocusMessageAsync(focusMessageId, version);
        }
        catch (Exception ex)
        {
            if (version != _version) return;
            ShowError("Could not load messages: " + TeamsService.Describe(ex), () => _ = LoadInitialAsync(_version, null));
        }
        finally
        {
            if (version == _version)
            {
                _initialLoading = false;
                _loadingText.IsVisible = false;
            }
        }
    }

    private async Task LoadOlderAsync()
    {
        string? roomId = _roomId;
        if (roomId == null || _loadingOlder || _messages.Count == 0 || !_hasMore) return;

        int version = _version;
        _loadingOlder = true;
        _olderButton.IsEnabled = false;
        _olderButton.Content = "Loading…";
        try
        {
            DateTimeOffset before = _messages[0].TimeUtc.AddMilliseconds(-1);
            List<TeamsMessage> list = await _hub.Service.GetMessagesAsync(roomId, null, before, PageSize);
            if (version != _version) return;

            var fresh = list.Where(m => !_keys.Contains(Key(m))).ToList();
            _hasMore = list.Count >= PageSize && fresh.Count > 0;
            if (fresh.Count > 0)
            {
                foreach (TeamsMessage m in fresh) _keys.Add(Key(m));
                _messages = _messages.Concat(fresh).OrderBy(m => m.TimeUtc).ToList();
                RebuildAll(ScrollMode.Prepend);
            }
            else
            {
                _olderHost.IsVisible = false;
            }
        }
        catch (Exception ex)
        {
            if (version != _version) return;
            ShowError("Could not load older messages: " + TeamsService.Describe(ex), () => _ = LoadOlderAsync());
        }
        finally
        {
            _loadingOlder = false;
            _olderButton.IsEnabled = true;
            _olderButton.Content = "Load older messages";
        }
    }

    private async Task RefreshAsync(bool manual)
    {
        string? roomId = _roomId;
        if (roomId == null || _refreshing || _initialLoading) return;

        int version = _version;
        _refreshing = true;
        if (manual) _refreshBtn.IsEnabled = false;
        try
        {
            List<TeamsMessage> list = await _hub.Service.GetMessagesAsync(roomId, null, null, RefreshCount);
            if (version != _version) return;

            bool hadProblem = _connProblem != null;
            _connProblem = null;
            if (hadProblem) RefreshHeader();
            MergeLatest(list);
        }
        catch (Exception ex)
        {
            if (version != _version) return;
            if (manual)
            {
                ShowError("Could not refresh: " + TeamsService.Describe(ex), () => _ = RefreshAsync(true));
            }
            else
            {
                _connProblem = TeamsService.Describe(ex);
                RefreshHeader();
            }
        }
        finally
        {
            _refreshing = false;
            _refreshBtn.IsEnabled = true;
        }
    }

    private void ReplaceAll(List<TeamsMessage> list, bool hasMore, ScrollMode mode)
    {
        _keys.Clear();
        var unique = new List<TeamsMessage>();
        foreach (TeamsMessage m in list)
            if (_keys.Add(Key(m))) unique.Add(m);
        _messages = unique.OrderBy(m => m.TimeUtc).ToList();
        _hasMore = hasMore;
        _loadingText.IsVisible = false;
        RebuildAll(mode);
    }

    /// <summary>Merges the newest messages into the list: appends new ones, updates edited ones.</summary>
    private void MergeLatest(List<TeamsMessage> list)
    {
        if (list.Count == 0) return;

        if (_messages.Count == 0)
        {
            _errorBanner.IsVisible = false;
            ReplaceAll(list, list.Count >= RefreshCount, ScrollMode.Bottom);
            AfterNewData(true);
            return;
        }

        // More new messages than we asked for: the history in between is unknown, so start again from the newest.
        if (list.Count >= RefreshCount && !list.Any(m => _keys.Contains(Key(m))))
        {
            ReplaceAll(list, true, ScrollMode.Bottom);
            AfterNewData(true);
            return;
        }

        bool changed = false;
        var added = new List<TeamsMessage>();
        foreach (TeamsMessage m in list)
        {
            string k = Key(m);
            if (!_keys.Contains(k))
            {
                added.Add(m);
                continue;
            }

            int idx = _messages.FindIndex(x => Key(x) == k);
            if (idx >= 0 && (_messages[idx].Text != m.Text || _messages[idx].Html != m.Html || _messages[idx].Files.Count != m.Files.Count
                             || RichMessageBuilder.ReactionSignature(_messages[idx]) != RichMessageBuilder.ReactionSignature(m)))
            {
                _messages[idx] = m;
                changed = true;
            }
        }

        if (added.Count == 0 && !changed) return;

        added = added.OrderBy(m => m.TimeUtc).ToList();
        bool stick = _atBottom || (DateTime.UtcNow < _stickUntil && added.Any(IsMine));
        bool olderInserted = added.Count > 0 && added[0].TimeUtc < _messages[^1].TimeUtc;

        foreach (TeamsMessage m in added)
        {
            _messages.Add(m);
            _keys.Add(Key(m));
        }

        if (changed || olderInserted)
        {
            _messages = _messages.OrderBy(m => m.TimeUtc).ToList();
            RebuildAll(stick ? ScrollMode.Bottom : ScrollMode.Keep);
        }
        else
        {
            foreach (TeamsMessage m in added) AppendRow(m);
            if (stick) ScrollToBottomSoon();
        }

        if (!stick && added.Any(m => !IsMine(m))) _newPill.IsVisible = true;
        AfterNewData(added.Count > 0);
    }

    private void AfterNewData(bool newArrived)
    {
        UpdateStoreLast();
        MarkReadIfNeeded(newArrived);
    }

    private void UpdateStoreLast()
    {
        SavedRoom? room = Room;
        if (room == null || _messages.Count == 0) return;

        TeamsMessage m = _messages[^1];
        string preview = Preview(m);
        if (preview.Length > 140) preview = preview[..140];
        if (room.LastMessageUtc != m.TimeUtc || room.LastPreview != preview)
            _hub.Store.UpdateRoomLast(room.Id, m.TimeUtc, preview);
    }

    private void MarkReadIfNeeded(bool newArrived)
    {
        SavedRoom? room = Room;
        if (room == null) return;
        bool visible = _active && (_hub.IsWindowActive || _hub.Window.IsActive);
        if (!visible) return;
        if (newArrived || room.UnreadCount > 0) _hub.Store.MarkRoomRead(room.Id);
    }

    private string Preview(TeamsMessage m)
    {
        string text = (m.Text ?? "").Trim().Replace('\r', ' ').Replace('\n', ' ');
        if (text.Length == 0 && m.Files.Count > 0) text = "📎 " + m.Files[0].Name;
        return (IsMine(m) && Room?.Kind != "self" ? "You: " : "") + text;
    }

    // ── Rendering ────────────────────────────────────────────────────────────

    private static string Key(TeamsMessage m)
        => !string.IsNullOrEmpty(m.Id) ? m.Id : $"{m.TimeUtc.UtcTicks}|{m.SenderId}|{m.Text?.Length ?? 0}";

    private bool IsMine(TeamsMessage m)
    {
        if (Room?.Kind == "self") return true;
        string? me = _hub.Service.Self?.Id;
        if (string.IsNullOrEmpty(me)) return false;
        string sender = m.SenderId.StartsWith("8:orgid:", StringComparison.OrdinalIgnoreCase) ? m.SenderId["8:orgid:".Length..] : m.SenderId;
        return string.Equals(sender, me, StringComparison.OrdinalIgnoreCase);
    }

    private void RebuildAll(ScrollMode mode)
    {
        double oldExtent = _scroll.Extent.Height;
        double oldOffset = _scroll.Offset.Y;

        _panel.Children.Clear();
        _rows.Clear();
        _lastBuilt = null;
        _panel.Children.Add(_olderHost);
        _olderHost.IsVisible = _hasMore;

        foreach (TeamsMessage m in _messages) AppendRow(m);

        switch (mode)
        {
            case ScrollMode.Bottom:
                ScrollToBottomSoon();
                break;
            case ScrollMode.Keep:
                RestoreOffsetSoon(oldOffset, oldExtent, false);
                break;
            case ScrollMode.Prepend:
                RestoreOffsetSoon(oldOffset, oldExtent, true);
                break;
        }
    }

    /// <summary>Adds the row (and a day separator when the day changes) of one message at the end of the list.</summary>
    private void AppendRow(TeamsMessage m)
    {
        TeamsMessage? prev = _lastBuilt;
        DateTime day = m.TimeUtc.ToLocalTime().Date;
        bool newDay = prev == null || prev.TimeUtc.ToLocalTime().Date != day;
        if (newDay) _panel.Children.Add(MessageBubbleBuilder.DaySeparator(day));

        bool sameSender = prev != null
                          && (m.SenderId.Length > 0 ? m.SenderId == prev.SenderId : m.SenderName == prev.SenderName);
        bool run = !newDay && sameSender && (m.TimeUtc - prev!.TimeUtc) < RunGap;

        MessageRow row = MessageBubbleBuilder.Build(m, IsMine(m), !run, _showSender, _bubbleMax, _hub, BeginEdit, _hub.Service.Self?.Id);
        _panel.Children.Add(row.Root);
        _rows[Key(m)] = row;
        _lastBuilt = m;
    }

    private void UpdateBubbleMax(double paneWidth)
    {
        double w = Math.Max(240, (paneWidth - 32 - (_showSender ? 46 : 0)) * 0.85);
        if (Math.Abs(w - _bubbleMax) < 1) return;
        _bubbleMax = w;
        foreach (MessageRow row in _rows.Values) row.SetMaxBubbleWidth(w);
    }

    private void OnScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        double max = Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height);
        _atBottom = _scroll.Offset.Y >= max - 80;
        if (_atBottom && _newPill.IsVisible) _newPill.IsVisible = false;
    }

    private void ScrollToBottomSoon()
    {
        _atBottom = true;
        Dispatcher.UIThread.Post(() => _scroll.ScrollToEnd(), DispatcherPriority.Loaded);
        Dispatcher.UIThread.Post(() => _scroll.ScrollToEnd(), DispatcherPriority.Background);
    }

    /// <summary>Puts the scroll position back after a rebuild. Prepend: keep the same message under the eye.</summary>
    private void RestoreOffsetSoon(double oldOffset, double oldExtent, bool prepend)
    {
        void Apply()
        {
            double target = prepend ? oldOffset + (_scroll.Extent.Height - oldExtent) : oldOffset;
            _scroll.Offset = new Vector(0, Math.Max(0, target));
        }

        Dispatcher.UIThread.Post(Apply, DispatcherPriority.Loaded);
        Dispatcher.UIThread.Post(Apply, DispatcherPriority.Background);
    }

    private async Task FocusMessageAsync(string messageId, int version)
    {
        for (int attempt = 0; attempt <= 3; attempt++)
        {
            if (version != _version) return;
            if (_rows.TryGetValue(messageId, out MessageRow? row))
            {
                MessageRow target = row;
                Dispatcher.UIThread.Post(() => ScrollToRow(target), DispatcherPriority.Loaded);
                Dispatcher.UIThread.Post(() => target.Flash(), DispatcherPriority.Background);
                return;
            }

            if (!_hasMore || attempt == 3) return;
            await LoadOlderAsync();
        }
    }

    private void ScrollToRow(MessageRow row)
    {
        Point? p = row.Root.TranslatePoint(new Point(0, 0), _content);
        if (p == null) return;
        _scroll.Offset = new Vector(0, Math.Max(0, p.Value.Y - _scroll.Viewport.Height / 3));
    }

    private void ShowError(string text, Action? retry)
    {
        _errorText.Text = text;
        _errorRetryAction = retry;
        _errorRetry.IsVisible = retry != null;
        _errorBanner.IsVisible = true;
    }

    // ── Timer ────────────────────────────────────────────────────────────────

    private TimeSpan PollInterval() => TimeSpan.FromSeconds(Math.Max(3, _hub.Store.State.Settings.ChatPollSeconds));

    private void UpdateTimer()
    {
        bool run = _active && _attached && _roomId != null;
        if (run && !_timer.IsEnabled)
        {
            _timer.Interval = PollInterval();
            _timer.Start();
        }
        else if (!run && _timer.IsEnabled)
        {
            _timer.Stop();
        }
    }

    // ── Composer ─────────────────────────────────────────────────────────────

    private Border BuildEditBanner()
    {
        Button cancel = TeamsTheme.IconButton("✕", "Cancel editing (Esc)", 26);
        cancel.Click += (_, _) => CancelEdit();

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        TextBlock label = TeamsTheme.Label("✎  Editing message  ·  Esc to cancel", 12, TeamsTheme.Accent, FontWeight.SemiBold);
        Grid.SetColumn(label, 0);
        Grid.SetColumn(cancel, 1);
        grid.Children.Add(label);
        grid.Children.Add(cancel);

        return new Border
        {
            Background = TeamsTheme.AccentSoft,
            CornerRadius = TeamsTheme.RadiusSmall,
            Padding = new Thickness(10, 3, 4, 3),
            IsVisible = false,
            Child = grid,
        };
    }

    private void UpdateMdVisual()
    {
        if (_mdOn)
            UiTheme.StyleButton(_mdBtn, TeamsTheme.AccentSoft, TeamsTheme.Accent,
                hoverBackground: TeamsTheme.AccentSoft, pressedBackground: TeamsTheme.AccentSoft);
        else
            UiTheme.StyleLinkButton(_mdBtn, TeamsTheme.Muted);
        ToolTip.SetTip(_mdBtn, _mdOn
            ? "Markdown is ON: **bold**, *italic*, `code`, - lists, > quotes. Click to send plain text."
            : "Markdown is OFF: the text is sent exactly as typed. Click to turn Markdown on.");
    }

    private void UpdateSend()
    {
        bool hasContent = !string.IsNullOrWhiteSpace(_input.Text) || (_editing == null && _files.Count > 0);
        _sendBtn.IsEnabled = !_sending && _roomId != null && hasContent;
    }

    private void ShowComposerError(string? text)
    {
        _composerError.Text = text ?? "";
        _composerError.IsVisible = !string.IsNullOrEmpty(text);
    }

    private void SetSending(bool sending)
    {
        _sending = sending;
        _input.IsReadOnly = sending;
        _attachBtn.IsEnabled = !sending && _editing == null;
        _mdBtn.IsEnabled = !sending;
        _sendingText.Text = _editing != null ? "Saving…" : "Sending…";
        _sendingText.IsVisible = sending;
        UpdateSend();
    }

    private void SaveDraft()
    {
        if (_roomId == null) return;
        string text = _editing != null ? _preEditText : (_input.Text ?? "");
        if (text.Length == 0) _drafts.Remove(_roomId);
        else _drafts[_roomId] = text;
    }

    private void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Avalonia.Input.Key.Enter && (e.KeyModifiers & KeyModifiers.Shift) == 0)
        {
            e.Handled = true;
            _ = SendAsync();
        }
        else if (e.Key == Avalonia.Input.Key.Escape && _editing != null)
        {
            e.Handled = true;
            CancelEdit();
        }
    }

    private void BeginEdit(TeamsMessage m)
    {
        if (_sending) return;
        if (_editing == null) _preEditText = _input.Text ?? "";
        _editing = m;
        _editBanner.IsVisible = true;
        _files.Clear();
        RenderChips();
        ShowComposerError(null);
        _attachBtn.IsEnabled = false;
        _input.Text = m.Text.Trim();
        _input.Focus();
        _input.CaretIndex = _input.Text?.Length ?? 0;
        UpdateSend();
    }

    private void CancelEdit()
    {
        if (_editing == null) return;
        _editing = null;
        _editBanner.IsVisible = false;
        _attachBtn.IsEnabled = !_sending;
        _input.Text = _preEditText;
        _preEditText = "";
        ShowComposerError(null);
        UpdateSend();
    }

    private async Task PickFilesAsync()
    {
        if (_sending || _editing != null) return;
        if (_files.Count >= TeamsApi.MaxAttachments)
        {
            ShowComposerError($"At most {TeamsApi.MaxAttachments} files per message.");
            return;
        }

        try
        {
            IReadOnlyList<IStorageFile> picked = await _hub.Window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Attach files",
                AllowMultiple = true,
            });

            foreach (IStorageFile f in picked)
            {
                if (_files.Count >= TeamsApi.MaxAttachments)
                {
                    ShowComposerError($"At most {TeamsApi.MaxAttachments} files per message. The rest was skipped.");
                    break;
                }

                string path = f.Path.LocalPath;
                if (!_files.Contains(path, StringComparer.OrdinalIgnoreCase)) _files.Add(path);
            }
        }
        catch (Exception ex)
        {
            ShowComposerError("Could not pick files: " + TeamsService.Describe(ex));
        }

        RenderChips();
        UpdateSend();
    }

    private void RenderChips()
    {
        _chips.Children.Clear();
        foreach (string path in _files.ToList())
        {
            string p = path;
            Button remove = TeamsTheme.IconButton("✕", "Remove", 22);
            remove.FontSize = 11;
            remove.Click += (_, _) =>
            {
                _files.Remove(p);
                RenderChips();
                UpdateSend();
            };

            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            row.Children.Add(new TextBlock
            {
                Text = "📎  " + System.IO.Path.GetFileName(p),
                FontSize = 12,
                Foreground = TeamsTheme.Text,
                MaxWidth = 240,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            });
            row.Children.Add(remove);

            var chip = new Border
            {
                Background = TeamsTheme.BgCard,
                BorderBrush = TeamsTheme.Divider,
                BorderThickness = new Thickness(1),
                CornerRadius = TeamsTheme.RadiusSmall,
                Padding = new Thickness(10, 3, 4, 3),
                Margin = new Thickness(0, 0, 6, 6),
                Child = row,
            };
            ToolTip.SetTip(chip, p);
            _chips.Children.Add(chip);
        }
        _chips.IsVisible = _chips.Children.Count > 0;
    }

    private async Task SendAsync()
    {
        string? roomId = _roomId;
        if (_sending || roomId == null) return;

        string text = (_input.Text ?? "").Trim();
        TeamsMessage? editing = _editing;
        if (editing == null && text.Length == 0 && _files.Count == 0) return;
        if (editing != null && text.Length == 0)
        {
            ShowComposerError("A message cannot be empty. Press Esc to cancel editing.");
            return;
        }

        TeamsTextFormat format = _mdOn ? TeamsTextFormat.Markdown : TeamsTextFormat.Text;
        List<string> files = _files.ToList();

        ShowComposerError(null);
        SetSending(true);
        try
        {
            if (editing != null)
            {
                await _hub.Service.EditAsync(roomId, editing.Id, text, format);
            }
            else
            {
                await _hub.Service.SendAsync(roomId, text, files, format);
                _stickUntil = DateTime.UtcNow.AddSeconds(20);
            }

            // Success: clear the composer, but only if the user is still in the same room.
            _drafts.Remove(roomId);
            if (string.Equals(_roomId, roomId, StringComparison.OrdinalIgnoreCase))
            {
                if (editing != null)
                {
                    editing.Text = text; // show the new text at once; the next refresh confirms it
                    editing.Html = "";
                    _editing = null;
                    _editBanner.IsVisible = false;
                    _preEditText = "";
                    _input.Text = "";
                    if (_messages.Count > 0) RebuildAll(ScrollMode.Keep);
                }
                else
                {
                    _input.Text = "";
                    _files.Clear();
                    RenderChips();
                }
            }
            SetSending(false);
            if (string.Equals(_roomId, roomId, StringComparison.OrdinalIgnoreCase))
            {
                _input.Focus();
                await RefreshAsync(false);
            }
        }
        catch (Exception ex)
        {
            SetSending(false);
            ShowComposerError("Not sent: " + TeamsService.Describe(ex) + "  (your text is still here)");
        }
    }
}
