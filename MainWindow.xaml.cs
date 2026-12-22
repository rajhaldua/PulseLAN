using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Pulse.Models;
using Pulse.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Pulse;

public sealed partial class MainWindow : Window
{
    private const int CollapsedW = 18, CollapsedH = 40;
    private const int WidgetW = 340, WidgetH = 510;
    private const int AdminW = 688, AdminH = 510;

    private readonly IdentityAndPolicyStore _store = new();
    private readonly NetworkPolicyEngine _policyEngine = new();
    private readonly LocalIdentity _identity;
    private AdminPolicy _policy;
    private readonly LanDiscoveryService _discovery;
    private readonly FileTransferService _transfer;

    private readonly List<PeerDevice> _peers = new();
    private readonly HashSet<string> _selectedPeerIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _queuedFiles = new();
    private readonly List<AuditLogEntry> _auditLog = new();

    private PeerDevice? _directTargetPeer;
    private IncomingOffer? _activeOffer;
    private CancellationTokenSource? _activeTransferCts;
    private AppWindow? _appWindow;
    private OverlappedPresenter? _presenter;
    private SystemTrayService? _trayService;
    private bool _allowRealClose;
    private bool _isCollapsed;
    private bool _isAdminWide;
    private bool _isAlwaysOnTop = true;
    private bool _adminUnlocked;
    private bool _suppressUiEvents;

    private readonly DispatcherTimer _netTimer;

    public MainWindow()
    {
        InitializeComponent();

        _identity = _store.LoadOrCreateIdentity();
        _policy = _store.LoadOrCreatePolicy();
        _auditLog.AddRange(_store.LoadAuditLog());

        _discovery = new LanDiscoveryService(_identity, () => _policy, _policyEngine);
        _transfer = new FileTransferService(_identity, () => _policy, _policyEngine);

        _discovery.PeerDiscovered += OnPeerDiscovered;
        _discovery.PeerExpired += OnPeerExpired;
        _transfer.IncomingOfferReceived += OnIncomingOffer;
        _transfer.TransferCreated += OnTransferUpdated;
        _transfer.TransferUpdated += OnTransferUpdated;
        _transfer.AuditEvent += AddAudit;

        ConfigureWindow();
        UpdateIdentityUI();
        DrawDotGridTexture(AdminW, AdminH);

        _trayService = new SystemTrayService(
            WindowNative.GetWindowHandle(this),
            $"PulseLAN — ID: {_identity.PulseId}",
            onOpen: () => DispatcherQueue.TryEnqueue(() =>
            {
                _appWindow?.Show();
                ResizeAndDockRight(_isAdminWide ? AdminW : WidgetW, _isAdminWide ? AdminH : WidgetH, collapsed: false);
                Activate();
            }),
            onCollapse: () => DispatcherQueue.TryEnqueue(() =>
            {
                _appWindow?.Show();
                ResizeAndDockRight(CollapsedW, CollapsedH, collapsed: true);
            }),
            onHide: () => DispatcherQueue.TryEnqueue(() => _appWindow?.Hide()),
            onQuit: () => DispatcherQueue.TryEnqueue(() =>
            {
                _allowRealClose = true;
                Close();
            }),
            onFilesDropped: paths => DispatcherQueue.TryEnqueue(() =>
            {
                if (_isCollapsed) ResizeAndDockRight(WidgetW, WidgetH, collapsed: false);
                foreach (var path in paths)
                    if (!_queuedFiles.Contains(path)) _queuedFiles.Add(path);
                SendErrorText.Visibility = Visibility.Collapsed;
                RenderQueuedFiles();
                RenderDeviceLists();
                ShowScreen("Send");
                Activate();
            }));

        _transfer.Start();
        _discovery.Start();

        _netTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _netTimer.Tick += (_, _) => RefreshLockStateUI();
        _netTimer.Start();

        RefreshLockStateUI();
        RenderDeviceLists();

        Closed += (_, _) =>
        {
            _netTimer.Stop();
            _activeTransferCts?.Cancel();
            _trayService?.Dispose();
            _discovery.Dispose();
            _transfer.Dispose();
            _store.SaveAuditLog(_auditLog);
        };
    }

