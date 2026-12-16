using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Drilling.Common.Log;
using System.IO;
using Drilling.UI.Popup;

namespace Drilling.UI;
public partial class CApp : Application
{
    private const uint MonitorDefaultToNearest = 0x00000002;
    private readonly DispatcherTimer _monitorFitTimer;
    private readonly HashSet<Window> _focusTrackedWindows = [];
    private Window? _lastActiveWindow;
    private bool _isFittingMainWindow;
    private CRootView? _rootView;
    private CStartupProgress? _startup;
    public CApp()
    {
        _monitorFitTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(450)
        };
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        RegisterExceptionHandlers();
        RegisterPopupFocusRestore();
        var startup = _startup = new CStartupProgress();
        try
        {
            base.OnStartup(e);
            await startup.ShowAsync();
            startup.Begin(EN_STARTUP_STAGE.Resources, "실행 경로와 화면 리소스를 확인하고 있습니다.");
            var configRoot = CAppStartup.GetConfigRoot();
            CProgramOpenLog.UseConfigRoot(configRoot);
            CProgramOpenLog.Write("PROGRAM_OPEN", "Application startup started.");
            var window = (Window)LoadComponent(new Uri("CRootView.xaml", UriKind.Relative));
            ConfigureMainWindowBounds(window);
            MainWindow = window;
            startup.Complete(EN_STARTUP_STAGE.Resources);
            _rootView = CAppStartup.CreateRoot(configRoot, startup);
            window.DataContext = _rootView;
            await startup.MainPrepared.Task;
            if (Dispatcher.HasShutdownStarted) return;

            // @화면 [시작] 준비된 모델의 첫 레이아웃과 렌더링이 끝난 시점에만 조작을 넘긴다.
            var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnRendered(object? sender, EventArgs args) => rendered.TrySetResult();
            window.ContentRendered += OnRendered;
            window.IsHitTestVisible = false;
            window.Show();
            await rendered.Task;
            window.ContentRendered -= OnRendered;
            if (Dispatcher.HasShutdownStarted) return;
            startup.Complete(EN_STARTUP_STAGE.Main, "Main 화면 준비가 완료되었습니다.");
            // @화면 [시작] 별도 STA의 시작 창이 닫히기 전에 포커스를 넘긴다.
            // WPF의 IsActive는 각 스레드 기준이라 실제 전경 창과 다를 수 있다.
            GetPopupFocusTarget(window, null, null)?.Activate();
            await startup.FinishAsync();
            if (Dispatcher.HasShutdownStarted || !window.IsVisible) return;
            _startup = null;
            window.IsHitTestVisible = true;
            var target = GetPopupFocusTarget(window, null, null);
            if (target is not null && GetForegroundWindow() != new WindowInteropHelper(target).Handle)
                target.Activate();
            _rootView.AttachStartupAlarm(window);
            _rootView.StartProtectWindowRequestNotice(window);
            CProgramOpenLog.Write("PROGRAM_OPEN", "Main window opened.");
            if (startup.Warnings.Length > 0)
                CRecipeConfirmDialog.ShowWarning("프로그램 초기화 확인", $"운전 전 다음 항목을 확인해 주세요.\n\n{startup.Warnings}\n\n로그: {CProgramOpenLog.LogPath}", window);
        }
        catch (Exception exception)
        {
            _startup?.RecordResult(exception);
            CProgramOpenLog.Write("PROGRAM_OPEN_FAILED", exception);
            var reason = exception is IOException && (exception.HResult & 0xFFFF) is 32 or 33
                ? $"다른 프로그램이 사용 중인 파일을 닫아 주세요.\n{exception.Message}" : exception.Message;
            var message = $"{startup.CurrentName} 단계에서 문제가 발생했습니다.\n\n{reason}\n\n문제를 해결한 후 프로그램을 다시 실행해 주세요.\n로그: {CProgramOpenLog.LogPath}";
            try
            {
                CRecipeConfirmDialog.ShowStartupFailure(message, startup.Close);
            }
            catch (Exception dialogError)
            {
                startup.Close();
                CProgramOpenLog.Write("STARTUP_DIALOG_FAILED", dialogError);
                MessageBox.Show(message, "프로그램 초기화 실패", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            Shutdown(-1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _startup?.Close();
        _rootView?.StopAutomationStatusAcquisition();
        base.OnExit(e);
    }

    private void RegisterPopupFocusRestore() => EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
        new RoutedEventHandler((sender, args) =>
        {
            if (sender is Window window && window.Dispatcher == Dispatcher && ReferenceEquals(window, args.OriginalSource))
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
    private static extern IntPtr GetForegroundWindow();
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
