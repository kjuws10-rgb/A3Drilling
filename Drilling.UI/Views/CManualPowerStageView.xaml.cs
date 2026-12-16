using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Drilling.Common.Managers;
using Drilling.UI.Menu.Menus;
using Drilling.UI.Popup;

namespace Drilling.UI.Views;

public partial class CManualPowerStageView : UserControl
{
    private Window? _window;
    private Button? _heldJog;
    private CManualPowerStagePanel? _heldJogPanel;
    private Button? _stepMouseButton;
    private CManualPowerStagePanel? _stepMousePanel;
    private bool _stepMouseReleased;
    private Button? _stepKeyButton;
    private CManualPowerStagePanel? _stepKeyPanel;
    private Key? _stepKey;
    private int _stepInputGeneration;
    private bool _stepMoveInFlight;
    private CManualPowerStagePanel? Panel => DataContext as CManualPowerStagePanel;
    public CManualPowerStageView() => InitializeComponent();

    private void ViewLoaded(object sender, RoutedEventArgs e)
    {
        _window = Window.GetWindow(this);
        if (_window is not null) _window.Deactivated += WindowDeactivated;
        Panel?.SetViewActive(this, IsVisible);
    }
    private void ViewUnloaded(object sender, RoutedEventArgs e)
    {
        // @보호 [스테이지이동] 정리 - 입력 해제는 누름 JOG만 멈추고 이미 수락한 위치 이동은 유지한다.
        ReleaseJog(); CancelPendingStepInput(); Panel?.SetViewActive(this, false);
        if (_window is not null) _window.Deactivated -= WindowDeactivated;
        _window = null;
    }
    private void ViewVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!IsVisible) { ReleaseJog(); CancelPendingStepInput(); }
        Panel?.SetViewActive(this, IsLoaded && IsVisible);
    }
    private void ViewDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        ReleaseJog(); CancelPendingStepInput();
        (e.OldValue as CManualPowerStagePanel)?.SetViewActive(this, false);
        Panel?.SetViewActive(this, IsLoaded && IsVisible);
    }
    private void WindowDeactivated(object? sender, EventArgs e) { ReleaseJog(); CancelPendingStepInput(); }

    private void OpenPositionInput(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: CManualPowerStageAxis axis } button || Panel is not { CanEdit: true }) return;
        var tag = button.Tag?.ToString();
        var relative = tag is "REL" or "REL_SPEED";
        var speed = tag is "ABS_SPEED" or "REL_SPEED";
        var current = speed ? (relative ? axis.RelativeSpeed : axis.AbsoluteSpeed) : (relative ? axis.Relative : axis.Absolute);
        var dialog = new CValueInputDialog($"{axis.Name} {(relative ? "REL" : "ABS")} {(speed ? "Speed (mm/sec)" : "(mm)")}",
            current, EN_RECIPE_DATA_TYPE.Double, speed ? double.Epsilon : -double.MaxValue, double.MaxValue)
        { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() != true || Panel?.CanEdit != true) return;
        if (speed)
        {
            if (relative) axis.RelativeSpeed = dialog.ResultValue; else axis.AbsoluteSpeed = dialog.ResultValue;
        }
        else if (relative) axis.Relative = dialog.ResultValue; else axis.Absolute = dialog.ResultValue;
    }

    private void JogMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Button button || Panel is not { CanJog: true } panel || _heldJog is not null || _stepMoveInFlight)
        { e.Handled = true; return; }
        if (panel.IsStepJogEnabled)
        {
            // Button owns release-inside/capture semantics; no move is accepted on mouse-down.
            button.Focus();
            if (!ReferenceEquals(Panel, panel) || !panel.IsStepJogEnabled || !panel.CanJog)
            { e.Handled = true; return; }
            CancelPendingStepInput();
            _stepInputGeneration = panel.JogInputGeneration;
            _stepMouseButton = button; _stepMousePanel = panel; _stepMouseReleased = false;
            return;
        }
        e.Handled = true;
        button.Focus();
        if (!ReferenceEquals(Panel, panel) || panel.IsStepJogEnabled || !panel.CanJog) return;
        if (!button.CaptureMouse()) return;
        _heldJog = button; _heldJogPanel = panel;
        if (!panel.StartJog(button.Tag?.ToString() ?? "")) ReleaseJog();
    }
    private void JogMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_heldJog is not null) { e.Handled = true; ReleaseJog(); return; }
        if (ReferenceEquals(sender, _stepMouseButton) && ReferenceEquals(Panel, _stepMousePanel) && Panel?.IsStepJogEnabled == true)
        { _stepMouseReleased = true; return; }
        if (Panel?.IsStepJogEnabled != true) e.Handled = true;
    }
    private void JogLostCapture(object sender, MouseEventArgs e)
    {
        ReleaseJog();
        // WPF releases capture immediately before its normal Click. Keep only that completed press.
        if (ReferenceEquals(sender, _stepMouseButton) && !_stepMouseReleased) ClearStepMouseInput(false);
    }
    private void JogKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Space or Key.Enter)) return;
        e.Handled = true;
        if (e.IsRepeat || _heldJog is not null || _stepMoveInFlight || _stepKey is not null ||
            sender is not Button button || Panel is not { CanJog: true } panel) return;
        if (panel.IsStepJogEnabled)
        {
            ClearStepMouseInput(true);
            _stepInputGeneration = panel.JogInputGeneration;
            _stepKeyButton = button; _stepKeyPanel = panel; _stepKey = e.Key;
            return;
        }
        _heldJog = button; _heldJogPanel = panel;
        if (!panel.StartJog(button.Tag?.ToString() ?? "")) ReleaseJog();
    }
    private void JogKeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Space or Key.Enter)) return;
        e.Handled = true;
        if (_stepKey is not null)
        {
            var button = _stepKeyButton;
            var activate = e.Key == _stepKey && ReferenceEquals(sender, button) && ReferenceEquals(Panel, _stepKeyPanel)
                && Panel is { IsStepJogEnabled: true } panel && panel.JogInputGeneration == _stepInputGeneration;
            if (e.Key != _stepKey) return;
            ClearStepKeyInput();
            if (activate && button is not null) button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
            return;
        }
        ReleaseJog();
    }
    private async void JogClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button button || _heldJog is not null || _stepKey is not null || _stepMoveInFlight ||
            Panel is not { IsStepJogEnabled: true, CanJog: true } panel) return;
        if (_stepMouseButton is not null && (!ReferenceEquals(button, _stepMouseButton) ||
            !ReferenceEquals(panel, _stepMousePanel) || !_stepMouseReleased)) return;
        // @보호 [스테이지이동] 입력 - 누른 뒤 STOP이 들어온 클릭은 손을 떼도 실행하지 않는다.
        if (_stepMouseButton is not null && panel.JogInputGeneration != _stepInputGeneration)
        {
            ClearStepMouseInput(false);
            return;
        }
        ClearStepMouseInput(false); ClearStepKeyInput();
        // @보호 [스테이지이동] 요청 - 클릭 이동은 held 상태를 만들지 않아 release/focus가 수락한 이동을 취소하지 않는다.
        _stepMoveInFlight = true;
        try { await panel.StepJogAsync(button.Tag?.ToString() ?? ""); }
        finally { _stepMoveInFlight = false; }
    }
    private void JogLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    { ReleaseJog(); CancelPendingStepInput(); }
    private void JogModeChanged(object sender, RoutedEventArgs e)
    { ReleaseJog(); CancelPendingStepInput(); }
    private void OpenJogStepInput(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || Panel is not { IsStepJogEnabled: true, CanEdit: true } panel) return;
        var speed = button.Tag?.ToString() == "JOG_STEP_SPEED";
        var dialog = new CValueInputDialog(speed ? "Click Move - Speed (mm/s)" : "Click Move - Distance (mm)",
            speed ? panel.JogStepSpeed : panel.JogStepDistance, EN_RECIPE_DATA_TYPE.Double, double.Epsilon, double.MaxValue)
        { Owner = Window.GetWindow(this) };
        ReleaseJog(); CancelPendingStepInput();
        if (dialog.ShowDialog() != true || !ReferenceEquals(Panel, panel) || !panel.CanEdit || !panel.IsStepJogEnabled) return;
        if (speed) panel.JogStepSpeed = dialog.ResultValue; else panel.JogStepDistance = dialog.ResultValue;
    }
    private void ClearStepKeyInput()
    { _stepKeyButton = null; _stepKeyPanel = null; _stepKey = null; }
    private void ClearStepMouseInput(bool releaseCapture)
    {
        var button = _stepMouseButton;
        _stepMouseButton = null; _stepMousePanel = null; _stepMouseReleased = false;
        if (releaseCapture && button?.IsMouseCaptured == true) button.ReleaseMouseCapture();
    }
    private void CancelPendingStepInput() { ClearStepKeyInput(); ClearStepMouseInput(true); }
    private void ReleaseJog()
    {
        var button = _heldJog;
        if (button is null) return;
        var panel = _heldJogPanel;
        _heldJog = null; _heldJogPanel = null;
        panel?.StopHoldJog();
        if (button.IsMouseCaptured) button.ReleaseMouseCapture();
    }
}
