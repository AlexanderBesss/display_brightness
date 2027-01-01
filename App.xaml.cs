using System.Runtime.InteropServices;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using DisplayBrightness.Services;
using DisplayBrightness.Utilities;
using DisplayBrightness.ViewModels;

namespace DisplayBrightness;

public partial class App : System.Windows.Application
{
    private const string StartupArgument = "--startup";

    private const long LogSoftLimitBytes = 256 * 1024;
    private NativeTrayIcon? _trayIcon;
    private System.Windows.Controls.ContextMenu? _trayMenu;
    private System.Windows.Rect? _trayMenuScreenBounds;
    private MainWindow? _mainWindow;
    private bool _isExiting;
    private int _sessionEndingHandled;
    private int _pendingWheelSteps;
    private int _isWheelUpdateQueued;
    private DispatcherTimer? _displayRefreshTimer;

    private void App_OnStartup(object sender, StartupEventArgs e)
    {
        RegisterGlobalExceptionHandlers();
        SessionEnding += HandleSessionEnding;
        AppLog.Session(
            $"Brightness started (pid {Environment.ProcessId}, exe {Environment.ProcessPath}, " +
            $"log {AppLog.LogFilePath})");
        LogStartupEvent($"startup args=[{string.Join(' ', e.Args)}]");
        AppLog.Info($"startup args=[{string.Join(' ', e.Args)}]");
        Exit += (_, _) =>
        {
            LogStartupEvent("Application.Exit");
            AppLog.Session("application exit");
        };
        try
        {
            bool startHidden = e.Args.Any(argument => string.Equals(
                argument,
                StartupArgument,
                StringComparison.OrdinalIgnoreCase));
            StartApp(startHidden);
            LogStartupEvent($"StartApp completed (startHidden={startHidden})");
            AppLog.Info($"startup complete (startHidden={startHidden})");
        }
        catch (Exception ex)
        {
            AppLog.Error("startup failed", ex);
            WriteStartupError(ex);
            System.Windows.MessageBox.Show($"Failed to start Brightness:\n\n{ex.Message}",
                "Brightness — Startup Error", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown();
        }
    }

    // Log only: default crash behaviour is unchanged, so that failures reaching the top
    // of the dispatcher, a background thread, or an unawaited task leave a brightness.log trace.
    // One exception is fatal instead: the WPF telemetry fault (see HandleSessionEnding).
    private void RegisterGlobalExceptionHandlers()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            AppLog.Error("unhandled dispatcher exception", args.Exception);
            // The fault is only reachable from Application.CriticalShutdown, so the app was
            // already exiting; quit with a success code instead of letting WER pop a
            // "Hidden Window: Brightness.exe - Application Error" (0xe0434352) dialog.
            // Application.Shutdown would re-enter the faulting telemetry, so exit directly.
            if (args.Exception is System.IO.FileNotFoundException &&
                args.Exception.StackTrace?.Contains(
                    "System.Windows.Application.CriticalShutdown", StringComparison.Ordinal) == true)
            {
                AppLog.Error("wpf telemetry shutdown fault; exiting without crash dialog");
                Environment.Exit(0);
            }
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            // ExceptionObject is not always an Exception; log its text instead of losing it to a cast.
            if (args.ExceptionObject is Exception exception)
                AppLog.Error("unhandled runtime exception", exception);
            else
                AppLog.Error($"unhandled runtime object: {args.ExceptionObject}");
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
            AppLog.Error("unobserved task exception", args.Exception);
    }

    // WPF fault (still unfixed through net10.0): Application.CriticalShutdown calls
    // ControlsTraceLogger.LogUsedControlsDetails() before setting IsShuttingDown, and it
    // intermittently throws FileNotFoundException — seen 2026-10-27 in brightness.log. On
    // WM_QUERYENDSESSION that escapes the message pump as raw 0xe0434352, so shutdown shows a
    // crash dialog instead of the app closing quietly. SessionEnding fires earlier in the same
    // WmQueryEndSession call, so clean up and exit the process there, never reaching the fault.
    private void HandleSessionEnding(object sender, SessionEndingCancelEventArgs e)
    {
        if (Interlocked.Exchange(ref _sessionEndingHandled, 1) != 0)
            return;

        _isExiting = true;
        AppLog.Info($"session ending ({e.ReasonSessionEnding}); exiting before wpf shutdown fault");
        CleanupForExit();
        Environment.Exit(0);
    }

