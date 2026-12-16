using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;

namespace XboxDiscordPresence.Services
{
    /// <summary>
    /// Lightweight zero-WinForms native Windows System Tray icon using Shell_NotifyIconW
    /// paired with a dark-themed WPF ContextMenu.
    /// </summary>
    public sealed class SystemTrayService : IDisposable
    {
        private const uint WmNull = 0x0000;
        private const uint WmAppTrayCallback = 0x8000 + 101;
        private const uint WmLButtonUp = 0x0202;
        private const uint WmLButtonDblClk = 0x0203;
        private const uint WmRButtonUp = 0x0205;

        private const uint NimAdd = 0x00000000;
        private const uint NimModify = 0x00000001;
        private const uint NimDelete = 0x00000002;

        private const uint NifMessage = 0x00000001;
        private const uint NifIcon = 0x00000002;
        private const uint NifTip = 0x00000004;
        private const uint NifInfo = 0x00000010;
        private const uint NiifInfo = 0x00000001;

        private const uint TrayIconId = 1;

        private readonly HwndSource _messageWindow;
        private readonly uint _taskbarCreatedMsg;
        private readonly ContextMenu _contextMenu;
        private readonly MenuItem _statusMenuItem;
        private readonly MenuItem _startStopMenuItem;
        private IntPtr _hIcon;
        private bool _ownsIconHandle;
        private string _tooltip = "Xbox Discord Presence";
        private bool _isAdded;
        private bool _disposed;

        public bool IsActive => _isAdded && !_disposed;

        public event Action? OpenRequested;
        public event Action? ToggleWatcherRequested;
        public event Action? RefreshRequested;
        public event Action? ClearPresenceRequested;
        public event Action? ExitRequested;

        public SystemTrayService()
        {
            var parameters = new HwndSourceParameters("XboxDiscordPresenceTrayHost")
            {
                Width = 0,
                Height = 0,
                WindowStyle = unchecked((int)0x80000000), // WS_POPUP (hidden)
                ExtendedWindowStyle = 0x00000080          // WS_EX_TOOLWINDOW (never in taskbar/Alt-Tab)
            };
            _messageWindow = new HwndSource(parameters);
            _messageWindow.AddHook(WndProc);
            _taskbarCreatedMsg = RegisterWindowMessage("TaskbarCreated");

            (_hIcon, _ownsIconHandle) = LoadAppIconHandle();
            (_contextMenu, _statusMenuItem, _startStopMenuItem) = BuildDarkContextMenu();
            AddTrayIcon();
        }

        public void UpdateStatus(string statusText, bool isMonitoring)
        {
            if (_disposed)
                return;

            string safeStatus = string.IsNullOrWhiteSpace(statusText) ? "Idle" : statusText.Trim();
            string tip = $"Xbox Discord Presence — {safeStatus}";
            if (tip.Length > 125)
                tip = string.Concat(tip.AsSpan(0, 122), "...");

            _tooltip = tip;
            _statusMenuItem.Header = safeStatus.Length > 44
                ? string.Concat(safeStatus.AsSpan(0, 41), "...")
                : safeStatus;
            _startStopMenuItem.Header = isMonitoring ? "⏹  Stop Watcher" : "▶  Start Watcher";

            if (_isAdded)
            {
                var data = CreateNotifyData(NifTip);
                data.szTip = _tooltip;
                Shell_NotifyIcon(NimModify, ref data);
            }
        }

        public void ShowNotification(string title, string message)
        {
            if (_disposed || !_isAdded)
                return;

            var data = CreateNotifyData(NifInfo);
            data.szInfoTitle = title.Length > 60 ? title.Substring(0, 60) : title;
            data.szInfo = message.Length > 250 ? message.Substring(0, 250) : message;
            data.dwInfoFlags = NiifInfo;
            Shell_NotifyIcon(NimModify, ref data);
        }

        private void AddTrayIcon()
        {
            var data = CreateNotifyData(NifMessage | NifIcon | NifTip);
            data.uCallbackMessage = WmAppTrayCallback;
            data.hIcon = _hIcon;
            data.szTip = _tooltip;
            _isAdded = Shell_NotifyIcon(NimAdd, ref data);
        }

        private NOTIFYICONDATAW CreateNotifyData(uint flags) => new()
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = _messageWindow.Handle,
            uID = TrayIconId,
            uFlags = flags,
            szTip = "",
            szInfo = "",
            szInfoTitle = ""
        };

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if ((uint)msg == _taskbarCreatedMsg && _taskbarCreatedMsg != 0)
            {
                AddTrayIcon();
                handled = true;
                return IntPtr.Zero;
            }

