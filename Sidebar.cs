using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using Forms = System.Windows.Forms;

namespace DesktopShelf
{
    internal sealed partial class Sidebar : Window
    {
        private const double PanelWidth = 346;
        private const double HandleWidth = 28;
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunName = "DesktopShelf";

        private readonly Grid root;
        private readonly TranslateTransform slider = new TranslateTransform(PanelWidth, 0);
        private readonly Button handle, clearSearch;
        private readonly Border panel;
        private readonly ListBox items;
        private readonly TextBox search;
        private readonly TextBlock searchHint, emptyMessage, status;
        private readonly MenuItem visibilityOption, startupOption;
        private readonly Forms.NotifyIcon tray;
        private readonly Forms.ToolStripMenuItem trayVisibility, trayStartup;
        private readonly DispatcherTimer refreshTimer, hoverTimer, leaveTimer;
        private readonly bool hideAtStartup;
        private List<DesktopItem> allItems = new List<DesktopItem>();
        private bool expanded, sliding, loading, loaded, initialRead, restoreIcons, closing, moveWindow;
        private int pointerOutsideTicks, displayRefreshRate = 60;
        private IntPtr windowHandle;
        private int windowLeft, windowTop, expandedLeft, collapsedLeft, slideVersion;
        private string readError, actionError;

        public Sidebar(bool hideAtStartup)
        {
            this.hideAtStartup = hideAtStartup;
            Title = "桌面侧栏";
            Width = PanelWidth + HandleWidth;
            Height = 710;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ShowInTaskbar = false;
            ShowActivated = false;
            Topmost = true;

            using (Stream layout = Assembly.GetExecutingAssembly().GetManifestResourceStream("DesktopShelf.Sidebar.xaml"))
                root = (Grid)XamlReader.Load(layout);
            Content = root;
            Find<Grid>("Slider").RenderTransform = slider;
            handle = Find<Button>("Handle");
            panel = Find<Border>("Panel");
            search = Find<TextBox>("Search");
            searchHint = Find<TextBlock>("SearchHint");
            clearSearch = Find<Button>("ClearSearch");
            items = Find<ListBox>("Items");
            emptyMessage = Find<TextBlock>("EmptyMessage");
            status = Find<TextBlock>("Status");
            panel.Visibility = Visibility.Hidden;

            hoverTimer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(65) };
            hoverTimer.Tick += (sender, args) =>
            {
                hoverTimer.Stop();
                if (!expanded && !sliding && handle.IsMouseOver)
                    SetExpanded(true, focusSearch: false);
            };
            handle.MouseEnter += (sender, args) =>
            {
                if (!expanded && !sliding)
                    hoverTimer.Start();
            };
            handle.MouseLeave += (sender, args) => hoverTimer.Stop();
            handle.Click += (sender, args) => SetExpanded(!expanded);
            search.TextChanged += (sender, args) => ApplySearch();
            clearSearch.Click += (sender, args) => { search.Clear(); search.Focus(); };
            Find<Button>("Refresh").Click += (sender, args) => Refresh();
            items.MouseDoubleClick += OpenClickedItem;
            PreviewKeyDown += HandleKey;

            var settings = Find<Button>("Settings");
            var settingsMenu = new ContextMenu { PlacementTarget = settings, Placement = PlacementMode.Bottom };
            settings.ContextMenu = settingsMenu;
            leaveTimer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(45) };
            leaveTimer.Tick += (sender, args) =>
            {
                // The settings popup captures the mouse, so use the cursor's screen position.
                var cursor = Forms.Cursor.Position;
                var pointer = new Point(cursor.X, cursor.Y);
                if (choosingItem || draggingItem || ContainsPointer(panel, pointer) || ContainsPointer(handle, pointer)
                    || openMenus.Any(menu => menu.IsOpen && ContainsPointer(menu, pointer))
                    || (restoreMenu.IsSubmenuOpen && restoreMenu.Items.OfType<MenuItem>()
                        .Any(option => ContainsPointer(option, pointer))))
                    pointerOutsideTicks = 0;
                else if (++pointerOutsideTicks == 3)
                    SetExpanded(false);
            };
            visibilityOption = new MenuItem();
            visibilityOption.Click += (sender, args) => ToggleIcons();
            startupOption = new MenuItem();
            startupOption.Click += (sender, args) => ToggleStartup();
            var exitOption = new MenuItem { Header = "退出侧栏" };
            exitOption.Click += (sender, args) => Close();
            settings.ContextMenu.Items.Add(visibilityOption);
            settings.ContextMenu.Items.Add(startupOption);
            settings.ContextMenu.Items.Add(new Separator());
            settings.ContextMenu.Items.Add(exitOption);
            settings.Click += (sender, args) => { UpdateOptions(); settings.ContextMenu.IsOpen = true; };
            ConfigureCustomization(settingsMenu);