    private static void LogStartupEvent(string message) =>
        AppendToLog("startup-trace.log", $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}");

    private static void WriteStartupError(Exception exception) =>
        AppendToLog(
            "startup-error.log",
            $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {exception.GetType().Name}: {exception.Message}" +
            $"{Environment.NewLine}{exception.StackTrace}{Environment.NewLine}{Environment.NewLine}");

    // Both logs live under %APPDATA%, which a Low-integrity process cannot write — one of the
    // cases they exist to record; the failed write is quiet, leaving the UI as the only signal.
    private static void AppendToLog(string fileName, string text)
    {
        try
        {
            string directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Brightness");
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, fileName);
            if (File.Exists(path) && new FileInfo(path).Length > LogSoftLimitBytes)
                File.WriteAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} log trimmed{Environment.NewLine}");
            File.AppendAllText(path, text + Environment.NewLine);
        }
        catch
        {
            // Diagnostics must never interfere with startup.
        }
    }

    private void StartApp(bool startHidden)
    {
        _mainWindow = new MainWindow();
        MainWindow = _mainWindow;

        var viewModel = (MainWindowViewModel)_mainWindow.DataContext;

        // The shell can refuse the icon, for example when it cannot open this process to
        // copy the icon handle; that costs the tray affordance only, so the window stays.
        bool trayAvailable;
        try
        {
            _trayIcon = new NativeTrayIcon(
                TrayBrightnessIcon.Create(viewModel.PrimaryBrightness),
                GetTrayText(viewModel.PrimaryBrightness));
            trayAvailable = true;
        }
        catch (Exception ex)
        {
            LogStartupEvent($"tray icon unavailable: {ex.GetType().Name}: {ex.Message}");
            AppLog.Error("tray icon unavailable; window stays on screen", ex);
            trayAvailable = false;
            startHidden = false;
        }

        if (trayAvailable)
        {
            NativeTrayIcon tray = _trayIcon!;
            tray.MouseWheel += detents =>
                QueueBrightnessAdjustment(viewModel, detents);
            tray.IsWheelEnabled = viewModel.CanAdjustBrightness;
            tray.DisplayConfigurationChanged += () => AsyncHelper.FireAndForget(
                () => viewModel.HandleDisplayChangeAsync(), "display configuration change");
            tray.MouseButtonDown += OnTrayMouseButtonDown;
        }

        _displayRefreshTimer = new DispatcherTimer(
            TimeSpan.FromSeconds(30), DispatcherPriority.Background,
            (_, _) => AsyncHelper.FireAndForget(() => viewModel.RefreshIfStaleAsync(), "background display recovery"),
            Dispatcher);
        _displayRefreshTimer.Start();

        viewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MainWindowViewModel.PrimaryBrightness))
                UpdateTrayIcon(viewModel.PrimaryBrightness);
            else if (args.PropertyName == nameof(MainWindowViewModel.CanAdjustBrightness) &&
                     _trayIcon != null)
                _trayIcon.IsWheelEnabled = viewModel.CanAdjustBrightness;
        };

        _trayMenu = CreateTrayMenu();

        _mainWindow.Deactivated += (_, _) =>
        {
            // Clicking the tray icon can briefly hand activation back to Explorer, so a
            // transient deactivation must not hide the popup: the guard stays synchronous.
            if (_trayIcon?.IsPointOverIcon(
                    System.Windows.Forms.Cursor.Position) == true ||
                _trayMenu?.IsOpen == true)
            {
                return;
            }

            Dispatcher.InvokeAsync(
                HideMainWindowIfInactive,
                DispatcherPriority.Background);
        };

        if (trayAvailable)
        {
            NativeTrayIcon tray = _trayIcon!;
            tray.LeftClick += anchorPoint =>
            {
                if (_trayMenu != null)
                    _trayMenu.IsOpen = false;

                ToggleMainWindow(anchorPoint);
            };
            tray.RightClick += ShowTrayMenu;
        }

        _mainWindow.Closing += (_, e) =>
        {
            if (!_isExiting && _trayIcon != null)
            {
                e.Cancel = true;
                _mainWindow!.Hide();
            }
        };

        _mainWindow.Closed += (_, _) =>
        {
            if (_isExiting || _trayIcon == null)
                Shutdown();
        };

        if (!startHidden)
            ShowMainWindow();
    }

    private void ShowMainWindow()
    {
        _mainWindow?.ShowInBottomRight(GetInitialTrayPoint());
    }

    private void ToggleMainWindow(System.Drawing.Point anchorPoint)
    {
        if (_mainWindow == null)
            return;

        if (_mainWindow.IsVisible)
        {
            _mainWindow.Hide();
            return;
        }

        _mainWindow.ShowInBottomRight(anchorPoint);

        if (_mainWindow.DataContext is MainWindowViewModel viewModel)
        {
            AsyncHelper.FireAndForget(
                () => viewModel.RefreshIfStaleAsync(forceWhenUnavailable: true),
                "tray display refresh");
        }
    }

    private static System.Drawing.Point GetInitialTrayPoint()
    {
        var taskbar = FindWindow("Shell_TrayWnd", null);
        if (taskbar != IntPtr.Zero && GetWindowRect(taskbar, out var rect))
        {
            var horizontal = rect.Right - rect.Left >= rect.Bottom - rect.Top;
            return horizontal
                ? new System.Drawing.Point(rect.Right - 24, rect.Top + (rect.Bottom - rect.Top) / 2)
                : new System.Drawing.Point(rect.Left + (rect.Right - rect.Left) / 2, rect.Bottom - 24);
        }

        var workArea = System.Windows.Forms.Screen.PrimaryScreen?.WorkingArea
            ?? System.Windows.Forms.SystemInformation.WorkingArea;
        return new System.Drawing.Point(workArea.Right - 24, workArea.Bottom - 1);
    }

    private void UpdateTrayIcon(int? primaryBrightness)
    {
        if (_trayIcon == null)
            return;

        try
        {
            _trayIcon.Update(
                TrayBrightnessIcon.Create(primaryBrightness),
                GetTrayText(primaryBrightness));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to update tray icon: {ex.Message}");
            AppLog.Warn($"failed to update tray icon: {ex.Message}");
        }
    }

    private void QueueBrightnessAdjustment(
        MainWindowViewModel viewModel,
        int wheelDetents)
    {
        Interlocked.Add(ref _pendingWheelSteps, wheelDetents);
        if (Interlocked.CompareExchange(ref _isWheelUpdateQueued, 1, 0) != 0)
            return;

        Dispatcher.InvokeAsync(
            () => ApplyPendingBrightnessAdjustment(viewModel),
            DispatcherPriority.Background);
    }

    private void ApplyPendingBrightnessAdjustment(MainWindowViewModel viewModel)
    {
        int wheelSteps = Interlocked.Exchange(ref _pendingWheelSteps, 0);
        Interlocked.Exchange(ref _isWheelUpdateQueued, 0);

        if (wheelSteps != 0)
            AsyncHelper.FireAndForget(async () => await viewModel.AdjustPrimaryBrightnessAsync(
                wheelSteps * WheelNotch.BrightnessStep), "tray brightness adjustment");

        if (Volatile.Read(ref _pendingWheelSteps) != 0)
            QueueBrightnessAdjustment(viewModel, 0);
    }

    private static string GetTrayText(int? brightness) => brightness.HasValue
        ? $"Brightness - {brightness.Value}%"
        : "Brightness - no controllable displays";

    private System.Windows.Controls.ContextMenu CreateTrayMenu()
    {
        var exitIcon = new TextBlock
        {
            Text = "\uE7E8",
            FontFamily = new System.Windows.Media.FontFamily("Segoe Fluent Icons"),
            FontSize = 15,
            Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(255, 126, 135)),
            TextAlignment = TextAlignment.Center
        };

        var exitItem = new System.Windows.Controls.MenuItem
        {
            Header = "Exit Brightness",
            Icon = exitIcon,
            Style = (Style)FindResource("TrayMenuItemStyle")
        };
        exitItem.Click += (_, _) => ExitApplication();

        var menu = new System.Windows.Controls.ContextMenu
        {
            Placement = PlacementMode.MousePoint,
            Style = (Style)FindResource("TrayContextMenuStyle")
        };
        menu.Items.Add(exitItem);
        menu.Opened += (_, _) => CaptureTrayMenuBounds();
        menu.Closed += (_, _) =>
        {
            _trayMenuScreenBounds = null;
            HideMainWindowIfInactive();
        };
        return menu;
    }

    private void HideMainWindowIfInactive()
    {
        if (_isExiting ||
            _mainWindow?.IsVisible != true ||
            _mainWindow.IsActive ||
            _trayMenu?.IsOpen == true ||
            _mainWindow.OwnedWindows.Cast<Window>().Any(window => window.IsVisible) ||
            _trayIcon?.IsPointOverIcon(System.Windows.Forms.Cursor.Position) == true)
        {
            return;
        }

        _mainWindow.Hide();
    }

    private void ShowTrayMenu()
    {
        if (_trayMenu == null)
            return;

        _trayMenuScreenBounds = null;
        _trayMenu.IsOpen = false;
        _trayMenu.Placement = PlacementMode.MousePoint;
        _trayMenu.IsOpen = true;
    }

    // A programmatically opened ContextMenu stays open on an outside click, so dismiss
    // it on the raw-input button-down the tray sink already sees. Clicks on the icon
    // belong to the Left/RightClick handlers, and clicks inside the menu to the items.
    private void OnTrayMouseButtonDown(System.Drawing.Point point)
    {
        if (_trayMenu?.IsOpen != true || _trayMenuScreenBounds is not { } bounds)
            return;
        if (_trayIcon?.IsPointOverIcon(point) == true)
            return;
        if (bounds.Contains(new System.Windows.Point(point.X, point.Y)))
            return;

        _trayMenu.IsOpen = false;
    }

    private void CaptureTrayMenuBounds(int attempt = 0)
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (_trayMenu?.IsOpen != true)
                return;

            FrameworkElement root = _trayMenu;
            try
            {
                if (VisualTreeHelper.GetChildrenCount(_trayMenu) > 0 &&
                    VisualTreeHelper.GetChild(_trayMenu, 0) is FrameworkElement child)
                    root = child;
            }
            catch (InvalidOperationException)
            {
                // The popup is not in the visual tree yet; the retry below covers it.
            }

            if (root.RenderSize.Width <= 0 || root.RenderSize.Height <= 0)
            {
                if (attempt < 3)
                    CaptureTrayMenuBounds(attempt + 1);
                return;
            }

            try
            {
                _trayMenuScreenBounds = new System.Windows.Rect(
                    root.PointToScreen(new System.Windows.Point(0, 0)), root.RenderSize);
            }
            catch (InvalidOperationException)
            {
                // Popup torn down between the open check and the conversion.
            }
        }, DispatcherPriority.Background);
    }

    private void ExitApplication()
    {
        if (_trayMenu != null)
            _trayMenu.IsOpen = false;

        _isExiting = true;
        DisposeTrayIcon();
        _mainWindow?.Close();
    }

    private void DisposeTrayIcon()
    {
        _trayIcon?.Dispose();
        _trayIcon = null;
        _trayMenu = null;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        CleanupForExit();
        base.OnExit(e);
    }

    private void CleanupForExit()
    {
        _displayRefreshTimer?.Stop();
        (_mainWindow?.DataContext as MainWindowViewModel)?.Dispose();
        DisposeTrayIcon();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string className, string? windowName);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr windowHandle, out NativeRect rect);
}
