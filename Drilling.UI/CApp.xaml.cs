using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Drilling.Common.Log;

namespace Drilling.UI;
public partial class CApp : Application
{
    private const uint MonitorDefaultToNearest = 0x00000002;
    private readonly DispatcherTimer _monitorFitTimer;
    private readonly HashSet<Window> _focusTrackedWindows = [];
    private Window? _lastActiveWindow;
    private bool _isFittingMainWindow;
    private CRootView? _rootView;
    public CApp()
    {
        _monitorFitTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(450)
        };
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        RegisterExceptionHandlers();
        RegisterPopupFocusRestore();
        try
        {
            var configRoot = CAppStartup.GetConfigRoot();
            CProgramOpenLog.UseConfigRoot(configRoot);
            base.OnStartup(e);
            CProgramOpenLog.Write("PROGRAM_OPEN", "Application startup started.");
            var window = (Window)LoadComponent(new Uri("CRootView.xaml", UriKind.Relative));
            _rootView = CAppStartup.CreateMainViewModel(configRoot);
            window.DataContext = _rootView;
            ConfigureMainWindowBounds(window);
            MainWindow = window;
            window.Show();
            _rootView.StartProtectWindowRequestNotice(window);
            CProgramOpenLog.Write("PROGRAM_OPEN", "Main window opened.");
        }
        catch (Exception exception)
        {
            CProgramOpenLog.Write("PROGRAM_OPEN_FAILED", exception);
            MessageBox.Show($"프로그램을 시작하지 못했습니다.{Environment.NewLine}{exception.Message}{Environment.NewLine}{Environment.NewLine}로그: {CProgramOpenLog.LogPath}", "Laser Drilling", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(-1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _rootView?.StopAutomationStatusAcquisition();
        base.OnExit(e);
    }

    private void RegisterPopupFocusRestore() => EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
        new RoutedEventHandler((sender, args) =>
        {
            if (sender is Window window && ReferenceEquals(window, args.OriginalSource))
                TrackWindowFocus(window);
        }));

    private void TrackWindowFocus(Window window)
    {
        if (!_focusTrackedWindows.Add(window)) return;

        Window? previous = null;
        Window? owner = null;
        var restore = false;
        void RememberActivation(object? sender, EventArgs args)
        {
            if (ReferenceEquals(_lastActiveWindow, window)) return;
            previous = _lastActiveWindow;
            _lastActiveWindow = window;
        }

        window.Activated += RememberActivation;
        if (window.IsActive) RememberActivation(window, EventArgs.Empty);
        window.Closing += (_, _) =>
        {
            restore = !ReferenceEquals(window, MainWindow) && window.IsActive;
            owner = window.Owner;
        };
        window.Closed += (_, _) =>
        {
            _focusTrackedWindows.Remove(window);
            if (ReferenceEquals(_lastActiveWindow, window)) _lastActiveWindow = null;
            if (!restore || Dispatcher.HasShutdownStarted) return;

            // ShowDialog releases the native owner after its closing sequence.
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () => RestorePopupFocus(previous, owner));
        };
    }

    private void RestorePopupFocus(Window? previous, Window? owner)
    {
        if (MainWindow is not { IsVisible: true } main || Dispatcher.HasShutdownStarted) return;

        GetPopupFocusTarget(main, previous, owner)?.Activate();
    }

    private Window? GetPopupFocusTarget(Window main, Window? previous, Window? owner)
    {
        // Keep another dialog in front when Windows has already given it focus.
        var activePopup = Windows.OfType<Window>()
            .FirstOrDefault(window => !ReferenceEquals(window, main) && window.IsActive && CanReceivePopupFocus(window));
        if (activePopup is not null) return activePopup;
        if (CanReceivePopupFocus(previous)) return previous;
        if (CanReceivePopupFocus(owner)) return owner;
        return CanReceivePopupFocus(main) ? main : null;
    }

    private static bool CanReceivePopupFocus(Window? window)
    {
        if (window is not { IsVisible: true, IsEnabled: true } || window.WindowState == WindowState.Minimized)
            return false;

        var handle = new WindowInteropHelper(window).Handle;
        return handle != IntPtr.Zero && IsWindowEnabled(handle);
    }

    private void RegisterExceptionHandlers()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            CProgramOpenLog.Write("DISPATCHER_UNHANDLED", args.Exception);
            args.Handled = true;
        };
        void HandleUnhandledException(object arg0, global::System.UnhandledExceptionEventArgs args)
        {
            var exception = args.ExceptionObject as Exception;
            CProgramOpenLog.Write("APPDOMAIN_UNHANDLED", exception?.ToString() ?? args.ExceptionObject?.ToString() ?? "Unknown unhandled exception.");
        }

        AppDomain.CurrentDomain.UnhandledException += HandleUnhandledException;
        void HandleUnobservedTaskException(object? arg0, global::System.Threading.Tasks.UnobservedTaskExceptionEventArgs args)
        {
            CProgramOpenLog.Write("TASK_UNOBSERVED", args.Exception);
        }

        TaskScheduler.UnobservedTaskException += HandleUnobservedTaskException;
    }

    private void ConfigureMainWindowBounds(Window window)
    {
        window.ResizeMode = ResizeMode.CanMinimize;
        window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        window.WindowState = WindowState.Maximized;
        _monitorFitTimer.Tick += (_, _) =>
        {
            _monitorFitTimer.Stop();
            if (Mouse.LeftButton == MouseButtonState.Pressed)
            {
                ScheduleMainWindowFit(window);
                return;
            }

            FitMainWindowToCurrentMonitor(window);
        };
        window.SourceInitialized += (_, _) => FitMainWindowToCurrentMonitor(window);
        window.LocationChanged += (_, _) => ScheduleMainWindowFit(window);
        window.StateChanged += (_, _) => ScheduleMainWindowFit(window);
    }

    private void ScheduleMainWindowFit(Window window)
    {
        if (_isFittingMainWindow || window.WindowState == WindowState.Minimized)
        {
            return;
        }

        _monitorFitTimer.Stop();
        _monitorFitTimer.Start();
    }

    private void FitMainWindowToCurrentMonitor(Window window)
    {
        if (_isFittingMainWindow || window.WindowState == WindowState.Minimized)
        {
            return;
        }

        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        var monitor = MonitorFromWindow(handle, MonitorDefaultToNearest);
        if (monitor == IntPtr.Zero)
        {
            return;
        }

        var monitorInfo = new MONITORINFO
        {
            cbSize = Marshal.SizeOf<MONITORINFO>()
        };
        if (!GetMonitorInfo(monitor, ref monitorInfo))
        {
            return;
        }

        var source = PresentationSource.FromVisual(window);
        var transform = source?.CompositionTarget?.TransformFromDevice;
        if (transform is null)
        {
            return;
        }

        var topLeft = transform.Value.Transform(new Point(monitorInfo.rcWork.Left, monitorInfo.rcWork.Top));
        var bottomRight = transform.Value.Transform(new Point(monitorInfo.rcWork.Right, monitorInfo.rcWork.Bottom));
        try
        {
            _isFittingMainWindow = true;
            window.WindowState = WindowState.Normal;
            window.Left = topLeft.X;
            window.Top = topLeft.Y;
            window.Width = Math.Max(1, bottomRight.X - topLeft.X);
            window.Height = Math.Max(1, bottomRight.Y - topLeft.Y);
            window.WindowState = WindowState.Maximized;
        }
        finally
        {
            _isFittingMainWindow = false;
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);
    [DllImport("user32.dll")]
    private static extern bool IsWindowEnabled(IntPtr hwnd);
    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }
}
