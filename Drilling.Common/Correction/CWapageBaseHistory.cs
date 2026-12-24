using System.Text.Json;
using System.Text.Json.Serialization;
using Drilling.Common.Managers;
using Drilling.Common.Recipe;

namespace Drilling.Common.Correction;

public readonly record struct ST_WAPAGE_BASE_CONTEXT(
    [property: JsonRequired] string RecipeId, [property: JsonRequired] bool IsSimulation)
{
    public ST_WAPAGE_BASE_CONTEXT Normalized() =>
        new(CRecipeId.FromName(RecipeId).ToUpperInvariant(), IsSimulation);
}

public sealed record ST_WAPAGE_BASE_PAIR(
    [property: JsonRequired] int Camera, [property: JsonRequired] double X,
    [property: JsonRequired] double Y, [property: JsonRequired] DateTimeOffset ConfirmedAt);

public sealed record ST_WAPAGE_BASE_SNAPSHOT(
    [property: JsonRequired] ST_WAPAGE_BASE_CONTEXT Context,
    [property: JsonRequired] IReadOnlyList<ST_WAPAGE_BASE_PAIR> Cameras);

public interface IWapageBaseStore
{
    ST_WAPAGE_BASE_SNAPSHOT? ReadBase(ST_WAPAGE_BASE_CONTEXT context);
    void SaveBase(ST_WAPAGE_BASE_SNAPSHOT snapshot);
}

// Display history only. Never supply these pixels to Vision, Distortion or a PLC write.
public sealed class CWapageBaseHistory(IWapageBaseStore? store)
{
    private readonly object _gate = new();
    private ST_WAPAGE_BASE_SNAPSHOT? _latest;
    private string? _warning;

    private static bool Valid(double value) =>
        double.IsFinite(value) && Math.Round(value * 10000) is >= int.MinValue and <= int.MaxValue;

    private static bool StorageFailure(Exception error) =>
        error is IOException or InvalidDataException or JsonException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    private void Load(ST_WAPAGE_BASE_CONTEXT context)
    {
        if (_latest?.Context == context) return;
        _latest = null;
        _warning = null;
        if (store is null || string.IsNullOrWhiteSpace(context.RecipeId)) return;
        try
        {
            var saved = store.ReadBase(context);
            if (saved is null) return;
            if (saved.Context != context || saved.Cameras is not { Count: >= 1 and <= 4 } ||
                saved.Cameras.Any(p => p is null || p.Camera is < 1 or > 4 || p.ConfirmedAt == default || !Valid(p.X) || !Valid(p.Y)) ||
                saved.Cameras.Select(p => p.Camera).Distinct().Count() != saved.Cameras.Count)
                throw new InvalidDataException("저장된 레시피 또는 카메라 값이 올바르지 않습니다.");
            _latest = saved;
        }
        catch (Exception ex) when (StorageFailure(ex))
        {
            _warning = $"Wapage Base 표시 이력 읽기 실패 · {ex.Message}";
        }
    }

    public Task<(ST_WAPAGE_BASE_SNAPSHOT? Saved, string? Warning)> ReadAsync(ST_WAPAGE_BASE_CONTEXT source) =>
        Task.Run(() =>
        {
            lock (_gate)
            {
                Load(source.Normalized());
                return (_latest, _warning);
            }
        });

    public Task<string?> RememberAsync(ST_WAPAGE_BASE_CONTEXT source, ST_WAPAGE_SELECTION selection,
        IReadOnlyDictionary<string, double> readback)
    {
        var context = source.Normalized();
        if (!selection.Used || selection.CameraMask is < 1 or > 15 || string.IsNullOrWhiteSpace(context.RecipeId))
            return Task.FromResult<string?>("Wapage Base 이력 저장 제외 · 레시피 또는 카메라 선택을 확인하세요.");

        // Copy only verified PROCESS_WAPAGE_ALIGNBASE values. Zero is a valid pixel coordinate.
        var at = DateTimeOffset.Now;
        var pairs = new Dictionary<int, ST_WAPAGE_BASE_PAIR>();
        foreach (var group in CAlignWapageService.SelectedPoints(selection).GroupBy(p => p.Camera))
        {
            if (!readback.TryGetValue(group.Single(p => p.Axis == "X").BaseId, out var x) || !Valid(x) ||
                !readback.TryGetValue(group.Single(p => p.Axis == "Y").BaseId, out var y) || !Valid(y))
                return Task.FromResult<string?>($"Wapage Base 이력 저장 제외 · CAM{group.Key} X/Y 확인 실패");
            pairs.Add(group.Key, new(group.Key, x, y, at));
        }

        return Task.Run<string?>(() =>
        {
            lock (_gate)
            {
                Load(context);
                // Never replace a temporarily unreadable file with just the selected cameras.
                if (_latest is null && _warning is not null) return _warning;
                if (_latest is not null)
                    foreach (var old in _latest.Cameras) pairs.TryAdd(old.Camera, old);

                _latest = new(context, pairs.Values.OrderBy(p => p.Camera).ToArray());
                _warning = null;
                try
                {
                    store?.SaveBase(_latest);
                    return null;
                }
                catch (Exception ex) when (StorageFailure(ex))
                {
                    return _warning = $"Wapage Base 이력 저장 실패 · 재시작 후 Load 필요 · {ex.Message}";
                }
            }
        });
    }
}
