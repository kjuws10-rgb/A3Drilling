using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows.Threading;
using Drilling.Common.Automation;
using Drilling.Common.Managers;
using Drilling.UI.Popup;

namespace Drilling.UI.Menu.Menus;

public sealed partial class CMenuManual
{
    private sealed record AuxTarget(int Head, ST_MOF_ZERO_TARGET Encoder)
    {
        public string Label => $"HEAD {Head:00}  ·  {Encoder.Axis}";
    }

    private sealed class AuxProgress(CMotionAuxZeroProgressDialog dialog, AuxTarget[] axes) : IProgress<ST_MOF_ZERO_PROGRESS>
    {
        public void Report(ST_MOF_ZERO_PROGRESS value)
        {
            // @스레드 [수동모션] 진행 통지 - 최초 클릭의 우선순위와 무관하게 닫기 전에 모든 확인 결과를 순서대로 처리한다.
            _ = dialog.Dispatcher.InvokeAsync(() =>
                dialog.UpdateProgress(value, axes.First(t => t.Encoder == value.Target).Label), DispatcherPriority.Normal);
        }
    }

    private CButtonCommand? _motionAuxZeroCommand;
    private CancellationTokenSource? _motionAuxZeroRun;
    private bool _motionAuxEnabled;
    internal bool IsMotionAuxZeroBusy => _motionAuxZeroRun is not null;
    internal Func<bool>? MotionAuxZeroAllowed { get; set; }
    public CButtonCommand MotionAuxZeroCommand => _motionAuxZeroCommand ??= new(
        async parameter => await RunMotionAuxZero(parameter),
        parameter => _motionAuxEnabled && (parameter is "ALL" ||
            parameter is ST_MANUAL_CONTROLLER_HEAD row && ManualControllerHeads.Contains(row)));

    private static string MotionEncoderAxis(IReadOnlyList<ST_SYSTEM_PARAMETER> options, int head) =>
        ReadHeadSettingText(options, "", head, "ENCODER_AXIS", "X_AXIS");

    private bool CanStartMotionAuxZero() =>
        IsScannerWorkspace && IsManualMotionTab && ManualControllerHeads.Count > 0
        && !HasActiveOperation && !IsMotionConfirmationOpen && !_mofDisableBusy && !IsDioControlBusy
        && _clearingAxisFaults is not { Count: > 0 } && !ManualControllerHeads.Any(row => row.IsDioBusy)
        && MotionAuxZeroAllowed?.Invoke() == true;

    private void RefreshMotionAux(AuxTarget[]? verified = null)
    {
        if (IsScannerWorkspace && IsManualMotionTab)
        {
            foreach (var row in ManualControllerHeads)
            {
                var axis = MotionEncoderAxis(_manualScannerOptionSettings, row.HeadNo);
                // @통신 [수동모션] AUX 표시 - X/Y는 기존 수집값을 재사용하고, 전용 축과 초기화 직후에는 MOF의 검증값을 읽는다.
                var scanner = row.Axes.FirstOrDefault(a => a.AxisRole is "X" or "Y"
                    && axis.Equals(a.AxisReference, StringComparison.OrdinalIgnoreCase));
                var value = scanner?.AuxFeedback ?? "-";
                if (axis.Length > 0 && row.XAxis is { } x
                    && (scanner is null || verified?.Any(t => t.Head == row.HeadNo) == true))
                {
                    var sample = _manager.automation.StatusSnapshots.GetAuxiliaryFeedback(axis, x.AutomationNo);
                    if (sample.IsFresh(TimeSpan.FromSeconds(5)) && sample.Value is { } feedback)
                        value = feedback.Position.ToString("F3", CultureInfo.InvariantCulture);
                }
                row.SetMotionAux(axis, value);
            }
        }

        var enabled = CanStartMotionAuxZero();
        if (_motionAuxEnabled == enabled)
            return;
        _motionAuxEnabled = enabled;
        _motionAuxZeroCommand?.NotifyCanExecuteChanged();
    }

    private AuxTarget[] GetMotionAuxTargets(object? parameter, IReadOnlyList<ST_SYSTEM_PARAMETER> options)
    {
        IReadOnlyList<ST_MANUAL_CONTROLLER_HEAD> rows = parameter switch
        {
            "ALL" => ManualControllerHeads,
            ST_MANUAL_CONTROLLER_HEAD row when ManualControllerHeads.Contains(row) => [row],
            _ => throw new InvalidOperationException("표에서 대상 HEAD를 다시 선택해 주세요.")
        };

        var enabled = CScannerStatusSnapshotReader.BuildEnabledHeadNumbers(options);
        return rows.Select(row =>
        {
            var head = row.HeadNo;
            var axis = MotionEncoderAxis(options, head);
            var controller = ReadManualHeadAutomationNo(options, head);
            var task = ReadManualHeadAutomationTaskNo(options, head);
            if (!_selectedManualHeadNos.Contains(head) || !enabled.Contains(head)
                || !Regex.IsMatch(axis, @"\A[A-Za-z][A-Za-z0-9_]*\z") || controller < 0)
                throw new InvalidOperationException($"HEAD {head:00}의 사용 여부와 엔코더 축 설정을 확인해 주세요.");
            if (!_manager.automation.IsSimul(controller) && !_manager.automation.IsConnect(controller))
                throw new InvalidOperationException($"HEAD {head:00} · {axis}  Automation {controller + 1} OFFLINE");
            return new AuxTarget(head, new(controller, task, axis));
        }).ToArray();
    }