    private void ConfigureWindow()
    {
        var hwnd = WindowNative.GetWindowHandle(this);
        _appWindow = AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(hwnd));
        DisableDwmBorderAndRounding(hwnd);
        string icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "PulseLAN.ico");
        if (File.Exists(icoPath)) _appWindow.SetIcon(icoPath);
        if (_appWindow.Presenter is OverlappedPresenter p)
        {
            _presenter = p;
            p.SetBorderAndTitleBar(false, false);
            p.IsResizable = false;
            p.IsMaximizable = false;
            p.IsMinimizable = false;
            p.IsAlwaysOnTop = _isAlwaysOnTop;
        }
        ResizeAndDockRight(WidgetW, WidgetH, collapsed: false);
    }

    private double Scale()
    {
        uint dpi = GetDpiForWindow(WindowNative.GetWindowHandle(this));
        return dpi > 0 ? dpi / 96.0 : 1.0;
    }

    private void DrawDotGridTexture(int width, int height)
    {
        TextureCanvas.Children.Clear();
        // Premium condensed dot-only pattern (no grid lines)
        const int step = 12;
        var dotBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 214, 220, 229));

        for (int x = step / 2; x < width; x += step)
        {
            for (int y = step / 2; y < height; y += step)
            {
                var dot = new Microsoft.UI.Xaml.Shapes.Ellipse
                {
                    Width = 1.6,
                    Height = 1.6,
                    Fill = dotBrush
                };
                Canvas.SetLeft(dot, x - 0.8);
                Canvas.SetTop(dot, y - 0.8);
                TextureCanvas.Children.Add(dot);
            }
        }
    }

    private void ResizeAndDockRight(int dipW, int dipH, bool collapsed)
    {
        if (_appWindow is null) return;
        _isCollapsed = collapsed;
        double s = Scale();
        var work = DisplayArea.GetFromWindowId(_appWindow.Id, DisplayAreaFallback.Primary).WorkArea;

        int w = (int)Math.Round(dipW * s);
        int h = (int)Math.Round(dipH * s);
        int x = work.X + work.Width - w;
        int y = work.Y + (work.Height - h) / 2;

        _appWindow.MoveAndResize(new RectInt32(x, y, w, h));
        RootHost.Background = collapsed ? Brush("AppAccentBrush") : Brush("AppBgBrush");
        ApplyRoundedWindowRegion(w, h, collapsed ? (int)Math.Round(9 * s) : (int)Math.Round(32 * s), flushRight: collapsed);
        CollapsedWidget.Visibility = collapsed ? Visibility.Visible : Visibility.Collapsed;
        ExpandedWidget.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ApplyRoundedWindowRegion(int widthPx, int heightPx, int radiusPx, bool flushRight = false)
    {
        var hwnd = WindowNative.GetWindowHandle(this);
        int rightEdge = flushRight ? widthPx + radiusPx + 1 : widthPx + 1;
        IntPtr rgn = CreateRoundRectRgn(0, 0, rightEdge, heightPx + 1, radiusPx * 2, radiusPx * 2);
        SetWindowRgn(hwnd, rgn, true);
    }

    private static void DisableDwmBorderAndRounding(IntPtr hwnd)
    {
        // Strip ALL Win32 non-client frame styles (WS_CAPTION, WS_THICKFRAME, WS_BORDER, etc.)
        // so window rect == client rect with ZERO white non-client margin on any edge.
        const int GWL_STYLE = -16;
        const long WS_POPUP = 0x80000000L;
        const long WS_VISIBLE = 0x10000000L;
        const long WS_CLIPCHILDREN = 0x02000000L;
        const long WS_CLIPSIBLINGS = 0x04000000L;
        const uint SWP_NOSIZE = 0x0001;
        const uint SWP_NOMOVE = 0x0002;
        const uint SWP_NOZORDER = 0x0004;
        const uint SWP_FRAMECHANGED = 0x0020;

        long style = GetWindowLongPtr(hwnd, GWL_STYLE).ToInt64();
        style &= ~(0x00CF0000L); // remove WS_OVERLAPPEDWINDOW (caption, border, thickframe, sysmenu, min, max)
        style |= WS_POPUP | WS_VISIBLE | WS_CLIPCHILDREN | WS_CLIPSIBLINGS;
        SetWindowLongPtr(hwnd, GWL_STYLE, new IntPtr(style));
        SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_FRAMECHANGED);

        const int DWMWA_NCRENDERING_POLICY = 2;
        const int DWMNCRP_DISABLED = 1;
        const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        const int DWMWCP_DONOTROUND = 1;
        const int DWMWA_BORDER_COLOR = 34;
        const uint DWMWA_COLOR_NONE = 0xFFFFFFFE;

        int ncrp = DWMNCRP_DISABLED;
        DwmSetWindowAttribute(hwnd, DWMWA_NCRENDERING_POLICY, ref ncrp, sizeof(int));

        int cornerPref = DWMWCP_DONOTROUND;
        DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPref, sizeof(int));

        uint noColor = DWMWA_COLOR_NONE;
        DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref noColor, sizeof(uint));
    }

    private void ShowScreen(string screen)
    {
        HomeScreen.Visibility = screen == "Home" ? Visibility.Visible : Visibility.Collapsed;
        SendFilesScreen.Visibility = screen == "Send" ? Visibility.Visible : Visibility.Collapsed;
        ReceiveFilesScreen.Visibility = screen == "Receive" ? Visibility.Visible : Visibility.Collapsed;
        ProgressScreen.Visibility = screen == "Progress" ? Visibility.Visible : Visibility.Collapsed;
        CompleteScreen.Visibility = screen == "Complete" ? Visibility.Visible : Visibility.Collapsed;
        ConnectByIdScreen.Visibility = screen == "Connect" ? Visibility.Visible : Visibility.Collapsed;
        LanDevicesScreen.Visibility = screen == "Devices" ? Visibility.Visible : Visibility.Collapsed;
        BlockedScreen.Visibility = screen == "Blocked" ? Visibility.Visible : Visibility.Collapsed;
        AdminPasswordScreen.Visibility = screen == "AdminAuth" ? Visibility.Visible : Visibility.Collapsed;
        AdminPanelScreen.Visibility = screen == "AdminPanel" ? Visibility.Visible : Visibility.Collapsed;

        bool needWide = screen == "AdminPanel";
        if (needWide != _isAdminWide)
        {
            _isAdminWide = needWide;
            ResizeAndDockRight(needWide ? AdminW : WidgetW, needWide ? AdminH : WidgetH, collapsed: false);
        }
    }

    private void UpdateIdentityUI()
    {
        HomeIdText.Text = _identity.PulseId;
        ReceiveIdBigText.Text = _identity.PulseId;
        AdminCurrentIdText.Text = $"Current ID: {_identity.PulseId}";
        _suppressUiEvents = true;
        GenAutoAcceptToggle.IsOn = _identity.AutoAcceptTrusted;
        GenAlwaysOnTopToggle.IsOn = _isAlwaysOnTop;
        _suppressUiEvents = false;
    }

    private void RefreshLockStateUI()
    {
        var snap = _policyEngine.GetCurrentSnapshot(_policy);
        bool blocked = snap.IsBlocked || (_policy.DisableSending && _policy.DisableReceiving);

        CollapsedStatusDot.Fill = blocked ? Brush("AppRedBrush") : Brush("AppGreenBrush");
        HomeStatusDot.Fill = blocked ? Brush("AppRedBrush") : Brush("AppGreenBrush");
        HomeStatusText.Text = blocked ? "Blocked by Admin" : $"On LAN ({_peers.Count} devices)";
        BlockedReasonText.Text = !string.IsNullOrWhiteSpace(snap.BlockReason)
            ? snap.BlockReason
            : "File send and receive are blocked by your IT administrator on this network.";
    }

    // -------------------------------------------------------------------------
    // Navigation & Chrome
    // -------------------------------------------------------------------------

    private void Collapse_Click(object sender, RoutedEventArgs e) => ResizeAndDockRight(CollapsedW, CollapsedH, collapsed: true);
    private void Expand_Click(object sender, RoutedEventArgs e) => ResizeAndDockRight(_isAdminWide ? AdminW : WidgetW, _isAdminWide ? AdminH : WidgetH, collapsed: false);
    private void Close_Click(object sender, RoutedEventArgs e)
    {
        // Hide to system tray instead of killing background LAN listener
        if (!_allowRealClose && _trayService is not null)
        {
            _appWindow?.Hide();
            return;
        }
        Close();
    }

    private void CollapsedWidget_PointerEntered(object sender, PointerRoutedEventArgs e) => CollapsedWidget.Background = Brush("AppAccentHoverBrush");
    private void CollapsedWidget_PointerExited(object sender, PointerRoutedEventArgs e) => CollapsedWidget.Background = Brush("AppAccentBrush");
    private void CollapsedWidget_PointerPressed(object sender, PointerRoutedEventArgs e) => Expand_Click(sender, e);

    private void GoHome_Click(object sender, RoutedEventArgs e)
    {
        RefreshLockStateUI();
        ShowScreen("Home");
    }

    private void OpenSendFiles_Click(object sender, RoutedEventArgs e)
    {
        var snap = _policyEngine.GetCurrentSnapshot(_policy);
        if (snap.IsBlocked || _policy.DisableSending) { RefreshLockStateUI(); ShowScreen("Blocked"); return; }
        RenderDeviceLists();
        ShowScreen("Send");
    }

    private void OpenReceiveFiles_Click(object sender, RoutedEventArgs e)
    {
        var snap = _policyEngine.GetCurrentSnapshot(_policy);
        if (snap.IsBlocked || _policy.DisableReceiving) { RefreshLockStateUI(); ShowScreen("Blocked"); return; }
        ShowScreen("Receive");
    }

    private void OpenConnectById_Click(object sender, RoutedEventArgs e)
    {
        ConnectOnlyErrorText.Visibility = Visibility.Collapsed;
        ShowScreen("Connect");
    }

    private void OpenLanDevices_Click(object sender, RoutedEventArgs e)
    {
        RenderDeviceLists();
        ShowScreen("Devices");
    }

    private async void CopyId_Click(object sender, RoutedEventArgs e)
    {
        var dp = new DataPackage();
        dp.SetText(_identity.PulseId);
        Clipboard.SetContent(dp);
        HomeCopyIcon.Glyph = "\uE73E";
        HomeCopyBtnText.Text = "Copied";
        await Task.Delay(1100);
        HomeCopyIcon.Glyph = "\uE8C8";
        HomeCopyBtnText.Text = "Copy";
    }

    private void CopyPeerId(string peerId)
    {
        var dp = new DataPackage();
        dp.SetText(peerId);
        Clipboard.SetContent(dp);
    }

    // -------------------------------------------------------------------------
    // Discovery & Device Lists
    // -------------------------------------------------------------------------

    private void OnPeerDiscovered(PeerDevice peer)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            var ex = _peers.FirstOrDefault(p => string.Equals(p.PulseId, peer.PulseId, StringComparison.OrdinalIgnoreCase));
            if (ex is not null)
            {
                ex.Hostname = peer.Hostname;
                ex.IpAddress = peer.IpAddress;
                ex.TcpPort = peer.TcpPort;
                ex.IsLockedByAdmin = peer.IsLockedByAdmin;
                ex.LastSeenUtc = DateTime.UtcNow;
            }
            else
            {
                _peers.Add(peer);
            }
            RefreshLockStateUI();
            if (SendFilesScreen.Visibility == Visibility.Visible || LanDevicesScreen.Visibility == Visibility.Visible)
                RenderDeviceLists();
        });
    }

    private void OnPeerExpired(string id)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            _peers.RemoveAll(p => string.Equals(p.PulseId, id, StringComparison.OrdinalIgnoreCase));
            _selectedPeerIds.Remove(id);
            RefreshLockStateUI();
            RenderDeviceLists();
        });
    }

    private async void RescanLan_Click(object sender, RoutedEventArgs e)
    {
        await _discovery.BroadcastOnceAsync();
        RenderDeviceLists();
    }

    private void RenderDeviceLists()
    {
        LanDevicesCountLabel.Text = $"Devices on this network ({_peers.Count})";
        SendLanListPanel.Children.Clear();
        LanDevicesListPanel.Children.Clear();

        if (_peers.Count == 0)
        {
            var empty = new TextBlock
            {
                Text = "No other PCs detected on this LAN yet.\nOpen PulseLAN on another PC or use \"By Unique ID\".",
                FontSize = 11.5,
                Foreground = Brush("AppMutedBrush"),
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(0, 12, 0, 12),
                TextWrapping = TextWrapping.Wrap
            };
            SendLanListPanel.Children.Add(empty);
            LanDevicesListPanel.Children.Add(new TextBlock { Text = empty.Text, FontSize = 12, Foreground = Brush("AppMutedBrush"), TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 20, 0, 0), TextWrapping = TextWrapping.Wrap });
            return;
        }

        foreach (var peer in _peers)
        {
            // Multi-select checkbox row in Send Files
            var row = new Border
            {
                Background = Brush("AppSurfaceBrush"),
                BorderBrush = Brush("AppBorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(10, 7, 10, 7)
            };
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var cb = new CheckBox
            {
                IsChecked = _selectedPeerIds.Contains(peer.PulseId),
                MinWidth = 24,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            var cap = peer.PulseId;
            cb.Click += (_, _) =>
            {
                if (cb.IsChecked == true) _selectedPeerIds.Add(cap);
                else _selectedPeerIds.Remove(cap);
            };
            Grid.SetColumn(cb, 0);
            g.Children.Add(cb);

            var mon = new FontIcon { Glyph = "\uE7F4", FontSize = 15, Foreground = Brush("AppTextBrush"), Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(mon, 1);
            g.Children.Add(mon);

            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(new TextBlock { Text = peer.Hostname, FontSize = 12.5, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = Brush("AppTextBrush") });
            info.Children.Add(new TextBlock { Text = $"ID: {peer.PulseId}", FontFamily = (FontFamily)Application.Current.Resources["AppMonoFont"], FontSize = 10.5, Foreground = Brush("AppMutedBrush") });
            Grid.SetColumn(info, 2);
            g.Children.Add(info);

            var copyBtn = new Button { Style = (Style)Application.Current.Resources["GhostIconBtnStyle"], MinWidth = 24, MinHeight = 24, Padding = new Thickness(4), Margin = new Thickness(0, 0, 4, 0), Content = new FontIcon { Glyph = "\uE8C8", FontSize = 11 } };
            copyBtn.Click += (_, _) => CopyPeerId(cap);
            ToolTipService.SetToolTip(copyBtn, $"Copy ID {cap}");
            Grid.SetColumn(copyBtn, 3);
            g.Children.Add(copyBtn);

            var dot = new Microsoft.UI.Xaml.Shapes.Ellipse { Width = 8, Height = 8, Fill = peer.IsLockedByAdmin ? Brush("AppRedBrush") : Brush("AppGreenBrush"), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(dot, 4);
            g.Children.Add(dot);

            row.Child = g;
            SendLanListPanel.Children.Add(row);

            // Clickable row in LAN Devices screen
            var devBtn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Background = Brush("AppSurfaceBrush"),
                BorderBrush = Brush("AppBorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(12, 10, 12, 10)
            };
            var dg = new Grid();
            dg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            dg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            dg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            dg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            dg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            dg.Children.Add(new FontIcon { Glyph = "\uE7F4", FontSize = 15, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center });
            var dName = new TextBlock { Text = peer.Hostname, FontSize = 12.5, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(dName, 1); dg.Children.Add(dName);
            var dId = new TextBlock { Text = peer.PulseId, FontFamily = (FontFamily)Application.Current.Resources["AppMonoFont"], FontSize = 11, Foreground = Brush("AppMutedBrush"), Margin = new Thickness(8, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(dId, 2); dg.Children.Add(dId);
            var dCopy = new Button { Style = (Style)Application.Current.Resources["GhostIconBtnStyle"], MinWidth = 24, MinHeight = 24, Padding = new Thickness(3), Margin = new Thickness(0, 0, 4, 0), Content = new FontIcon { Glyph = "\uE8C8", FontSize = 11 } };
            var capId = peer.PulseId;
            dCopy.Click += (_, _) => CopyPeerId(capId);
            ToolTipService.SetToolTip(dCopy, $"Copy ID {capId}");
            Grid.SetColumn(dCopy, 3); dg.Children.Add(dCopy);
            var dDot = new Microsoft.UI.Xaml.Shapes.Ellipse { Width = 7, Height = 7, Fill = peer.IsLockedByAdmin ? Brush("AppRedBrush") : Brush("AppGreenBrush"), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(dDot, 4); dg.Children.Add(dDot);

            devBtn.Content = dg;
            var capPeer = peer;
            devBtn.Click += (_, _) =>
            {
                _selectedPeerIds.Clear();
                _selectedPeerIds.Add(capPeer.PulseId);
                OpenSendFiles_Click(this, new RoutedEventArgs());
            };
            LanDevicesListPanel.Children.Add(devBtn);
        }
    }

    // -------------------------------------------------------------------------
    // Send Mode Toggle & Connect by ID
    // -------------------------------------------------------------------------

    private void SendModeLan_Click(object sender, RoutedEventArgs e)
    {
        SendLanListPanel.Visibility = Visibility.Visible;
        SendByIdPanel.Visibility = Visibility.Collapsed;
        SendModeLanBtn.Background = Brush("AppAccentBrush");
        SendModeLanText.Foreground = new SolidColorBrush(Colors.White);
        SendModeIdBtn.Background = new SolidColorBrush(Colors.Transparent);
        SendModeIdText.Foreground = Brush("AppMutedBrush");
    }

    private void SendModeId_Click(object sender, RoutedEventArgs e)
    {
        SendLanListPanel.Visibility = Visibility.Collapsed;
        SendByIdPanel.Visibility = Visibility.Visible;
        SendModeIdBtn.Background = Brush("AppAccentBrush");
        SendModeIdText.Foreground = new SolidColorBrush(Colors.White);
        SendModeLanBtn.Background = new SolidColorBrush(Colors.Transparent);
        SendModeLanText.Foreground = Brush("AppMutedBrush");
    }

    private void ConnectOnlyIdInput_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter) ConnectOnly_Click(sender, e);
    }

    private void ConnectOnly_Click(object sender, RoutedEventArgs e)
    {
        var input = ConnectOnlyIdInput.Text.Trim();
        var peer = ResolvePeer(input);
        if (peer is null)
        {
            ConnectOnlyErrorText.Text = $"No PC found for \"{input}\". Enter a LAN ID or IP:Port.";
            ConnectOnlyErrorText.Visibility = Visibility.Visible;
            return;
        }
        _directTargetPeer = peer;
        _selectedPeerIds.Clear();
        _selectedPeerIds.Add(peer.PulseId);
        SendDirectIdInput.Text = input;
        ConnectOnlyErrorText.Visibility = Visibility.Collapsed;
        OpenSendFiles_Click(sender, e);
    }

    private PeerDevice? ResolvePeer(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        if (string.Equals(input, _identity.PulseId, StringComparison.OrdinalIgnoreCase))
        {
            return new PeerDevice { PulseId = _identity.PulseId, Hostname = $"{_identity.DisplayName} (This PC)", IpAddress = "127.0.0.1", TcpPort = _transfer.ListeningPort };
        }
        var found = _peers.FirstOrDefault(p => string.Equals(p.PulseId, input, StringComparison.OrdinalIgnoreCase));
        if (found is not null) return found;

        string ipStr = input;
        int port = 47822;
        if (input.Contains(':'))
        {
            var parts = input.Split(':');
            ipStr = parts[0].Trim();
            if (parts.Length == 2 && int.TryParse(parts[1].Trim(), out int p)) port = p;
        }
        if (IPAddress.TryParse(ipStr, out var ip))
            return new PeerDevice { PulseId = $"IP-{ip}", Hostname = ip.ToString(), IpAddress = ip.ToString(), TcpPort = port };

        return null;
    }

    // -------------------------------------------------------------------------
    // Drag & Drop, Select Files & Send
    // -------------------------------------------------------------------------

    private void Widget_DragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "Drop files to send";
            e.DragUIOverride.IsCaptionVisible = true;
            e.DragUIOverride.IsGlyphVisible = true;
            e.Handled = true;

            if (_isCollapsed) ResizeAndDockRight(WidgetW, WidgetH, collapsed: false);
            HomeDropRect.Fill = Brush("AppAccentSoftBrush");
            HomeDropRect.Stroke = Brush("AppAccentBrush");
            SendDropRect.Fill = Brush("AppAccentSoftBrush");
            SendDropRect.Stroke = Brush("AppAccentBrush");
        }
    }

    private void Widget_DragLeave(object sender, DragEventArgs e)
    {
        ResetDropZoneHighlight();
    }

    private void ResetDropZoneHighlight()
    {
        HomeDropRect.Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 252, 252, 253));
        HomeDropRect.Stroke = Brush("AppDashedBrush");
        SendDropRect.Fill = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 250, 251, 252));
        SendDropRect.Stroke = Brush("AppDashedBrush");
    }

    private async void Widget_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        var deferral = e.GetDeferral();
        try
        {
            ResetDropZoneHighlight();
            if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;

            var items = await e.DataView.GetStorageItemsAsync();
            int added = 0;
            foreach (var item in items)
            {
                if (item is StorageFile f && !_queuedFiles.Contains(f.Path))
                {
                    _queuedFiles.Add(f.Path);
                    added++;
                }
            }

            if (added > 0 || _queuedFiles.Count > 0)
            {
                SendErrorText.Visibility = Visibility.Collapsed;
                RenderQueuedFiles();
                RenderDeviceLists();
                ShowScreen("Send");
            }
        }
        catch (Exception ex)
        {
            AddAudit("ERROR", $"Drop failed: {ex.Message}", true);
        }
        finally
        {
            deferral.Complete();
        }
    }

    private async void HomeOrbPickFiles_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker();
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        picker.FileTypeFilter.Add("*");
        var files = await picker.PickMultipleFilesAsync();
        if (files is null || files.Count == 0)
        {
            OpenSendFiles_Click(sender, e);
            return;
        }
        foreach (var f in files)
            if (!_queuedFiles.Contains(f.Path)) _queuedFiles.Add(f.Path);
        RenderQueuedFiles();
        RenderDeviceLists();
        ShowScreen("Send");
    }

    private async void SelectFiles_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker();
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        picker.FileTypeFilter.Add("*");
        var files = await picker.PickMultipleFilesAsync();
        if (files is null || files.Count == 0) return;
        foreach (var f in files)
            if (!_queuedFiles.Contains(f.Path)) _queuedFiles.Add(f.Path);
        RenderQueuedFiles();
    }

    private void RenderQueuedFiles()
    {
        SendQueuedFilesPanel.Children.Clear();
        SendQueuedFilesPanel.Visibility = _queuedFiles.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var path in _queuedFiles.ToList())
        {
            var fi = new FileInfo(path);
            var chip = new Border { Background = Brush("AppSurfaceBrush"), BorderBrush = Brush("AppBorderBrush"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(8, 4, 4, 4) };
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.Children.Add(new TextBlock { Text = $"{fi.Name} · {(fi.Exists ? TransferItem.FormatBytes(fi.Length) : "")}", FontFamily = (FontFamily)Application.Current.Resources["AppMonoFont"], FontSize = 10.5, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
            var rm = new Button { Style = (Style)Application.Current.Resources["GhostIconBtnStyle"], MinWidth = 20, MinHeight = 20, Padding = new Thickness(2), Content = new FontIcon { Glyph = "\uE711", FontSize = 9 } };
            var cap = path;
            rm.Click += (_, _) => { _queuedFiles.Remove(cap); RenderQueuedFiles(); };
            Grid.SetColumn(rm, 1); g.Children.Add(rm);
            chip.Child = g;
            SendQueuedFilesPanel.Children.Add(chip);
        }
    }

    private async void SendNow_Click(object sender, RoutedEventArgs e)
    {
        if (_queuedFiles.Count == 0)
        {
            SendErrorText.Text = "Please drop or select at least one file.";
            SendErrorText.Visibility = Visibility.Visible;
            return;
        }

        List<PeerDevice> targets = new();
        if (SendByIdPanel.Visibility == Visibility.Visible)
        {
            var p = ResolvePeer(SendDirectIdInput.Text.Trim());
            if (p is not null) targets.Add(p);
        }
        else
        {
            foreach (var id in _selectedPeerIds)
            {
                var p = _peers.FirstOrDefault(x => string.Equals(x.PulseId, id, StringComparison.OrdinalIgnoreCase));
                if (p is not null) targets.Add(p);
                else if (_directTargetPeer is not null && string.Equals(_directTargetPeer.PulseId, id, StringComparison.OrdinalIgnoreCase)) targets.Add(_directTargetPeer);
            }
        }

        if (targets.Count == 0)
        {
            SendErrorText.Text = "Select at least one LAN device or enter a valid ID.";
            SendErrorText.Visibility = Visibility.Visible;
            return;
        }

        SendErrorText.Visibility = Visibility.Collapsed;
        var files = _queuedFiles.ToList();
        _queuedFiles.Clear();
        RenderQueuedFiles();

        _activeTransferCts = new CancellationTokenSource();
        var ct = _activeTransferCts.Token;

        var firstFi = new FileInfo(files[0]);
        ProgressFileNameText.Text = firstFi.Name;
        ProgressFileSizeText.Text = firstFi.Exists ? TransferItem.FormatBytes(firstFi.Length) : "";
        ProgressExtBadge.Text = (firstFi.Extension.TrimStart('.').ToUpperInvariant() is { Length: > 0 } ext) ? ext[..Math.Min(4, ext.Length)] : "FILE";
        TransferProgressBar.Value = 0;
        ProgressStatusText.Text = "Connecting...";
        ProgressMetaText.Text = "Preparing transfer";
        ShowScreen("Progress");

        TransferItem? last = null;
        foreach (var target in targets)
        {
            foreach (var f in files)
            {
                if (ct.IsCancellationRequested) break;
                last = await _transfer.SendFileAsync(f, target.IpAddress, target.TcpPort, target.PulseId, target.Hostname, ct);
            }
        }

        if (last is { Status: TransferStatus.Completed })
        {
            CompleteFileNameText.Text = last.FileName;
            CompleteFileSizeText.Text = last.FileSizeLabel;
            ShowScreen("Complete");
        }
        else if (last is { Status: TransferStatus.Blocked })
        {
            BlockedReasonText.Text = last.StatusMessage;
            ShowScreen("Blocked");
        }
        else if (last is { Status: TransferStatus.Cancelled })
        {
            ShowScreen("Home");
        }
        else if (last is not null)
        {
            SendErrorText.Text = last.StatusMessage;
            SendErrorText.Visibility = Visibility.Visible;
            ShowScreen("Send");
        }
    }

    private void CancelTransfer_Click(object sender, RoutedEventArgs e)
    {
        _activeTransferCts?.Cancel();
        ShowScreen("Home");
    }

    private void ViewInFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_identity.DownloadDirectory);
            Process.Start(new ProcessStartInfo("explorer.exe", _identity.DownloadDirectory) { UseShellExecute = true });
        }
        catch { }
    }

    // -------------------------------------------------------------------------
    // Incoming Files & Transfer Progress Callback
    // -------------------------------------------------------------------------

    private void OnIncomingOffer(IncomingOffer offer)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isCollapsed) ResizeAndDockRight(WidgetW, WidgetH, collapsed: false);
            _activeOffer = offer;
            OfferFileNameText.Text = $"{offer.Header.FileName} ({TransferItem.FormatBytes(offer.Header.FileSize)})";
            OfferFromText.Text = $"From {offer.Header.SenderName} · ID: {offer.Header.SenderPulseId}";
            IncomingOfferCard.Visibility = Visibility.Visible;
            ShowScreen("Receive");
        });
    }

    private void AcceptOffer_Click(object sender, RoutedEventArgs e)
    {
        _activeOffer?.Decision.TrySetResult(true);
        _activeOffer = null;
        IncomingOfferCard.Visibility = Visibility.Collapsed;
        ShowScreen("Progress");
    }

    private void DeclineOffer_Click(object sender, RoutedEventArgs e)
    {
        _activeOffer?.Decision.TrySetResult(false);
        _activeOffer = null;
        IncomingOfferCard.Visibility = Visibility.Collapsed;
    }

    private void OnTransferUpdated(TransferItem item)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            ProgressFileNameText.Text = item.FileName;
            ProgressFileSizeText.Text = item.FileSizeLabel;
            TransferProgressBar.Value = item.ProgressPercent;
            ProgressStatusText.Text = item.Status == TransferStatus.Transferring
                ? $"{(item.Direction == TransferDirection.Send ? "Sending" : "Receiving")}... {item.ProgressPercent:0}%"
                : item.StatusMessage;
            ProgressMetaText.Text = $"{item.StatusMessage}" + (item.Status == TransferStatus.Transferring ? $" · {item.SpeedLabel}" : "");

            if (item.Direction == TransferDirection.Receive && item.Status == TransferStatus.Completed)
            {
                CompleteFileNameText.Text = item.FileName;
                CompleteFileSizeText.Text = item.FileSizeLabel;
                ShowScreen("Complete");
            }
        });
    }

    // -------------------------------------------------------------------------
    // MANDATORY PASSWORD-PROTECTED ADMIN SETTINGS
    // -------------------------------------------------------------------------

    private void OpenAdmin_Click(object sender, RoutedEventArgs e)
    {
        if (_adminUnlocked && _policy.HasAdminPin)
        {
            LoadAdminPanelState();
            ShowScreen("AdminPanel");
            return;
        }

        AdminGatePasswordBox.Password = string.Empty;
        AdminGateConfirmBox.Password = string.Empty;
        AdminGateErrorText.Visibility = Visibility.Collapsed;

        if (!_policy.HasAdminPin)
        {
            AdminGateTitle.Text = "Set Admin Password";
            AdminGateSubtitle.Text = "Create a password to protect your company network policy and IT controls.";
            AdminGateConfirmBox.Visibility = Visibility.Visible;
            AdminGateSubmitBtn.Content = "Set Password & Open Admin";
        }
        else
        {
            AdminGateTitle.Text = "Admin Password Required";
            AdminGateSubtitle.Text = "Enter your IT administrator password to access network policy controls.";
            AdminGateConfirmBox.Visibility = Visibility.Collapsed;
            AdminGateSubmitBtn.Content = "Unlock Admin Panel";
        }

        ShowScreen("AdminAuth");
    }

    private void AdminGatePasswordBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter) AdminGateSubmit_Click(sender, e);
    }

    private void AdminGateSubmit_Click(object sender, RoutedEventArgs e)
    {
        string pass = AdminGatePasswordBox.Password;
        if (!_policy.HasAdminPin)
        {
            if (pass.Length < 4)
            {
                ShowGateError("Password must be at least 4 characters.");
                return;
            }
            if (pass != AdminGateConfirmBox.Password)
            {
                ShowGateError("Passwords do not match.");
                return;
            }
            IdentityAndPolicyStore.SetAdminPin(_policy, pass);
            _store.SavePolicy(_policy);
            _adminUnlocked = true;
            AddAudit("ADMIN", "Admin password configured.", false);
            LoadAdminPanelState();
            ShowScreen("AdminPanel");
        }
        else
        {
            if (IdentityAndPolicyStore.VerifyAdminPin(_policy, pass))
            {
                _adminUnlocked = true;
                AddAudit("ADMIN", "Admin panel unlocked.", false);
                LoadAdminPanelState();
                ShowScreen("AdminPanel");
            }
            else
            {
                ShowGateError("Incorrect admin password.");
                AddAudit("BLOCKED", "Failed Admin password attempt.", true);
            }
        }
    }

    private void ShowGateError(string msg)
    {
        AdminGateErrorText.Text = msg;
        AdminGateErrorText.Visibility = Visibility.Visible;
    }

    private void LockAndExitAdmin_Click(object sender, RoutedEventArgs e)
    {
        _adminUnlocked = false;
        RefreshLockStateUI();
        ShowScreen("Home");
    }

    private void SwitchAdminSub(string page)
    {
        AdminNetPolicyPage.Visibility = page == "Net" ? Visibility.Visible : Visibility.Collapsed;
        AdminPermPage.Visibility = page == "Perm" ? Visibility.Visible : Visibility.Collapsed;
        AdminDevPage.Visibility = page == "Dev" ? Visibility.Visible : Visibility.Collapsed;
        AdminIdPage.Visibility = page == "Id" ? Visibility.Visible : Visibility.Collapsed;
        AdminLogsPage.Visibility = page == "Logs" ? Visibility.Visible : Visibility.Collapsed;
        AdminGenPage.Visibility = page == "Gen" ? Visibility.Visible : Visibility.Collapsed;

        var activeBg = Brush("AppAccentSoftBrush");
        var idleBg = new SolidColorBrush(Colors.Transparent);
        NavNetPolicyBtn.Background = page == "Net" ? activeBg : idleBg;
        NavPermBtn.Background = page == "Perm" ? activeBg : idleBg;
        NavDevBtn.Background = page == "Dev" ? activeBg : idleBg;
        NavIdBtn.Background = page == "Id" ? activeBg : idleBg;
        NavLogsBtn.Background = page == "Logs" ? activeBg : idleBg;
        NavGenBtn.Background = page == "Gen" ? activeBg : idleBg;

        if (page == "Logs") RenderAdminLogs();
        if (page == "Dev") RenderDeviceControlList();
    }

    private void NavNetPolicy_Click(object sender, RoutedEventArgs e) => SwitchAdminSub("Net");
    private void NavPerm_Click(object sender, RoutedEventArgs e) => SwitchAdminSub("Perm");
    private void NavDev_Click(object sender, RoutedEventArgs e) => SwitchAdminSub("Dev");
    private void NavId_Click(object sender, RoutedEventArgs e) => SwitchAdminSub("Id");
    private void NavLogs_Click(object sender, RoutedEventArgs e) => SwitchAdminSub("Logs");
    private void NavGen_Click(object sender, RoutedEventArgs e) => SwitchAdminSub("Gen");

    private void LoadAdminPanelState()
    {
        _suppressUiEvents = true;
        AdminGlobalLockToggle.IsOn = _policy.GlobalLockEnabled;
        PermSendCheck.IsChecked = !_policy.DisableSending;
        PermRecvCheck.IsChecked = !_policy.DisableReceiving;
        PermDiscCheck.IsChecked = !_policy.DisableDiscoveryBroadcast;
        PermMaxSizeInput.Text = _policy.MaxFileSizeMb.ToString();
        PermBlockedExtInput.Text = string.Join(", ", _policy.BlockedExtensions);
        _suppressUiEvents = false;

        RenderAdminRules();
        RenderDeviceControlList();
        RenderAdminLogs();
    }

    private void AdminGlobalLock_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _policy.GlobalLockEnabled = AdminGlobalLockToggle.IsOn;
        _store.SavePolicy(_policy);
        AddAudit("ADMIN", _policy.GlobalLockEnabled ? "Network file sharing LOCKED." : "Network file sharing unlocked.", _policy.GlobalLockEnabled);
        RefreshLockStateUI();
    }

    private void FillCurrentSubnet_Click(object sender, RoutedEventArgs e)
    {
        var snap = _policyEngine.GetCurrentSnapshot(_policy);
        RuleCidrInput.Text = snap.SubnetCidr;
        if (string.IsNullOrWhiteSpace(RuleLabelInput.Text))
            RuleLabelInput.Text = snap.InterfaceName;
    }

    private void AddNetworkRule_Click(object sender, RoutedEventArgs e)
    {
        var cidr = RuleCidrInput.Text.Trim();
        if (!NetworkPolicyEngine.IsValidRule(cidr)) return;
        var label = string.IsNullOrWhiteSpace(RuleLabelInput.Text) ? cidr : RuleLabelInput.Text.Trim();
        bool isAllow = RuleActionCombo.SelectedIndex == 0;

        _policy.NetworkRules ??= new();
        _policy.NetworkRules.Add(new NetworkRule { Label = label, Cidr = cidr, IsAllow = isAllow });
        _store.SavePolicy(_policy);
        RuleLabelInput.Text = string.Empty;
        RuleCidrInput.Text = string.Empty;
        AddAudit("ADMIN", $"Added {(isAllow ? "ALLOW" : "BLOCK")} rule: {label} ({cidr})", !isAllow);
        RenderAdminRules();
        RefreshLockStateUI();
    }

    private void RenderAdminRules()
    {
        AdminRulesListPanel.Children.Clear();
        _policy.NetworkRules ??= new();
        if (_policy.NetworkRules.Count == 0)
        {
            AdminRulesListPanel.Children.Add(new TextBlock { Text = "No network rules configured yet.", FontSize = 12, Foreground = Brush("AppMutedBrush") });
            return;
        }
        foreach (var rule in _policy.NetworkRules.ToList())
        {
            var row = new Border { Background = Brush("AppSurfaceBrush"), BorderBrush = Brush("AppBorderBrush"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 9, 8, 9) };
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var icon = new FontIcon { Glyph = rule.IsAllow ? "\uE73E" : "\uE711", FontSize = 13, Foreground = rule.IsAllow ? Brush("AppGreenBrush") : Brush("AppRedBrush"), Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(icon, 0); g.Children.Add(icon);

            var txt = new TextBlock { Text = $"{rule.Label} ({rule.Cidr})", FontSize = 12.5, FontWeight = Microsoft.UI.Text.FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            Grid.SetColumn(txt, 1); g.Children.Add(txt);

            var badge = new Border { Background = rule.IsAllow ? Brush("AppGreenSoftBrush") : Brush("AppRedSoftBrush"), CornerRadius = new CornerRadius(6), Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(8, 0, 6, 0), Child = new TextBlock { Text = rule.IsAllow ? "Allow" : "Block", FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = rule.IsAllow ? Brush("AppGreenBrush") : Brush("AppRedBrush") } };
            Grid.SetColumn(badge, 2); g.Children.Add(badge);

            var rm = new Button { Style = (Style)Application.Current.Resources["GhostIconBtnStyle"], MinWidth = 24, MinHeight = 24, Padding = new Thickness(2), Content = new FontIcon { Glyph = "\uE711", FontSize = 10 } };
            var cap = rule;
            rm.Click += (_, _) =>
            {
                _policy.NetworkRules.Remove(cap);
                _store.SavePolicy(_policy);
                RenderAdminRules();
                RefreshLockStateUI();
            };
            Grid.SetColumn(rm, 3); g.Children.Add(rm);

            row.Child = g;
            AdminRulesListPanel.Children.Add(row);
        }
    }

    private void PermCheck_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _policy.DisableSending = PermSendCheck.IsChecked != true;
        _policy.DisableReceiving = PermRecvCheck.IsChecked != true;
        _policy.DisableDiscoveryBroadcast = PermDiscCheck.IsChecked != true;
        _store.SavePolicy(_policy);
    }

    private void SavePermissions_Click(object sender, RoutedEventArgs e)
    {
        _policy.MaxFileSizeMb = int.TryParse(PermMaxSizeInput.Text.Trim(), out int mb) && mb >= 0 ? mb : 0;
        _policy.BlockedExtensions = PermBlockedExtInput.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(NetworkPolicyEngine.NormalizeExtension).Where(s => !string.IsNullOrEmpty(s)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        _store.SavePolicy(_policy);
        AddAudit("ADMIN", "Permissions updated.", false);
    }

    private void AddAllowedDevice_Click(object sender, RoutedEventArgs e)
    {
        var id = DeviceIdRuleInput.Text.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(id)) return;
        _policy.AllowedPeerIds ??= new();
        if (!_policy.AllowedPeerIds.Contains(id, StringComparer.OrdinalIgnoreCase)) _policy.AllowedPeerIds.Add(id);
        _store.SavePolicy(_policy); DeviceIdRuleInput.Text = ""; RenderDeviceControlList();
    }

    private void AddBlockedDevice_Click(object sender, RoutedEventArgs e)
    {
        var id = DeviceIdRuleInput.Text.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(id)) return;
        _policy.BlockedPeerIds ??= new();
        if (!_policy.BlockedPeerIds.Contains(id, StringComparer.OrdinalIgnoreCase)) _policy.BlockedPeerIds.Add(id);
        _store.SavePolicy(_policy); DeviceIdRuleInput.Text = ""; RenderDeviceControlList();
    }

    private void RenderDeviceControlList()
    {
        DeviceControlListPanel.Children.Clear();
        foreach (var id in (_policy.AllowedPeerIds ?? new()).ToList())
            DeviceControlListPanel.Children.Add(MakeDeviceChip(id, true));
        foreach (var id in (_policy.BlockedPeerIds ?? new()).ToList())
            DeviceControlListPanel.Children.Add(MakeDeviceChip(id, false));
    }

    private Border MakeDeviceChip(string id, bool allow)
    {
        var row = new Border { Background = Brush("AppSubtleBrush"), CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 6, 6, 6) };
        var g = new Grid();
        g.Children.Add(new TextBlock { Text = $"{id} — {(allow ? "Allowed" : "Blocked")}", FontFamily = (FontFamily)Application.Current.Resources["AppMonoFont"], FontSize = 11.5, Foreground = allow ? Brush("AppGreenBrush") : Brush("AppRedBrush"), VerticalAlignment = VerticalAlignment.Center });
        var rm = new Button { Style = (Style)Application.Current.Resources["GhostIconBtnStyle"], HorizontalAlignment = HorizontalAlignment.Right, MinWidth = 24, MinHeight = 24, Content = new FontIcon { Glyph = "\uE711", FontSize = 9 } };
        rm.Click += (_, _) =>
        {
            if (allow) _policy.AllowedPeerIds.Remove(id);
            else _policy.BlockedPeerIds.Remove(id);
            _store.SavePolicy(_policy);
            RenderDeviceControlList();
        };
        g.Children.Add(rm);
        row.Child = g;
        return row;
    }

    private void RegenerateId_Click(object sender, RoutedEventArgs e)
    {
        _identity.PulseId = IdentityAndPolicyStore.GeneratePulseId();
        _store.SaveIdentity(_identity);
        UpdateIdentityUI();
        AddAudit("ADMIN", $"Regenerated ID: {_identity.PulseId}", false);
    }

    private void ChangePassword_Click(object sender, RoutedEventArgs e)
    {
        var p1 = ChangePassInput.Password;
        if (p1.Length < 4 || p1 != ChangePassConfirmInput.Password)
        {
            ChangePassStatusText.Text = p1.Length < 4 ? "Minimum 4 characters." : "Passwords do not match.";
            ChangePassStatusText.Foreground = Brush("AppRedBrush");
            ChangePassStatusText.Visibility = Visibility.Visible;
            return;
        }
        IdentityAndPolicyStore.SetAdminPin(_policy, p1);
        _store.SavePolicy(_policy);
        ChangePassInput.Password = ""; ChangePassConfirmInput.Password = "";
        ChangePassStatusText.Text = "Password updated securely.";
        ChangePassStatusText.Foreground = Brush("AppGreenBrush");
        ChangePassStatusText.Visibility = Visibility.Visible;
        AddAudit("ADMIN", "Admin password changed.", false);
    }

    private void GenAutoAccept_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _identity.AutoAcceptTrusted = GenAutoAcceptToggle.IsOn;
        _store.SaveIdentity(_identity);
    }

    private void GenAlwaysOnTop_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents) return;
        _isAlwaysOnTop = GenAlwaysOnTopToggle.IsOn;
        if (_presenter is not null) _presenter.IsAlwaysOnTop = _isAlwaysOnTop;
    }

    private void AddAudit(string category, string message, bool isAlert)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            _auditLog.Insert(0, new AuditLogEntry { Timestamp = DateTime.Now, Category = category, Message = message, IsAlert = isAlert });
            if (_auditLog.Count > 100) _auditLog.RemoveRange(100, _auditLog.Count - 100);
            _store.SaveAuditLog(_auditLog);
            if (AdminLogsPage.Visibility == Visibility.Visible) RenderAdminLogs();
        });
    }

    private void RenderAdminLogs()
    {
        AdminAuditLogPanel.Children.Clear();
        if (_auditLog.Count == 0)
        {
            AdminAuditLogPanel.Children.Add(new TextBlock { Text = "No activity recorded yet.", FontSize = 12, Foreground = Brush("AppMutedBrush") });
            return;
        }
        foreach (var e in _auditLog.Take(20))
        {
            AdminAuditLogPanel.Children.Add(new TextBlock
            {
                Text = $"{e.TimeLabel} [{e.Category}] {e.Message}",
                FontFamily = (FontFamily)Application.Current.Resources["AppMonoFont"],
                FontSize = 10.5,
                Foreground = e.IsAlert ? Brush("AppRedBrush") : Brush("AppMutedBrush"),
                TextWrapping = TextWrapping.Wrap
            });
        }
    }

    private static SolidColorBrush Brush(string key) => (SolidColorBrush)Application.Current.Resources[key];

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRoundRectRgn(int x1, int y1, int x2, int y2, int cx, int cy);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool bRedraw);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref uint attrValue, int attrSize);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
}