            if ((uint)msg == WmAppTrayCallback)
            {
                uint mouseEvent = (uint)(lParam.ToInt64() & 0xFFFF);
                if (mouseEvent == WmLButtonUp || mouseEvent == WmLButtonDblClk)
                {
                    OpenRequested?.Invoke();
                    handled = true;
                }
                else if (mouseEvent == WmRButtonUp)
                {
                    ShowContextMenu();
                    handled = true;
                }
            }

            return IntPtr.Zero;
        }

        private void ShowContextMenu()
        {
            if (_disposed)
                return;

            // KB135788: SetForegroundWindow before opening + PostMessage(WM_NULL) ensures
            // outside clicks on the taskbar/desktop reliably dismiss the popup context menu.
            SetForegroundWindow(_messageWindow.Handle);
            _contextMenu.Placement = PlacementMode.MousePoint;
            _contextMenu.IsOpen = true;
            PostMessage(_messageWindow.Handle, WmNull, IntPtr.Zero, IntPtr.Zero);
        }

        private (ContextMenu Menu, MenuItem StatusItem, MenuItem StartStopItem) BuildDarkContextMenu()
        {
            var bgBrush = FreezeBrush("#151921");
            var borderBrush = FreezeBrush("#2F3847");
            var textBrush = FreezeBrush("#F3F4F6");
            var mutedBrush = FreezeBrush("#4ADE80");
            var hoverBrush = FreezeBrush("#252D3B");
            var sepBrush = FreezeBrush("#242C38");
            var dangerBrush = FreezeBrush("#F87171");

            var itemStyle = new Style(typeof(MenuItem));
            itemStyle.Setters.Add(new Setter(Control.ForegroundProperty, textBrush));
            itemStyle.Setters.Add(new Setter(Control.FontSizeProperty, 12.5));
            itemStyle.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(12, 7, 16, 7)));
            itemStyle.Setters.Add(new Setter(FrameworkElement.CursorProperty, System.Windows.Input.Cursors.Hand));

            var template = new ControlTemplate(typeof(MenuItem));
            var borderFactory = new FrameworkElementFactory(typeof(Border), "ItemBd");
            borderFactory.SetValue(Border.BackgroundProperty, Brushes.Transparent);
            borderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));
            borderFactory.SetValue(Border.MarginProperty, new Thickness(4, 1, 4, 1));
            borderFactory.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));

            var presenterFactory = new FrameworkElementFactory(typeof(ContentPresenter));
            presenterFactory.SetValue(ContentPresenter.ContentSourceProperty, "Header");
            presenterFactory.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
            borderFactory.AppendChild(presenterFactory);
            template.VisualTree = borderFactory;

            var highlightTrigger = new Trigger { Property = MenuItem.IsHighlightedProperty, Value = true };
            highlightTrigger.Setters.Add(new Setter(Border.BackgroundProperty, hoverBrush, "ItemBd"));
            template.Triggers.Add(highlightTrigger);

            var disabledTrigger = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
            disabledTrigger.Setters.Add(new Setter(FrameworkElement.CursorProperty, System.Windows.Input.Cursors.Arrow));
            template.Triggers.Add(disabledTrigger);

            itemStyle.Setters.Add(new Setter(Control.TemplateProperty, template));

            var menu = new ContextMenu
            {
                Background = bgBrush,
                BorderBrush = borderBrush,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(0, 4, 0, 4),
                StaysOpen = false,
                HasDropShadow = false
            };

            var menuTemplate = new ControlTemplate(typeof(ContextMenu));
            var outerBorder = new FrameworkElementFactory(typeof(Border));
            outerBorder.SetValue(Border.BackgroundProperty, bgBrush);
            outerBorder.SetValue(Border.BorderBrushProperty, borderBrush);
            outerBorder.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            outerBorder.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
            outerBorder.SetValue(Border.PaddingProperty, new Thickness(0, 4, 0, 4));
            var itemsPresenter = new FrameworkElementFactory(typeof(ItemsPresenter));
            outerBorder.AppendChild(itemsPresenter);
            menuTemplate.VisualTree = outerBorder;
            menu.Template = menuTemplate;

            var statusItem = new MenuItem
            {
                Header = "Xbox Discord Presence • Ready",
                IsEnabled = false,
                Foreground = mutedBrush,
                FontWeight = FontWeights.SemiBold,
                FontSize = 11.5,
                Style = itemStyle
            };

            var openItem = new MenuItem { Header = "Open Dashboard", FontWeight = FontWeights.SemiBold, Style = itemStyle };
            openItem.Click += (_, _) => OpenRequested?.Invoke();

            var startStopItem = new MenuItem { Header = "⏹  Stop Watcher", Style = itemStyle };
            startStopItem.Click += (_, _) => ToggleWatcherRequested?.Invoke();

            var refreshItem = new MenuItem { Header = "↻  Refresh Now", Style = itemStyle };
            refreshItem.Click += (_, _) => RefreshRequested?.Invoke();

            var clearItem = new MenuItem { Header = "Clear Discord Presence", Style = itemStyle };
            clearItem.Click += (_, _) => ClearPresenceRequested?.Invoke();

            var exitItem = new MenuItem { Header = "Exit", Foreground = dangerBrush, FontWeight = FontWeights.SemiBold, Style = itemStyle };
            exitItem.Click += (_, _) => ExitRequested?.Invoke();

            menu.Items.Add(statusItem);
            menu.Items.Add(CreateSeparator(sepBrush));
            menu.Items.Add(openItem);
            menu.Items.Add(startStopItem);
            menu.Items.Add(refreshItem);
            menu.Items.Add(clearItem);
            menu.Items.Add(CreateSeparator(sepBrush));
            menu.Items.Add(exitItem);

            return (menu, statusItem, startStopItem);
        }

        private static Separator CreateSeparator(Brush brush)
        {
            var sep = new Separator { Margin = new Thickness(8, 3, 8, 3) };
            var tpl = new ControlTemplate(typeof(Separator));
            var line = new FrameworkElementFactory(typeof(Border));
            line.SetValue(FrameworkElement.HeightProperty, 1.0);
            line.SetValue(Border.BackgroundProperty, brush);
            tpl.VisualTree = line;
            sep.Template = tpl;
            return sep;
        }

        private static SolidColorBrush FreezeBrush(string hex)
        {
            var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            b.Freeze();
            return b;
        }

        private static (IntPtr Handle, bool OwnsHandle) LoadAppIconHandle()
        {
            try
            {
                string? exePath = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exePath))
                {
                    IntPtr[] large = new IntPtr[1];
                    IntPtr[] small = new IntPtr[1];
                    uint count = ExtractIconEx(exePath, 0, large, small, 1);
                    if (count > 0)
                    {
                        if (small[0] != IntPtr.Zero)
                        {
                            if (large[0] != IntPtr.Zero) DestroyIcon(large[0]);
                            return (small[0], true);
                        }
                        if (large[0] != IntPtr.Zero)
                        {
                            return (large[0], true);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SystemTrayService] ExtractIconEx warning: {ex.Message}");
            }

            // Shared system icon — MUST NOT be passed to DestroyIcon on Dispose()
            return (LoadIcon(IntPtr.Zero, (IntPtr)32512), false); // IDI_APPLICATION
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;

            try { _contextMenu.IsOpen = false; } catch (Exception ex) { Debug.WriteLine($"[SystemTrayService] ContextMenu close warning: {ex.Message}"); }

            if (_isAdded)
            {
                var data = CreateNotifyData(0);
                Shell_NotifyIcon(NimDelete, ref data);
                _isAdded = false;
            }

            if (_hIcon != IntPtr.Zero)
            {
                if (_ownsIconHandle)
                    DestroyIcon(_hIcon);
                _hIcon = IntPtr.Zero;
                _ownsIconHandle = false;
            }

            _messageWindow.RemoveHook(WndProc);
            _messageWindow.Dispose();
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct NOTIFYICONDATAW
        {
            public uint cbSize;
            public IntPtr hWnd;
            public uint uID;
            public uint uFlags;
            public uint uCallbackMessage;
            public IntPtr hIcon;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string szTip;
            public uint dwState;
            public uint dwStateMask;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string szInfo;
            public uint uTimeoutOrVersion;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
            public string szInfoTitle;
            public uint dwInfoFlags;
            public Guid guidItem;
            public IntPtr hBalloonIcon;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern bool Shell_NotifyIcon(uint dwMessage, ref NOTIFYICONDATAW lpData);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern uint ExtractIconEx(string lpszFile, int nIconIndex, IntPtr[] phiconLarge, IntPtr[] phiconSmall, uint nIcons);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr LoadIcon(IntPtr hInstance, IntPtr lpIconName);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern uint RegisterWindowMessage(string lpString);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    }
}
