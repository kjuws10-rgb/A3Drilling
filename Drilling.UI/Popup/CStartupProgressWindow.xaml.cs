using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;

namespace Drilling.UI.Popup;

public partial class CStartupProgressWindow : Window
{
    private sealed record Stage(string Name, string Detail = "", bool Started = false, bool Completed = false, bool Warning = false)
    {
        public bool Running => Started && !Completed && !Warning;
        public string Status => Warning ? (Completed ? "확인 필요" : "오류")
            : Completed ? "완료" : Running ? "진행 중" : "대기";
    }

    private readonly ObservableCollection<Stage> _stages;
    private readonly Stopwatch _elapsed = Stopwatch.StartNew();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool _finished;

    public CStartupProgressWindow(string[] stageNames)
    {
        InitializeComponent();
        VersionText.Text = $"SW v{typeof(CStartupProgressWindow).Assembly.GetName().Version}";
        _stages = new ObservableCollection<Stage>(stageNames.Select(name => new Stage(name)));
        StageList.ItemsSource = _stages;
        StageProgress.Maximum = _stages.Count;
        CountText.Text = $"완료  0 / {_stages.Count}단계";
        _timer.Tick += (_, _) => ElapsedText.Text = "경과 시간  " + _elapsed.Elapsed.ToString(@"hh\:mm\:ss");
        _timer.Start();
    }

    public void UpdateStage(int index, string detail, bool completed, bool warning = false)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(() => UpdateStage(index, detail, completed, warning));
            return;
        }
        if (_finished || (uint)index >= (uint)_stages.Count) return;

        // @상태 [시작화면] 진행률 - 병렬 초기화가 순서와 다르게 끝나도 완료한 단계만 집계한다.
        var current = _stages[index] with { Started = true, Detail = detail, Completed = completed, Warning = warning };
        _stages[index] = current;
        int count = _stages.Count(stage => stage.Completed);
        StageProgress.Value = count;
        PercentText.Text = $"{100.0 * count / _stages.Count:0}%";
        CountText.Text = $"완료  {count} / {_stages.Count}단계";

        var active = completed && !warning ? _stages.LastOrDefault(stage => stage.Running) ?? current : current;
        DetailText.Text = string.IsNullOrWhiteSpace(active.Detail) ? $"{active.Name} {active.Status}" : active.Detail;
    }

    public void Finish()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(Finish);
            return;
        }
        if (_finished) return;
        _finished = true;
        _timer.Stop();
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!_finished) e.Cancel = true;
    }
}
