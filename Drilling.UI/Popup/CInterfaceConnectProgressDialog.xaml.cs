using System.ComponentModel;
using System.Windows;
using Drilling.Common.Interface;

namespace Drilling.UI.Popup;

public partial class CInterfaceConnectProgressDialog : Window
{
    private readonly Func<IProgress<ST_INTERFACE_CONNECT_PROGRESS>, CancellationToken, Task<ST_INTERFACE_CONNECT_RESULT>> _connect;
    private readonly CancellationTokenSource _stopAfterCurrent = new();
    private bool _running = true;

    public CInterfaceConnectProgressDialog(Func<IProgress<ST_INTERFACE_CONNECT_PROGRESS>, CancellationToken, Task<ST_INTERFACE_CONNECT_RESULT>> connect)
    {
        InitializeComponent();
        _connect = connect;
        ContentRendered += Connect;
    }

    public string Outcome { get; private set; } = "";

    private async void Connect(object? sender, EventArgs e)
    {
        ContentRendered -= Connect;
        var progress = new Progress<ST_INTERFACE_CONNECT_PROGRESS>(UpdateProgress);
        try
        {
            var result = await Task.Run(() => _connect(progress, _stopAfterCurrent.Token));
            UpdateProgress(new(result.Total, result.Completed, ""));
            Outcome = result.Total == 0 ? "연결할 미연결 장비가 없습니다."
                : (result.Completed < result.Total ? $"중지 · 미시도 {result.Total - result.Completed:N0} · " : "")
                    + $"연결 성공 {result.Connected:N0} · 실패 {result.Failures.Count:N0}"
                    + (result.Skipped > 0 ? $" · 건너뜀 {result.Skipped:N0}" : "");
            CurrentDeviceText.Text = Outcome;
            if (result.Failures.Count > 0)
            {
                FailureText.Text = string.Join(Environment.NewLine, result.Failures);
                FailurePanel.Visibility = Visibility.Visible;
            }
        }
        catch (Exception error)
        {
            ConnectionProgress.IsIndeterminate = false;
            Outcome = "일괄 연결 중 오류가 발생했습니다.";
            CurrentDeviceText.Text = Outcome;
            FailureText.Text = error.Message;
            FailurePanel.Visibility = Visibility.Visible;
        }
        finally
        {
            _running = false;
            _stopAfterCurrent.Dispose();
            StopButton.IsEnabled = false;
            CloseButton.IsEnabled = true;
            CloseButton.Focus();
        }
    }

    private void StopClicked(object sender, RoutedEventArgs e)
    {
        if (!_running) return;
        _stopAfterCurrent.Cancel();
        StopButton.Content = "중지 대기 중";
        StopButton.IsEnabled = false;
    }

    private void UpdateProgress(ST_INTERFACE_CONNECT_PROGRESS value)
    {
        if (!_running) return;
        ConnectionProgress.IsIndeterminate = false;
        ConnectionProgress.Maximum = Math.Max(1, value.Total);
        ConnectionProgress.Value = value.Completed;
        ProgressText.Text = $"처리 {value.Completed:N0} / {value.Total:N0}";
        if (value.CurrentDevice.Length > 0)
            CurrentDeviceText.Text = $"연결 시도 중: {value.CurrentDevice}";
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_running) e.Cancel = true;
    }
}
