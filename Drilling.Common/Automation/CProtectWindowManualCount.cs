using Drilling.Common.Interface;

namespace Drilling.Common.Automation;

public sealed partial class CProtectWindowPermit
{
    private const string CountRequestId = "PTW_PROCESS_MANUAL_COUNT";
    private int _counting;
    public bool IsCounting => Volatile.Read(ref _counting) != 0;

    private void RequireManualCount(ST_PTW_SNAPSHOT s, bool ownRequest)
    {
        if (IsManual?.Invoke() != true)
            throw new InvalidOperationException("수동 모드에서만 보호윈도우 매수를 요청할 수 있습니다.");
        if (s.ManualRequest.State == "MAP")
            throw new InvalidOperationException("PTW_PROCESS_MANUAL_COUNT 요청 주소 미등록 또는 맵 오류");
        if (Read(s, ignoreCount: ownRequest).EmissionBlockReason is { } reason)
            throw new InvalidOperationException($"보호윈도우 수동 카운트 차단 · {reason}");
        if (s.Exist.Value != 1)
            throw new InvalidOperationException("WF140 보호윈도우 유무 확인 필요");
    }

    public async Task RequestManualCountAsync(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var plc = _devices.Melsec;
        RequireManualCount(plc.GetPtwSnapshot(), ownRequest: false);
        if (Interlocked.CompareExchange(ref _counting, 1, 0) != 0)
            throw new InvalidOperationException("보호윈도우 수동 카운트 진행 중");
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(5));
            var route = plc.GetMapData(CountRequestId);
            await Task.WhenAll(plc.RefreshCachedValueAsync(CountRequestId, limit.Token),
                plc.RefreshCachedValueAsync(CMelsec.StageProtectWindowManualCountId, limit.Token),
                plc.RefreshCachedValueAsync(CMelsec.StageProtectWindowExistId, limit.Token)).ConfigureAwait(false);
            var start = plc.GetPtwSnapshot();
            RequireManualCount(start, ownRequest: true);
            if (start.ManualRequest.Value != 0 || start.ManualCount.Value != 0)
                throw new InvalidOperationException("수동 카운트 요청 OFF 및 WF156 대기(0) 확인 필요");

            // Stage에서 횟수를 관리한다. 결과가 불명확해도 ON을 다시 보내거나 로컬 매수를 더하지 않는다.
            Exception? failure = null;
            try
            {
                await Task.Run(() => plc.WritePtwManualCount(route, start.Sequence, limit.Token), limit.Token).ConfigureAwait(false);
                await plc.RefreshCachedValueAsync(CountRequestId, limit.Token).ConfigureAwait(false);
                while (true)
                {
                    limit.Token.ThrowIfCancellationRequested();
                    var changed = plc.ObserveStageChange();
                    var s = plc.GetPtwSnapshot();
                    RequireManualCount(s, ownRequest: true);
                    if (s.ManualRequest.Invalid > start.Sequence || s.ManualCount.Invalid > start.Sequence ||
                        s.Exist.Invalid > start.Sequence || s.Exist.Zero > start.Sequence || s.Request.Ok > start.Sequence)
                        throw new InvalidOperationException("수동 카운트 중 보호윈도우 상태 또는 통신 변경");
                    if (s.ManualCount.Ng > start.Sequence)
                        throw new InvalidOperationException("WF156 수동 카운트 NG · 현재 Tray의 보호윈도우를 확인하세요.");
                    if (s.ManualRequest.Value == 1 && s.ManualRequest.Ok > start.Sequence && s.ManualCount.Ok > start.Sequence)
                        break;
                    if (s.ManualRequest.Zero > start.Sequence && s.ManualRequest.Ok > start.Sequence)
                        throw new InvalidOperationException("WF156 결과 확인 전 수동 카운트 요청 해제");
                    await CMelsec.WaitForStageChange(changed, 100, limit.Token).ConfigureAwait(false);
                }
            }
            catch (Exception error)
            {
                failure = error;
                throw;
            }
            finally
            {
                // 요청 호출자가 취소되어도 같은 경로의 OFF를 별도 제한 시간으로 확인한다.
                using var reset = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try
                {
                    await Task.Run(() => plc.WritePtwManualCount(route, null, reset.Token), reset.Token).ConfigureAwait(false);
                    await plc.RefreshCachedValueAsync(CountRequestId, reset.Token).ConfigureAwait(false);
                    if (plc.GetPtwSnapshot().ManualRequest.Value != 0)
                        throw new InvalidOperationException("OFF 미확인");
                }
                catch (Exception clear)
                {
                    throw new InvalidOperationException("수동 카운트 요청 OFF 확인 실패 · Stage 상태를 확인하세요.",
                        failure is null ? clear : new AggregateException(failure, clear));
                }
            }
        }
        catch (OperationCanceledException timeout) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("보호윈도우 수동 카운트 5초 초과 · 재요청 전 Stage 사용 매수를 확인하세요.", timeout);
        }
        finally { Volatile.Write(ref _counting, 0); }
    }
}
