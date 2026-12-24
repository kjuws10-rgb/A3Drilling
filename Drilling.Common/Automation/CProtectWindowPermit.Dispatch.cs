namespace Drilling.Common.Automation;

public sealed partial class CProtectWindowPermit
{
    // The Automation1 command bus carries text only. Match the call's own guard across
    // awaits/Task.Run, without classifying programs by filename or a global UI flag.
    private readonly AsyncLocal<Dispatch?> _dispatch = new();

    private sealed class Dispatch(CProtectWindowPermit permit, Dispatch? previous, bool autoDryRun, bool stageAuto) : IDisposable
    {
        private int _closed;
        public void Check()
        {
            if (Volatile.Read(ref _closed) != 0)
                throw new InvalidOperationException("PTW · 종료된 작업에서 실행을 요청했습니다.");
            if (autoDryRun) permit.RequireAutoDryRun();
            else if (stageAuto) permit.RequireAutoEmission(mof: true);
            else permit.RequireEmission();
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref _closed, 1);
            if (ReferenceEquals(permit._dispatch.Value, this)) permit._dispatch.Value = previous;
        }
    }

    // Grants no permission. The same condition is checked before dispatch and after compilation.
    public IDisposable WatchScriptDispatch(bool autoDryRun = false, bool stageAuto = false)
    {
        var check = new Dispatch(this, _dispatch.Value, autoDryRun, stageAuto);
        check.Check();
        return _dispatch.Value = check;
    }

    internal void RecheckScriptDispatch() => _dispatch.Value?.Check();
}