            var trayMenu = new Forms.ContextMenuStrip();
            trayMenu.Items.Add("展开 / 收起侧栏", null, (sender, args) => SetExpanded(!expanded));
            trayVisibility = (Forms.ToolStripMenuItem)trayMenu.Items.Add("", null, (sender, args) => ToggleIcons());
            trayStartup = (Forms.ToolStripMenuItem)trayMenu.Items.Add("登录时启动", null, (sender, args) => ToggleStartup());
            trayMenu.Items.Add(new Forms.ToolStripSeparator());
            trayMenu.Items.Add("退出侧栏", null, (sender, args) => Close());
            trayMenu.Opening += (sender, args) => UpdateOptions();
            tray = new Forms.NotifyIcon
            {
                Icon = System.Drawing.SystemIcons.Application,
                Text = Title,
                Visible = true,
                ContextMenuStrip = trayMenu
            };
            tray.MouseClick += (sender, args) =>
            {
                if (args.Button == Forms.MouseButtons.Left)
                    SetExpanded(!expanded);
            };

            refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            refreshTimer.Tick += (sender, args) => Refresh();
            SourceInitialized += (sender, args) => Position();
            Loaded += (sender, args) => Refresh();
            SystemEvents.DisplaySettingsChanged += DisplayChanged;
            SystemEvents.UserPreferenceChanged += DesktopPreferencesChanged;
        }

        private T Find<T>(string name) where T : FrameworkElement
        {
            return (T)root.FindName(name);
        }

        private static bool ContainsPointer(FrameworkElement element, Point pointer)
        {
            return element.IsVisible && PresentationSource.FromVisual(element) != null
                && new Rect(element.RenderSize).Contains(element.PointFromScreen(pointer));
        }

        private void DesktopPreferencesChanged(object sender, UserPreferenceChangedEventArgs args)
        {
            if (args.Category == UserPreferenceCategory.Desktop)
                DisplayChanged(sender, args);
        }

        private void DisplayChanged(object sender, EventArgs args)
        {
            Dispatcher.BeginInvoke(new Action(Position));
        }

        private void Position()
        {
            if (closing)
                return;
            var source = (HwndSource)PresentationSource.FromVisual(this);
            if (source == null)
                return;
            var screen = Forms.Screen.PrimaryScreen;
            var mode = new DisplayMode { Size = (ushort)Marshal.SizeOf(typeof(DisplayMode)) };
            displayRefreshRate = EnumDisplaySettings(screen.DeviceName, -1, ref mode) && mode.Frequency > 1
                ? mode.Frequency
                : 60;
            var area = screen.WorkingArea;
            double scale = source.CompositionTarget.TransformToDevice.M11;
            Width = Math.Min(PanelWidth + HandleWidth, area.Width / scale);
            Height = Math.Min(710, (area.Height - 12.0) / scale);
            // On one display, moving the composited window avoids repainting the panel for each frame.
            moveWindow = Forms.Screen.AllScreens.Length == 1;
            windowHandle = source.Handle;
            expandedLeft = area.Right - (int)Math.Round(Width * scale);
            collapsedLeft = area.Right - (int)Math.Round(HandleWidth * scale);
            windowTop = area.Top + (int)Math.Round((area.Height - Height * scale) / 2);
            windowLeft = moveWindow && !expanded ? collapsedLeft : expandedLeft;
            Interlocked.Increment(ref slideVersion);
            slider.BeginAnimation(TranslateTransform.XProperty, null);
            slider.X = moveWindow || expanded ? 0 : Width - HandleWidth;
            SetWindowPos(windowHandle, IntPtr.Zero, windowLeft, windowTop, (int)Math.Round(Width * scale),
                (int)Math.Round(Height * scale), 0x0010 | 0x0004);
            if (sliding)
                FinishSlide(expanded);
        }

        public void SetExpanded(bool open, bool focusSearch = true)
        {
            if (expanded == open || closing)
                return;
            hoverTimer.Stop();
            leaveTimer.Stop();
            pointerOutsideTicks = 0;
            expanded = open;
            bool animate = SystemParameters.ClientAreaAnimation;
            sliding = animate;
            int version = Interlocked.Increment(ref slideVersion);
            if (!open)
            {
                refreshTimer.Stop();
                foreach (var menu in openMenus)
                    if (menu.IsOpen)
                        menu.IsOpen = false;
            }
            else
            {
                panel.Visibility = Visibility.Visible;
                if (focusSearch)
                {
                    Activate();
                    search.Focus();
                }
                leaveTimer.Start();
            }
            string label = open ? "收起桌面侧栏" : "展开桌面侧栏";
            handle.Content = open ? "\uE76C" : "\uE76B";
            handle.ToolTip = open ? label : "悬停展开桌面侧栏";
            AutomationProperties.SetName(handle, label);
            int duration = open ? 245 : 230;
            if (moveWindow)
            {
                int targetLeft = open ? expandedLeft : collapsedLeft;
                if (animate)
                    AnimateWindowTo(targetLeft, duration, version);
                else
                {
                    MoveWindowTo(targetLeft);
                    FinishSlide(open);
                }
                return;
            }
            double target = open ? 0 : Width - HandleWidth;
            double current = slider.X;
            slider.BeginAnimation(TranslateTransform.XProperty, null);
            slider.X = target;
            if (!animate)
            {
                FinishSlide(open);
                return;
            }
            var slide = new DoubleAnimation(current, target, TimeSpan.FromMilliseconds(duration))
            {
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
                FillBehavior = FillBehavior.Stop
            };
            Timeline.SetDesiredFrameRate(slide, displayRefreshRate);
            slide.Completed += (sender, args) =>
            {
                if (slideVersion == version)
                    FinishSlide(open);
            };
            slider.BeginAnimation(TranslateTransform.XProperty, slide, HandoffBehavior.SnapshotAndReplace);
        }

        private void AnimateWindowTo(int target, int duration, int version)
        {
            int start = windowLeft;
            int rate = displayRefreshRate;
            var animation = new Thread(() =>
            {
                using (var timer = CreateWaitableTimerEx(IntPtr.Zero, null, 0x00000002, 0x00100002))
                {
                    // Align the first timer interval with a composition refresh.
                    DwmFlush();
                    var elapsed = Stopwatch.StartNew();
                    double frameTicks = Stopwatch.Frequency / (double)rate;
                    double nextFrame = frameTicks;
                    while (Volatile.Read(ref slideVersion) == version)
                    {
                        long delay = (long)((nextFrame - elapsed.ElapsedTicks) * TimeSpan.TicksPerSecond / Stopwatch.Frequency);
                        if (delay > 0)
                        {
                            long dueTime = -delay;
                            if (!timer.IsInvalid && SetWaitableTimer(timer, ref dueTime, 0, IntPtr.Zero, IntPtr.Zero, false))
                                WaitForSingleObject(timer, 100);
                            else if (DwmFlush() != 0)
                                Thread.Sleep(Math.Max(1, 1000 / rate));
                        }
                        long now = elapsed.ElapsedTicks;
                        double fraction = Math.Min(now * 1000.0 / Stopwatch.Frequency / duration, 1);
                        double eased = (1 - Math.Cos(Math.PI * fraction)) / 2;
                        int left = start + (int)Math.Round((target - start) * eased);
                        nextFrame = (Math.Floor(now / frameTicks) + 1) * frameTicks;
                        try
                        {
                            Dispatcher.Invoke(DispatcherPriority.Render, new Action(() =>
                            {
                                if (slideVersion != version)
                                    return;
                                MoveWindowTo(left);
                                if (fraction >= 1)
                                    FinishSlide(expanded);
                            }));
                        }
                        catch (OperationCanceledException) { return; }
                        if (fraction >= 1)
                            return;
                    }
                }
            }) { IsBackground = true, Name = "桌面侧栏滑动" };
            animation.Start();
        }

        private void MoveWindowTo(int left)
        {
            if (windowLeft == left)
                return;
            SetWindowPos(windowHandle, IntPtr.Zero, left, windowTop, 0, 0, 0x0010 | 0x0004 | 0x0001);
            windowLeft = left;
        }

        private void FinishSlide(bool open)
        {
            if (closing || expanded != open)
                return;
            sliding = false;
            if (open)
            {
                Refresh();
                refreshTimer.Start();
            }
            else
                panel.Visibility = Visibility.Hidden;
        }

        private void Refresh()
        {
            if (loading || closing)
                return;
            loading = true;
            readError = null;
            UpdateStatus();
            var unresolved = shelfLayout.Added.Where(item => item.Id == null).Select(item => item.Path).ToList();
            var reader = new Thread(() =>
            {
                List<DesktopItem> result = null;
                string error = null;
                try { result = ShellDesktop.ReadItems(); }
                catch (Exception ex) { error = ex.Message; }
                var resolved = new List<DesktopItem>();
                foreach (string path in unresolved)
                {
                    try { resolved.Add(ShellDesktop.ReadPath(path)); }
                    catch (Exception) { /* A missing program remains removable from the sidebar. */ }
                }
                Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => FinishRefresh(result, resolved, error)));
            }) { IsBackground = true, Name = "读取 Windows 桌面" };
            reader.SetApartmentState(ApartmentState.STA);
            reader.Start();
        }

        private void FinishRefresh(List<DesktopItem> result, List<DesktopItem> resolved, string error)
        {
            if (closing)
                return;
            loading = false;
            readError = error;
            foreach (var item in resolved)
            {
                int index = shelfLayout.Added.FindIndex(existing => existing.Id == null
                    && ShelfLayout.PathComparer.Equals(existing.Path, item.Path));
                if (index >= 0)
                    shelfLayout.Added[index] = item;
            }
            if (result != null)
            {
                desktopItems = result;
                loaded = true;
                if (!initialRead && hideAtStartup && ShellDesktop.IconsVisible().HasValue)
                {
                    initialRead = true;
                    if (ShellDesktop.IconsVisible() == true)
                        SetIconsVisible(false);
                }
            }
            RebuildItems();
        }

        private void ApplySearch()
        {
            var query = search.Text.Trim();
            searchHint.Visibility = search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            clearSearch.Visibility = search.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            var selected = items.SelectedItem as DesktopItem;
            var matching = allItems.Where(item =>
                item.Name.IndexOf(query, StringComparison.CurrentCultureIgnoreCase) >= 0).ToList();
            items.ItemsSource = matching;
            if (selected != null)
                items.SelectedItem = matching.FirstOrDefault(item => ShelfLayout.PathComparer.Equals(item.Path, selected.Path));
            UpdateStatus();
        }

        private void UpdateStatus()
        {
            emptyMessage.Visibility = items.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            emptyMessage.Text = !loaded
                ? (loading ? "正在读取桌面…" : "无法读取桌面，请刷新重试")
                : (allItems.Count == 0 ? "侧栏暂无项目" : "未找到匹配的项目");
            string count = (items.Items.Count == allItems.Count)
                ? allItems.Count + " 个项目"
                : items.Items.Count + " / " + allItems.Count + " 个项目";
            status.Text = actionError ?? (readError == null ? (loaded ? count : "") : "读取桌面失败，请重试");
            status.ToolTip = actionError ?? readError;
        }

        private void HandleKey(object sender, KeyEventArgs args)
        {
            if (args.Key == Key.Escape && expanded)
                SetExpanded(false);
            else if (args.Key == Key.F5)
                Refresh();
            else if (args.Key == Key.Enter && (search.IsKeyboardFocusWithin || items.IsKeyboardFocusWithin))
                OpenItem((items.SelectedItem ?? items.Items.Cast<object>().FirstOrDefault()) as DesktopItem);
            else
                return;
            args.Handled = true;
        }

        private void OpenClickedItem(object sender, MouseButtonEventArgs args)
        {
            var row = ItemRow(args.OriginalSource);
            if (row != null)
                OpenItem(row.Content as DesktopItem);
        }

        private void OpenItem(DesktopItem item)
        {
            if (item == null)
                return;
            try
            {
                ShellDesktop.Open(item);
                actionError = null;
                SetExpanded(false);
            }
            catch (Exception ex)
            {
                actionError = "无法打开该项目：" + ex.Message;
                UpdateStatus();
                Refresh();
            }
        }

        private void UpdateOptions()
        {
            var visible = ShellDesktop.IconsVisible();
            visibilityOption.IsEnabled = trayVisibility.Enabled = visible.HasValue && (visible == false || loaded);
            visibilityOption.Header = trayVisibility.Text = visible == false ? "显示桌面图标" : "隐藏桌面图标";
            using (var key = Registry.CurrentUser.OpenSubKey(RunKey))
                startupOption.IsChecked = trayStartup.Checked = key != null && key.GetValue(RunName) != null;
            startupOption.Header = "登录时启动";
            UpdateRestoreMenu();
        }

        private void ToggleIcons()
        {
            var visible = ShellDesktop.IconsVisible();
            if (visible.HasValue && (visible == false || loaded))
                SetIconsVisible(!visible.Value);
        }

        private void SetIconsVisible(bool visible)
        {
            try
            {
                if (!ShellDesktop.SetIconsVisible(visible))
                    throw new InvalidOperationException("Windows 桌面未确认更改");
                restoreIcons = !visible;
                actionError = null;
            }
            catch (Exception ex)
            {
                actionError = "无法更改桌面图标显示状态：" + ex.Message;
                if (!expanded)
                    tray.ShowBalloonTip(3500, Title, actionError, Forms.ToolTipIcon.Warning);
            }
            UpdateStatus();
        }

        private void ToggleStartup()
        {
            try
            {
                using (var key = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (key.GetValue(RunName) == null)
                        key.SetValue(RunName, "\"" + Assembly.GetExecutingAssembly().Location + "\"");
                    else
                        key.DeleteValue(RunName, false);
                }
                actionError = null;
                UpdateOptions();
            }
            catch (Exception ex)
            {
                actionError = "无法更改登录启动：" + ex.Message;
                if (!expanded)
                    tray.ShowBalloonTip(3500, Title, actionError, Forms.ToolTipIcon.Warning);
            }
            UpdateStatus();
        }

        protected override void OnClosed(EventArgs args)
        {
            closing = true;
            Interlocked.Increment(ref slideVersion);
            hoverTimer.Stop();
            leaveTimer.Stop();
            refreshTimer.Stop();
            SystemEvents.DisplaySettingsChanged -= DisplayChanged;
            SystemEvents.UserPreferenceChanged -= DesktopPreferencesChanged;
            if (restoreIcons)
            {
                try
                {
                    if (!ShellDesktop.SetIconsVisible(true))
                        throw new InvalidOperationException();
                }
                catch (Exception)
                {
                    MessageBox.Show("可在桌面右键菜单中选择「查看 → 显示桌面图标」。", Title,
                        MessageBoxButton.OK, MessageBoxImage.Information);
                }
            }
            tray.Visible = false;
            tray.ContextMenuStrip.Dispose();
            tray.Dispose();
            base.OnClosed(args);
        }

        [StructLayout(LayoutKind.Explicit, Size = 220)]
        private struct DisplayMode
        {
            // Only the size and refresh rate fields of DEVMODEW are needed.
            [FieldOffset(68)] public ushort Size;
            [FieldOffset(184)] public int Frequency;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern SafeWaitHandle CreateWaitableTimerEx(IntPtr attributes, string name, uint flags, uint access);
        [DllImport("kernel32.dll")]
        private static extern bool SetWaitableTimer(SafeWaitHandle timer, ref long dueTime, int period,
            IntPtr completion, IntPtr state, bool resume);
        [DllImport("kernel32.dll")]
        private static extern uint WaitForSingleObject(SafeWaitHandle handle, uint milliseconds);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool EnumDisplaySettings(string device, int mode, ref DisplayMode settings);
        [DllImport("dwmapi.dll")]
        private static extern int DwmFlush();
        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    }
}
