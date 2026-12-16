using System.Windows;
using Drilling.Common.Managers;
using Drilling.UI.Popup;

namespace Drilling.UI.Menu.Menus;

public sealed partial class CMenuMonitor
{
    private const string TiltLockedMessage = "조작이 잠겨 있습니다. OPERATION LOGIN 후 사용해 주세요.";
    private string? _unlockedTilt;
    private int _tiltSession;

    public bool IsXpsOperationUnlocked => _unlockedTilt == "XPS";
    public bool IsDoeOperationUnlocked => _unlockedTilt == "PICO MOTOR";
    public string TiltLockText => _unlockedTilt is null ? "OPERATION LOGIN" : "OPERATION LOCK";
    public event EventHandler? IsXpsOperationUnlockedChanged;
    public event EventHandler? IsDoeOperationUnlockedChanged;
    public event EventHandler? TiltLockTextChanged;

    private void NotifyTiltLock()
    {
        ++_tiltSession;
        IsXpsOperationUnlockedChanged?.Invoke(this, EventArgs.Empty);
        IsDoeOperationUnlockedChanged?.Invoke(this, EventArgs.Empty);
        TiltLockTextChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ToggleTiltLock(Window owner)
    {
        var tab = SelectedTab;
        if (tab is not ("XPS" or "PICO MOTOR"))
            return;
        if (_unlockedTilt != null)
        {
            LockTiltOperation();
            return;
        }

        var session = _tiltSession;
        var heading = tab == "XPS" ? "SCANNER TILT" : "DOE TILT";
        var dialog = new CPasswordInputDialog(heading: heading + " Password") { Owner = owner };
        if (dialog.ShowDialog() != true || SelectedTab != tab || session != _tiltSession)
            return;

        var key = tab == "XPS" ? CTiltOperationPassword.XpsKey : CTiltOperationPassword.DoeKey;
        var expected = _settingManager.GetValue(EN_SETTING_TAB.Option, key);
        if (string.IsNullOrWhiteSpace(expected) || !string.Equals(expected, dialog.ResultPassword, StringComparison.Ordinal))
        {
            CRecipeConfirmDialog.ShowWarning(heading, string.IsNullOrWhiteSpace(expected)
                ? "SETTING → COMMON → PM에서 조작 비밀번호를 확인해 주세요."
                : "비밀번호가 일치하지 않습니다.", owner);
            return;
        }

        _unlockedTilt = tab;
        NotifyTiltLock();
        _setStatusMessage($"{heading} OPERATION unlocked.");
    }

    public override void OnDeactivated()
    {
        LockTiltOperation();
        base.OnDeactivated();
    }

    public void LockTiltOperation()
    {
        var previous = _unlockedTilt;
        if (previous is null)
            return;
        _unlockedTilt = null;
        NotifyTiltLock();
        _ = StopJogOnLock(previous);
    }

    private async Task StopJogOnLock(string previous)
    {
        try
        {
            if (previous == "XPS")
                await StopXpsJog();
            else
                await StopPicoJog();
        }
        catch (Exception ex)
        {
            _setStatusMessage($"{previous} JOG STOP failed. {ex.Message}");
            CRecipeConfirmDialog.ShowWarning($"{previous} JOG STOP", ex.Message);
        }
    }

    private bool CanOperateTilt(string tab, string key) => tab switch
    {
        "XPS" => IsXpsOperationUnlocked || key is "STOP" or "REFRESH",
        "PICO MOTOR" => IsDoeOperationUnlocked || key is "CONNECT" or "DISCONNECT" or "MOTOR1" or "MOTOR2" or "MOTOR3" or "MOTOR4",
        _ => true
    };

    private (double Speed, double Acceleration) XpsLimits(string profile)
    {
        if (profile == "Multi")
        {
            // The limiting speed and acceleration can belong to different axes.
            var speed = double.PositiveInfinity;
            var acceleration = double.PositiveInfinity;
            foreach (var row in MultiMoveAxisRows)
            {
                if (!row.IsSelected) continue;
                var axis = _motionManager.GetXpsProfileLimits(row.AxisId);
                speed = Math.Min(speed, axis.Speed);
                acceleration = Math.Min(acceleration, axis.Acceleration);
            }
            if (double.IsFinite(speed))
                return (speed, acceleration);
        }

        return _motionManager.GetXpsProfileLimits(_selectedAxisId);
    }

    internal double XpsInputMaximum(string parameter)
    {
        var (speed, acceleration) = XpsLimits(parameter.StartsWith("Multi ", StringComparison.Ordinal) ? "Multi" : "");
        return parameter.EndsWith(" Speed", StringComparison.Ordinal) ? speed
            : parameter.EndsWith(" Acceleration", StringComparison.Ordinal) ? acceleration : 0;
    }

    private string XpsProfileLimitMessage(string profile)
    {
        var limits = XpsLimits(profile);
        return $"{profile} 속도는 0 초과 {limits.Speed} mm/s 이하, 가속도는 0 초과 {limits.Acceleration} mm/s² 이하로 입력해 주세요. (JHMI_MOTOR.csv)";
    }

    private bool TryReadXpsProfile(string profile, out double velocity, out double acceleration)
    {
        var speedValid = TryReadPositiveOperationField(profile + " Speed", out velocity);
        var accelValid = TryReadPositiveOperationField(profile + " Acceleration", out acceleration);
        var limits = XpsLimits(profile);
        return speedValid && accelValid && velocity <= limits.Speed && acceleration <= limits.Acceleration;
    }
}
