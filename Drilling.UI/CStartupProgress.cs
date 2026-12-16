using System.Diagnostics;
using System.Windows.Threading;
using Drilling.Common.Log;
using Drilling.UI.Popup;

namespace Drilling.UI;

internal enum EN_STARTUP_STAGE { Resources, Managers, Devices, Menus, Recipe, Process, Main }

internal sealed class CStartupProgress
{
    private static readonly string[] Names =
    [
        "실행 환경 및 화면 리소스 로드", "시스템 설정 로드 및 Manager 생성",
        "Interface 및 Motion 초기화 시작", "메뉴 생성", "Recipe 로드",
        "가공 데이터 구성", "Main 화면 구성"
    ];
    private readonly Stopwatch _elapsed = Stopwatch.StartNew();
    private readonly long[] _starts = new long[Names.Length];
    private readonly TaskCompletionSource _shown = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile CStartupProgressWindow? _window;
    private EN_STARTUP_STAGE _stage;
    private readonly string?[] _warnings = new string?[Names.Length];

    public TaskCompletionSource MainPrepared { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public string CurrentName => Names[(int)_stage];
    public string Warnings => string.Join(Environment.NewLine, _warnings.Where(message => message is not null));

    public Task ShowAsync()
    {
        // @화면 [시작] Main의 XAML과 메뉴를 생성하는 동안에도 진행 창은 계속 그릴 수 있어야 한다.
        var thread = new Thread(() =>
        {
            try
            {
                var window = new CStartupProgressWindow(Names);
                _window = window;
                window.ContentRendered += (_, _) => _shown.TrySetResult();
                window.Closed += (_, _) => window.Dispatcher.BeginInvokeShutdown(DispatcherPriority.Normal);
                window.Show();
                Dispatcher.Run();
            }
            catch (Exception error)
            {
                CProgramOpenLog.Write("STARTUP_WINDOW_FAILED", error);
            }
            finally
            {
                _window = null;
                _shown.TrySetResult();
                _closed.TrySetResult();
            }
        }) { Name = "Startup progress", IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return _shown.Task;
    }

    public void Begin(EN_STARTUP_STAGE stage, string detail)
    {
        _stage = stage;
        _starts[(int)stage] = Stopwatch.GetTimestamp();
        _window?.UpdateStage((int)stage, detail, false);
    }

    public void Complete(EN_STARTUP_STAGE stage, string detail = "", bool warning = false)
    {
        if (warning) _warnings[(int)stage] = $"• {Names[(int)stage]} — {detail}";
        LogStage(stage, warning ? "WARNING" : "OK", detail);
        _window?.UpdateStage((int)stage, detail, true, warning);
    }

    private void LogStage(EN_STARTUP_STAGE stage, string result, string detail)
    {
        long start = _starts[(int)stage];
        var duration = start == 0 ? _elapsed.Elapsed : Stopwatch.GetElapsedTime(start);
        CProgramOpenLog.Write("STARTUP_STAGE",
            $"Stage={stage} Result={result} DurationMs={(long)duration.TotalMilliseconds} ElapsedMs={_elapsed.ElapsedMilliseconds} {detail}".TrimEnd());
    }

    public Task FinishAsync()
    {
        RecordResult();
        Close();
        return _closed.Task;
    }

    public void RecordResult(Exception? error = null)
    {
        if (error is not null)
        {
            LogStage(_stage, "FAILED", error.Message);
            _window?.UpdateStage((int)_stage, $"{CurrentName} 실패", false, true);
        }
        string result = error is not null ? "FAILED" : Warnings.Length > 0 ? "WARNING" : "OK";
        CProgramOpenLog.Write("STARTUP_TOTAL", $"Result={result} TotalMs={_elapsed.ElapsedMilliseconds}");
    }

    public void Close() => _window?.Finish();
}
