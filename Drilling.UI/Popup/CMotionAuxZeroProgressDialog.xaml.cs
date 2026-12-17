using System.ComponentModel;
using System.Windows;
using Drilling.Common.Automation;

namespace Drilling.UI.Popup;

public partial class CMotionAuxZeroProgressDialog : Window
{
    private bool _running = true;

    public CMotionAuxZeroProgressDialog(string firstTarget, int total)
    {
        InitializeComponent();
        TargetText.Text = firstTarget;
        CountText.Text = $"0 / {total}축 확인";
    }

    public void UpdateProgress(ST_MOF_ZERO_PROGRESS state, string target)
    {
        if (!_running) return;
        TargetText.Text = target;
        CountText.Text = $"{state.Completed} / {state.Total}축 확인";
        AxisProgress.Maximum = state.Total;
        AxisProgress.IsIndeterminate = state.Completed == 0;
        AxisProgress.Value = state.Completed;
        PhaseText.Text = state.Phase switch
        {
            EN_MOF_ZERO_PHASE.Setting => "AUX 피드백을 0으로 설정하고 있습니다.",
            EN_MOF_ZERO_PHASE.Verifying => "설정 후 AUX 피드백이 0인지 확인하고 있습니다.",
            EN_MOF_ZERO_PHASE.Verified => "AUX 피드백이 0임을 확인했습니다.",
            _ => "현재 AUX 피드백을 읽고 있습니다."
        };
    }

    public void Finish()
    {
        _running = false;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_running) e.Cancel = true;
    }
}
