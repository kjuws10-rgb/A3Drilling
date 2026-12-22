namespace Drilling.Common.Interface;

// Used only while the connection's command lock is held. A file name alone never grants STOP.
internal sealed class CLoadedTaskPrograms
{
    private readonly Dictionary<int, (Guid Run, string Source)> _owned = [];

    public void Started(int task, string source)
    {
        if (string.IsNullOrWhiteSpace(source)) Forget(task);
        else _owned[task] = (Guid.NewGuid(), source);
    }

    public void Forget(int task) => _owned.Remove(task);
    public void Clear() => _owned.Clear();

    // Check the selection before stopping anything. Recheck the same run and the
    // controller state under the command lock immediately before Program.Stop.
    public string Prepare(int task, string? run, Func<(string State, string Source, string Error)> read,
        Action stop, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var status = read();
        var ok = $"OK:RELEASE:{task}:";
        if (status.Error.Length != 0)
            return $"ERROR:{status.State} · {status.Error}";
        if (status.State == "Idle")
        {
            Forget(task);
            return ok + "Idle";
        }

        if (status.State is not ("ProgramReady" or "ProgramComplete"))
            return $"ERROR:동작 중이거나 정리할 수 없는 상태입니다. {status.State} · {status.Source}";
        if (!_owned.TryGetValue(task, out var loaded) ||
            !string.Equals(status.Source, loaded.Source, StringComparison.Ordinal))
        {
            Forget(task);
            return $"ERROR:현재 연결에서 실행한 프로그램인지 확인할 수 없습니다. {status.State} · {status.Source}";
        }
        if (run is null) return ok + loaded.Run.ToString("N");
        if (run != loaded.Run.ToString("N")) return "ERROR:확인 도중 실행 프로그램이 변경되었습니다.";

        token.ThrowIfCancellationRequested();
        stop();
        Forget(task);
        var after = read();
        return after.State == "Idle" && after.Error.Length == 0
            ? ok + "Idle"
            : $"ERROR:STOP 후 Idle 확인 실패 · {after.State} · {after.Error}";
    }
}
