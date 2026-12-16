using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Windows.Media.Control;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;


namespace NowPlayingWidget
{
    /// <summary>
    /// Interaction logic for MainWindow.xaml
    /// </summary>
    public partial class MainWindow : Window
    {
        private readonly DispatcherTimer _hideTimer;
        private bool _isHiding;
        private bool _isDragging;

        // Session managing
        private readonly object _sessionsLock = new();
        private GlobalSystemMediaTransportControlsSession? _currentSession;
        private GlobalSystemMediaTransportControlsSessionManager? _sessionManager;
        private readonly List<GlobalSystemMediaTransportControlsSession> _allSessions = new();

        //Icons
        //Svg codes for both play and pause icons
        private readonly Geometry _playIcon = Geometry.Parse("M 0,1 L 9,6 L 0,11 Z");
        private readonly Geometry _pauseIcon = Geometry.Parse("M 0,1 H 3 V 11 H 0 Z M 6,1 H 9 V 11 H 6 Z");
        private Forms.NotifyIcon? _trayIcon;

        //Parameter & delegate to show back the window with the media playing
        private const int SW_RESTORE = 9;
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);


        //To keep the app out of alt-tab menu / task bar
        private const int GWL_EXSTYLE = -20;
        private const long WS_EX_TOOLWINDOW = 0x00000080L;

        //To only close the app using the trail
        private bool _allowClose;

        //File path to save settings of the widget
        private static readonly string SettingsDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NowPlayingWidget");

        private static readonly string SettingsFilePath = Path.Combine(SettingsDir, "settings.json");
        private static readonly string LegacyPositionFilePath = Path.Combine(SettingsDir, "position.json");

        private sealed class WidgetSettings
        {
            public double[]? Position { get; set; }
            public double BackgroundOpacity { get; set; } = 0.80;
        }

        private WidgetSettings _settings = new();

        //To handle keeping the app out of alt-tab menu / task bar in both 32 & 64 bit
        [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
        private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
        private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
        private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
        private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        //Check if the window is minimized
        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr hIcon);

        public MainWindow()
        {
            InitializeComponent();

            // Set up the timer to appear and hide the widget after 5 seconds
            // on music start / change
            _hideTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(5)
            };
            _hideTimer.Tick += HideTimer_Tick;


            LoadSettings();
            SetupTrayIcon();

            // Make sure the app doesnt prevent the computer from shutting down
            if (System.Windows.Application.Current != null)
            {
                System.Windows.Application.Current.SessionEnding += App_SessionEnding;
            }