    private void RefreshMotionAuxCommands(AuxTarget[]? verified = null)
    {
        SelectHeadCommand.NotifyCanExecuteChanged();
        SelectManualHeadsCommand.NotifyCanExecuteChanged();
        SelectManualControlTabCommand.NotifyCanExecuteChanged();
        SelectManualWorkspaceCommand.NotifyCanExecuteChanged();
        RefreshMotionAux(verified);
    }

    private async Task RunMotionAuxZero(object? parameter)
    {
        string targets = "";
        try
        {
            if (!CanStartMotionAuxZero() || TryBlockManualAutomationCommand("AUX_ZERO_SET"))
                return;

            // @보호 [수동모션] 대상 동결 - MOTION 이동용 선택 행과 ZERO SET을 누른 행은 다를 수 있다.
            var requested = GetMotionAuxTargets(parameter, _manualScannerOptionSettings);
            targets = string.Join("\n", requested.Select(item => item.Label));
            var generation = MotionSession.Generation;
            IsMotionConfirmationOpen = true;
            try
            {
                if (!CRecipeConfirmDialog.ShowConfirmation("AUX ZERO SET",
                    $"{targets}\n\n위 {requested.Length}개 HEAD의 AUX 피드백을 0으로 설정하시겠습니까?", "확인"))
                    return;
            }
            finally
            {
                IsMotionConfirmationOpen = false;
                RefreshMotionAux();
            }

            if (!CanStartMotionAuxZero() || generation != MotionSession.Generation)
                throw new InvalidOperationException("동작 상태가 변경되었습니다. 대상을 다시 확인해 주세요.");
            if (TryBlockManualAutomationCommand("AUX_ZERO_SET"))
                return;
            // @보호 [수동모션] 확인 후 재검증 - 설정 화면의 적용값과 디스크의 실제 축 지정이 모두 일치해야 한다.
            var settings = _manager.Setting();
            var current = GetMotionAuxTargets(parameter, settings.LoadSection(EN_SETTING_TAB.Option));
            var saved = GetMotionAuxTargets(parameter, settings.ReadPersistedSection(EN_SETTING_TAB.Option));
            if (!requested.SequenceEqual(current) || !requested.SequenceEqual(saved))
                throw new InvalidOperationException("확인한 HEAD 또는 축 설정이 변경되었습니다. 화면을 다시 확인해 주세요.");

            using var run = CancellationTokenSource.CreateLinkedTokenSource(_menuLifetimeCancellation.Token);
            var axes = requested.DistinctBy(t => (t.Encoder.Controller, t.Encoder.Axis.ToUpperInvariant())).ToArray();
            var dialog = new CMotionAuxZeroProgressDialog(axes[0].Label, axes.Length)
            {
                Owner = System.Windows.Application.Current.MainWindow
            };
            var progress = new AuxProgress(dialog, axes);
            AuxTarget[]? verified = null;
            _motionAuxZeroRun = run;
            try
            {
                RefreshMotionAuxCommands();
                _setStatusMessage($"AUX ZERO SET 진행 중 · {requested.Length} HEAD");
                // @화면 [수동모션] 진행 표시 - STOP을 사용할 수 있도록 소유 창을 활성 상태로 유지한다.
                dialog.Show();
                await Dispatcher.Yield(DispatcherPriority.Loaded);
                await _manager.automation.ZeroMofFeedbackIfNeeded(axes.Select(item => item.Encoder), run.Token, progress);
                // @화면 [수동모션] 완료 표시 - 마지막 확인 건수까지 UI에 반영한 다음 진행창을 닫는다.
                await Dispatcher.Yield(DispatcherPriority.Background);
                run.Token.ThrowIfCancellationRequested();
                verified = requested;
            }
            finally
            {
                _motionAuxZeroRun = null;
                dialog.Finish();
                RefreshMotionAuxCommands(verified);
            }

            _setStatusMessage($"AUX ZERO SET 완료 · {requested.Length} HEAD");
            CRecipeConfirmDialog.ShowCompletion("AUX ZERO SET 완료", $"{targets}\n\nAUX 피드백이 0임을 확인했습니다.");
        }
        catch (OperationCanceledException)
        {
            _setStatusMessage("AUX ZERO SET이 중지되었습니다. 각 HEAD의 AUX 값을 확인해 주세요.");
        }
        catch (Exception error)
        {
            _setStatusMessage($"AUX ZERO SET 실패 · {error.Message}");
            CRecipeConfirmDialog.ShowWarning("AUX ZERO SET 실패", $"{error.Message}\n\n{targets}".Trim());
        }
    }
}