            _ = StartListeningToMusic();
            _hideTimer.Start();
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            HideFromAltTab();
        }

        // Make sure the app doesnt prevent the computer from shutting down
        private void App_SessionEnding(object? sender, SessionEndingCancelEventArgs e)
        {
            _allowClose = true;
        }

        private void LoadSettings()
        {
            try
            {
                if (File.Exists(SettingsFilePath))
                {
                    string json = File.ReadAllText(SettingsFilePath).Trim();

                    if (json.StartsWith('['))
                    {
                        var legacyPos = JsonSerializer.Deserialize<double[]>(json);
                        _settings = new WidgetSettings { Position = legacyPos };
                    }
                    else if (json.StartsWith('{'))
                    {
                        _settings = JsonSerializer.Deserialize<WidgetSettings>(json) ?? new WidgetSettings();
                    }
                }
                else if (File.Exists(LegacyPositionFilePath))
                {
                    // Migrate v1.0.0 position.json -> settings.json
                    string json = File.ReadAllText(LegacyPositionFilePath).Trim();
                    if (json.StartsWith('['))
                    {
                        var legacyPos = JsonSerializer.Deserialize<double[]>(json);
                        _settings = new WidgetSettings { Position = legacyPos };
                    }

                    SaveSettings();
                    if (File.Exists(SettingsFilePath))
                    {
                        File.Delete(LegacyPositionFilePath);
                    }
                }
            }
            catch
            {
                _settings = new WidgetSettings();
            }

            ApplyBackgroundOpacity(_settings.BackgroundOpacity);

            var pos = _settings.Position;
            if (pos is { Length: 2 } &&
                double.IsFinite(pos[0]) &&
                double.IsFinite(pos[1]))
            {
                // Verify the saved coordinates are still visible on the current monitor setup
                double minX = SystemParameters.VirtualScreenLeft;
                double minY = SystemParameters.VirtualScreenTop;
                double maxX = minX + SystemParameters.VirtualScreenWidth - Width;
                double maxY = minY + SystemParameters.VirtualScreenHeight - Height;

                if (pos[0] >= minX && pos[0] <= maxX && pos[1] >= minY && pos[1] <= maxY)
                {
                    WindowStartupLocation = WindowStartupLocation.Manual;
                    Left = pos[0];
                    Top = pos[1];
                }
            }
        }

        private void SaveSettings()
        {
            try
            {
                if (double.IsFinite(Left) && double.IsFinite(Top))
                {
                    _settings.Position = [Left, Top];
                }

                string? dir = Path.GetDirectoryName(SettingsFilePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                string json = JsonSerializer.Serialize(_settings);
                File.WriteAllText(SettingsFilePath, json);
            }
            catch
            {
                // Ignore disk errors
            }
        }

        private void ApplyBackgroundOpacity(double opacity)
        {
            if (!double.IsFinite(opacity))
            {
                opacity = 0.80;
            }

            _settings.BackgroundOpacity = Math.Clamp(opacity, 0, 1.0);
            byte alpha = Math.Max((byte)1, (byte)Math.Round(_settings.BackgroundOpacity * 255));
            CardBorder.Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(alpha, 20, 20, 20));
        }

        private Drawing.Icon CreateVinylIcon()
        {
            using var bmp = new Drawing.Bitmap(32, 32);
            using var g = Drawing.Graphics.FromImage(bmp);
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;

            // Outer dark vinyl disc
            using var discBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(255, 24, 24, 24));
            g.FillEllipse(discBrush, 1, 1, 30, 30);

            // Subtle groove ring
            using var groovePen = new Drawing.Pen(Drawing.Color.FromArgb(110, 255, 255, 255), 1.2f);
            g.DrawEllipse(groovePen, 5, 5, 22, 22);

            // Accent center label (soft sky/violet tint)
            using var labelBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(255, 130, 170, 255));
            g.FillEllipse(labelBrush, 11, 11, 10, 10);

            // Center spindle hole
            using var holeBrush = new Drawing.SolidBrush(Drawing.Color.FromArgb(255, 20, 20, 20));
            g.FillEllipse(holeBrush, 14.5f, 14.5f, 3, 3);

            IntPtr hIcon = bmp.GetHicon();
            try
            {
                using var tempIcon = Drawing.Icon.FromHandle(hIcon);
                return (Drawing.Icon)tempIcon.Clone();
            }
            finally
            {
                DestroyIcon(hIcon);
            }
        }

        private void SetupTrayIcon()
        {
            var menu = new Forms.ContextMenuStrip();

            int initialPercent = Math.Clamp((int)Math.Round(_settings.BackgroundOpacity * 100), 0, 100);
            var opacityMenu = new Forms.ToolStripMenuItem("Background Opacity");
            bool opacityDirty = false;

            var slider = new Forms.TrackBar
            {
                Minimum = 0,
                Maximum = 100,
                SmallChange = 1,
                LargeChange = 5,
                TickStyle = Forms.TickStyle.None,
                AutoSize = false,
                Width = 140,
                Height = 28,
                Value = initialPercent,
                Location = new System.Drawing.Point(0, 0)
            };

            var valueLabel = new Forms.Label
            {
                Text = $"{initialPercent}%",
                AutoSize = false,
                Width = 54,
                Height = 28,
                TextAlign = System.Drawing.ContentAlignment.MiddleRight,
                Location = new System.Drawing.Point(142, 0)
            };

            var panel = new Forms.Panel
            {
                Width = 200,
                Height = 28,
                BackColor = System.Drawing.Color.Transparent
            };

            panel.Controls.Add(slider);
            panel.Controls.Add(valueLabel);

            opacityMenu.DropDownOpening += (_, _) =>
            {
                ShowWidget();
                _hideTimer.Stop();
            };

            slider.ValueChanged += (_, _) =>
            {
                opacityDirty = true;
                valueLabel.Text = $"{slider.Value}%";
                ApplyBackgroundOpacity(slider.Value / 100.0);
            };

            void SaveIfChanged()
            {
                if (!opacityDirty) return;
                opacityDirty = false;
                SaveSettings();
            }

            slider.MouseUp += (_, _) => SaveIfChanged();
            opacityMenu.DropDownClosed += (_, _) =>
            {
                SaveIfChanged();
                _hideTimer.Start();
            };

            opacityMenu.DropDownItems.Add(new Forms.ToolStripControlHost(panel)
            {
                AutoSize = false,
                Size = panel.Size,
                Margin = new Forms.Padding(4, 2, 4, 2)
            });

            menu.Items.Add("Show Widget", null, (_, _) => ShowWidget());
            menu.Items.Add(opacityMenu);
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add("Exit", null, (_, _) =>
            {
                _allowClose = true;
                Close();
            });

            _trayIcon = new Forms.NotifyIcon
            {
                Icon = CreateVinylIcon(),
                Text = "Now Playing Widget",
                ContextMenuStrip = menu,
                Visible = true
            };

            // Clicking the tray icon wakes up the widget
            _trayIcon.Click += (_, e) =>
            {
                if (e is Forms.MouseEventArgs me && me.Button == Forms.MouseButtons.Left)
                {
                    ShowWidget();
                }
            };
        }

        // Allows dragging the widget when it is visible or double clicking the widget / clicking the art to open the app playing the media
        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonDown(e);
            if (e.ClickCount == 2)
            {
                FocusCurrentApp();
                return;
            }

            // Record window position before dragging
            double startLeft = Left;
            double startTop = Top;
            _isDragging = true;
            _hideTimer.Stop();

            try
            {
                DragMove();
            }
            catch (InvalidOperationException)
            {
                return;
            }
            finally
            {
                _isDragging = false;
                _hideTimer.Stop();
                _hideTimer.Start();
            }

            // If the widget barely moved and you clicked the album art, treat it as a click and open the app playing the media
            bool didMove = Math.Abs(Left - startLeft) > 2 || Math.Abs(Top - startTop) > 2;
            if (didMove)
            {
                SaveSettings();
            }
            else if (e.OriginalSource == AlbumArt)
            {
                FocusCurrentApp();
            }
        }

        // Captures any click on the widget (drag, button press, etc.) to keep it visible
        protected override void OnPreviewMouseDown(MouseButtonEventArgs e)
        {
            base.OnPreviewMouseDown(e);
            ShowWidget();
        }

        protected override void OnPreviewMouseWheel(MouseWheelEventArgs e)
        {
            base.OnPreviewMouseWheel(e);
            // Keep the widget visible while scrolling
            ShowWidget();

            GlobalSystemMediaTransportControlsSession? targetSession = null;

            lock (_sessionsLock)
            {
                if (_allSessions.Count <= 1) return;

                int currentIndex = _currentSession != null ? _allSessions.IndexOf(_currentSession) : -1;
                int direction = e.Delta < 0 ? 1 : -1;
                int nextIndex = (currentIndex + direction + _allSessions.Count) % _allSessions.Count;
                targetSession = _allSessions[nextIndex];
            }

            if (targetSession != null)
            {
                UpdateSong(targetSession);
            }
        }

        private void HideTimer_Tick(object? sender, EventArgs e)
        {
            if (_isDragging) return;
            _hideTimer.Stop();
            _isHiding = true;


            // Smooth 1-second fade out animation
            DoubleAnimation fadeOut = new DoubleAnimation
            {
                From = Opacity,
                To = 0.0,
                Duration = new Duration(TimeSpan.FromSeconds(1))
            };

            fadeOut.Completed += (_, _) =>
            {
                if (_isHiding)
                {
                    Visibility = Visibility.Hidden;
                }
            };

            BeginAnimation(Window.OpacityProperty, fadeOut);
        }

        private void ShowWidget()
        {
            _isHiding = false;
            if (Visibility != Visibility.Visible)
            {
                Visibility = Visibility.Visible;
            }

            DoubleAnimation fadeIn = new DoubleAnimation
            {
                To = 1.0,
                Duration = new Duration(TimeSpan.FromSeconds(0.4))
            };
            BeginAnimation(OpacityProperty, fadeIn);

            // Restart the countdown timer
            _hideTimer.Stop();
            if (!_isDragging)
            {
                _hideTimer.Start();
            }
        }

        private GlobalSystemMediaTransportControlsSession? GetCurrentSession()
        {
            lock (_sessionsLock)
            {
                return _currentSession;
            }
        }

        //Open the app playing the current media. If its a browser, open the proper window if possible.
        private void FocusCurrentApp()
        {
            var session = GetCurrentSession();
            if (session == null) return;

            string appId = session.SourceAppUserModelId?.ToLowerInvariant() ?? string.Empty;

            string? processName = appId switch
            {
                var s when s.Contains("spotify") => "Spotify",
                var s when s.Contains("chrome") => "chrome",
                var s when s.Contains("msedge") => "msedge",
                var s when s.Contains("firefox") => "firefox",
                var s when s.Contains("brave") => "brave",
                var s when s.Contains("opera") => "opera",
                _ => null
            };

            if (processName == null) return;

            // Collect all process IDs belonging to that app
            var processIds = new HashSet<uint>();
            foreach (var proc in Process.GetProcessesByName(processName))
            {
                using (proc)
                {
                    processIds.Add((uint)proc.Id);
                }
            }

            if (processIds.Count == 0) return;

            string currentTitle = TitleText.Text;
            IntPtr exactMatch = IntPtr.Zero;
            IntPtr fallbackWindow = IntPtr.Zero;

            // Scan every visible window belonging to those processes
            EnumWindows((hWnd, _) =>
            {
                if (!IsWindowVisible(hWnd)) return true;

                GetWindowThreadProcessId(hWnd, out uint pid);
                if (!processIds.Contains(pid)) return true;

                var sb = new StringBuilder(256);
                GetWindowText(hWnd, sb, sb.Capacity);
                string windowTitle = sb.ToString();

                if (string.IsNullOrWhiteSpace(windowTitle)) return true;

                // Remember the first valid window as a fallback
                if (fallbackWindow == IntPtr.Zero)
                {
                    fallbackWindow = hWnd;
                }

                // If this window's title matches the song/video title, lock onto it
                if (!string.IsNullOrEmpty(currentTitle) &&
                    windowTitle.Contains(currentTitle, StringComparison.OrdinalIgnoreCase))
                {
                    exactMatch = hWnd;
                    return false; // Stop searching
                }

                return true;
            }, IntPtr.Zero);

            IntPtr target = exactMatch != IntPtr.Zero ? exactMatch : fallbackWindow;
            if (target != IntPtr.Zero)
            {
                if (IsIconic(target))
                {
                    ShowWindow(target, SW_RESTORE);
                }

                SetForegroundWindow(target);
            }
        }

        //Ask Windows if some media started playing and get the manager
        private async Task StartListeningToMusic()
        {
            try
            {
                _sessionManager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
                if (_sessionManager != null)
                {
                    _sessionManager.SessionsChanged += SessionManager_SessionsChanged;
                    _sessionManager.CurrentSessionChanged += SessionManager_CurrentSessionChanged;
                    SyncSessions();
                    UpdateSong(_sessionManager.GetCurrentSession());
                }
            }
            catch
            {
                // Ignore transient WinRT startup errors if media service isn't ready
            }
        }

        private void SessionManager_SessionsChanged(GlobalSystemMediaTransportControlsSessionManager sender, SessionsChangedEventArgs args)
        {
            SyncSessions();
        }

        private void SessionManager_CurrentSessionChanged(GlobalSystemMediaTransportControlsSessionManager sender, CurrentSessionChangedEventArgs args)
        {
            UpdateSong(sender.GetCurrentSession());
        }

        // Tracks all open media apps so whichever one starts playing takes over the widget
        private void SyncSessions()
        {
            if (_sessionManager == null) return;

            lock (_sessionsLock)
            {
                foreach (var session in _allSessions)
                {
                    session.PlaybackInfoChanged -= AnySession_PlaybackInfoChanged;
                }
                _allSessions.Clear();

                foreach (var session in _sessionManager.GetSessions())
                {
                    session.PlaybackInfoChanged += AnySession_PlaybackInfoChanged;
                    _allSessions.Add(session);
                }
            }
        }

        private void AnySession_PlaybackInfoChanged(GlobalSystemMediaTransportControlsSession sender, PlaybackInfoChangedEventArgs args)
        {
            var status = sender.GetPlaybackInfo()?.PlaybackStatus;
            var current = GetCurrentSession();

            // If a different app just started playing, switch the widget to it immediately
            if (status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing && sender != current)
            {
                UpdateSong(sender);
                return;
            }

            // Otherwise, if it's the currently displayed app, just update its Play/Pause icon
            if (sender == current)
            {
                UpdatePlayPauseIcon(sender, showIfPlaying: true);
            }
        }

        private void UpdateSong(GlobalSystemMediaTransportControlsSession? newSession)
        {
            lock (_sessionsLock)
            {
                if (newSession == _currentSession) return;

                // If we are already listening to a session, unsubscribe to prevent duplicate events
                if (_currentSession != null)
                {
                    _currentSession.MediaPropertiesChanged -= Session_MediaPropertiesChanged;
                }

                _currentSession = newSession;

                // Subscribe to the new session
                if (_currentSession != null)
                {
                    _currentSession.MediaPropertiesChanged += Session_MediaPropertiesChanged;
                }

            }

            if (newSession != null)
            {
                _ = RefreshUIAsync(newSession);
                UpdatePlayPauseIcon(newSession);
            }
        }

        private void UpdatePlayPauseIcon(GlobalSystemMediaTransportControlsSession session, bool showIfPlaying = false)
        {
            //Check that we aren't closing the app before trying to add changes to the dispatcher
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;

            var playbackInfo = session.GetPlaybackInfo();
            bool isPlaying = playbackInfo?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

            if (session != GetCurrentSession()) return;

            _ = Dispatcher.InvokeAsync(() =>
            {
                if (session != GetCurrentSession()) return;
                PlayPauseIcon.Data = isPlaying ? _pauseIcon : _playIcon;
                //Nudge the pause icon to keep it centered, with the optical trick to center the play icon
                PlayPauseIcon.Margin = isPlaying ? new Thickness(0) : new Thickness(2, 0, 0, 0);
                if (showIfPlaying && isPlaying)
                {
                    ShowWidget();

                }
            });
        }

        private async void Session_MediaPropertiesChanged(GlobalSystemMediaTransportControlsSession sender, MediaPropertiesChangedEventArgs args)
        {
            // Windows fires this on a background thread, so we pass it to our Refresh method
            if (sender == GetCurrentSession())
            {
                await RefreshUIAsync(sender);
            }
        }

        private async Task RefreshUIAsync(GlobalSystemMediaTransportControlsSession session)
        {
            try
            {
                if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;

                var properties = await session.TryGetMediaPropertiesAsync();
                if (properties == null) return;

                BitmapImage? albumArtImage = null;

                if (properties.Thumbnail != null)
                {
                    using var winrtStream = await properties.Thumbnail.OpenReadAsync();
                    using var netStream = winrtStream.AsStream();

                    var bitmap = new BitmapImage();
                    bitmap.BeginInit();
                    bitmap.CacheOption = BitmapCacheOption.OnLoad;
                    bitmap.DecodePixelWidth = 112;
                    bitmap.StreamSource = netStream;
                    bitmap.EndInit();
                    bitmap.Freeze();
                    albumArtImage = bitmap;
                }

                if (session != GetCurrentSession()) return;

                await Dispatcher.InvokeAsync(() =>
                {
                    if (session != GetCurrentSession()) return;

                    TitleText.Text = properties.Title;
                    ArtistText.Text = properties.Artist;
                    AlbumArt.Source = albumArtImage;
                    ShowWidget();
                });
            }
            catch
            {
                // Ignore transient errors if the media session closes or provides invalid thumbnail bytes
            }
        }

        private async void BtnPrev_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var session = GetCurrentSession();
                if (session != null)
                {
                    await session.TrySkipPreviousAsync();
                }
            }
            catch { }
        }

        private async void BtnPlayPause_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var session = GetCurrentSession();
                if (session != null)
                {
                    await session.TryTogglePlayPauseAsync();
                }
            }
            catch { }
        }

        private async void BtnNext_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var session = GetCurrentSession();
                if (session != null)
                {
                    await session.TrySkipNextAsync();
                }
            }
            catch { }
        }

        private void HideFromAltTab()
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            //check if we are running on x64 or x32
            if (IntPtr.Size == 8)
            {
                long exStyle = GetWindowLongPtr64(hwnd, GWL_EXSTYLE).ToInt64();
                SetWindowLongPtr64(hwnd, GWL_EXSTYLE, new IntPtr(exStyle | WS_EX_TOOLWINDOW));
            }
            else
            {
                int exStyle = GetWindowLong32(hwnd, GWL_EXSTYLE);
                SetWindowLong32(hwnd, GWL_EXSTYLE, exStyle | (int)WS_EX_TOOLWINDOW);
            }
        }

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            if (!_allowClose)
            {
                e.Cancel = true;
                return;
            }

            base.OnClosing(e);
        }

        protected override void OnClosed(EventArgs e)
        {
            _hideTimer.Stop();

            if (System.Windows.Application.Current != null)
            {
                System.Windows.Application.Current.SessionEnding -= App_SessionEnding;
            }

            if (_sessionManager != null)
            {
                _sessionManager.SessionsChanged -= SessionManager_SessionsChanged;
                _sessionManager.CurrentSessionChanged -= SessionManager_CurrentSessionChanged;
            }

            lock (_sessionsLock)
            {
                if (_currentSession != null)
                {
                    _currentSession.MediaPropertiesChanged -= Session_MediaPropertiesChanged;
                    _currentSession = null;
                }

                foreach (var session in _allSessions)
                {
                    session.PlaybackInfoChanged -= AnySession_PlaybackInfoChanged;
                }
                _allSessions.Clear();
            }

            if (_trayIcon != null)
            {
                _trayIcon.Visible = false;
                var menu = _trayIcon.ContextMenuStrip;
                var icon = _trayIcon.Icon;
                _trayIcon.ContextMenuStrip = null;
                _trayIcon.Icon = null;
                _trayIcon.Dispose();
                menu?.Dispose();
                icon?.Dispose();
            }

            base.OnClosed(e);
        }
    }
}