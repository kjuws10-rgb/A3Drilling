namespace Drilling.UI.Views;

using System.IO;
using System.Windows.Media;

public sealed record CSampleCellPreviewLabel(
    int CellNo,
    double CanvasCenterX,
    double CanvasCenterY,
    double DesignWidth,
    double DesignHeight)
{
    public double Height => 16.0;
    public bool IsSelected { get; init; }
    public bool HasSelectedShots { get; init; }
}

public sealed record CSampleInspectionShot(int CellNo, int ShotNo);
public sealed record CSampleResultMotionProgress(
    string Operation, string Step, IReadOnlyList<CSampleInspectionShot> Targets,
    CSampleInspectionShot? ActiveShot = null, int? BeamNo = null)
{
    public CSampleReviewResultFrame? DisplayResult { get; init; }
}
public sealed class CSampleReinspectionReloadException(string savedPath, Exception innerException)
    : IOException($"재검사 결과를 저장했지만 다시 열지 못했습니다.\n{savedPath}\n\n{innerException.Message}", innerException)
{
    public string SavedPath { get; } = savedPath;
}
public readonly record struct CSampleReviewPointId(int CellNo, int ShotNo, int HeadNo);
public sealed record CSampleReviewMeasurement(string Judge, double? XUm, double? YUm)
{
    public int BeamNo { get; init; }
    public bool IsDirectlyInspected { get; init; } = true;
}
public enum ENSampleResultCopyAxes { X, Y, XY }
public enum ENSampleOffsetMethod { Direct, Rough, Fine }
public enum ENSampleOffsetApplyMode { Replace, Accumulate }
public sealed record CSampleOffsetDisplayValue(double XUm, double YUm, bool IsInitialized);
public record CSampleOffsetApplyPreview(ENSampleOffsetApplyMode Mode, string BasisFileName,
    IReadOnlyDictionary<CSampleReviewPointId, CSampleOffsetDisplayValue> Offsets, int UpdatedShotCount);
public sealed record CSampleReviewResultFrame(
    string RecipeId, string RunId, string Mode, int BeamNo,
    IReadOnlyDictionary<CSampleReviewPointId, CSampleReviewMeasurement?> Shots)
{
    public string FilePath { get; init; } = "";
    public string InspectionSummary { get; init; } = "";
    public ENSampleOffsetMethod? FileOffsetMethod { get; init; }
    public string RoughScope { get; init; } = "";
    public string ResultStatus { get; init; } = "";
    internal ENSampleOffsetMethod NativeOffsetMethod => FileOffsetMethod ?? (Mode switch
    {
        "ROUGH" => ENSampleOffsetMethod.Rough,
        "FINE" => ENSampleOffsetMethod.Fine,
        _ => ENSampleOffsetMethod.Direct
    });
    internal string OffsetMethodLabel => NativeOffsetMethod switch
    {
        ENSampleOffsetMethod.Rough => "ROUGH",
        ENSampleOffsetMethod.Fine => "FINE",
        _ => "1:1"
    };
    public int GetShotBeam(CSampleReviewPointId point) =>
        Shots.GetValueOrDefault(point) is { BeamNo: > 0 } measurement ? measurement.BeamNo : BeamNo;
}

public sealed record CSampleInspectionTarget(
    string ShotKey,
    int HeadNo,
    int CellNo,
    string ShotName);

public sealed record CSampleInspectionPreviewRequest(
    string Mode,
    IReadOnlyCollection<int> HeadNos,
    bool UseHeadCellScope,
    int FineLineCount,
    string InspectionMethod,
    int BeamNo,
    IReadOnlyCollection<CSampleInspectionShot> SelectedShots)
{
    public IReadOnlyCollection<string> RoughRepresentativeShotKeys { get; init; } = [];
}

public sealed record CSampleInspectionPreview(
    ImageSource? Image,
    ImageSource? OverlayImage,
    IReadOnlyList<CSampleCellPreviewLabel> CellLabels,
    string Summary)
{
    public IReadOnlyList<CSampleInspectionTarget> Targets { get; init; } = [];
    public IReadOnlyList<CSampleInspectionTarget> DisplayShots { get; init; } = [];
    public IReadOnlyList<CSampleInspectionTarget> SelectableShots { get; init; } = [];
    public string? ValidationMessage { get; init; }
    public static CSampleInspectionPreview Empty(string summary) => new(null, null, [], summary);
}

public sealed record CSampleReviewViewerSnapshot(
    ImageSource? GlassImage,
    ImageSource? OverlayImage,
    IReadOnlyList<CSampleCellPreviewLabel> CellLabels,
    string Summary,
    int SelectedCellNo,
    string ShotViewTitle,
    object ShotRows,
    int ShotRowCount)
{
    public bool HasShotRows => ShotRowCount > 0;

    public static CSampleReviewViewerSnapshot Empty(string summary) =>
        new(null, null, [], summary, 0, "SHOT VIEW", Array.Empty<object>(), 0);
}

public interface ISampleInspectionPreviewProvider
{
    object ReviewViewerCamera { get; }
    Task PrepareSampleInspectionPreviewAsync(CancellationToken cancellationToken = default);
    CSampleInspectionPreview BuildSampleInspectionPreview(CSampleInspectionPreviewRequest request);
    CSampleReviewViewerSnapshot BuildSampleReviewViewer(
        CSampleInspectionPreviewRequest request,
        int selectedCellNo);
    void RefreshSampleReviewViewerCamera(double viewportWidth, double viewportHeight);
    bool IsSampleReviewActive { get; }
    bool CanStopSampleReview { get; }
    CSampleResultMotionProgress? SampleResultMotion { get; }
    CSampleReviewResultFrame? SampleReviewResults { get; }
    event EventHandler? SampleReviewResultsChanged;
    string SampleResultDirectory { get; }
    Task<string?> StartSampleReviewAsync(CSampleInspectionPreviewRequest request, string recipeId, string runId);
    void StopSampleReview();
    Task<CSampleReviewResultFrame> OpenSampleResultAsync(string? path, string recipeId, string runId);
    Task<IReadOnlyDictionary<CSampleReviewPointId, CManualInspectionUiOffset>> CalculateSampleOffsetPreviewAsync(
        CSampleReviewResultFrame frame, ENSampleOffsetMethod method, CancellationToken token);
    Task<CSampleOffsetApplyPreview> BuildSampleOffsetApplyPreviewAsync(CSampleReviewResultFrame frame,
        IReadOnlyDictionary<CSampleReviewPointId, CManualInspectionUiOffset> calculated, ENSampleOffsetApplyMode mode);
    Task<string?> SaveSampleOffsetApplyPreviewAsync(CSampleReviewResultFrame frame, CSampleOffsetApplyPreview preview);
    Task<bool> RunSampleOffsetHistoryActionAsync(bool initialize);
    Task<CSampleReviewResultFrame> EditSampleResultAsync(CSampleReviewResultFrame frame,
        IReadOnlyCollection<CSampleReviewPointId> points, double xMm, double yMm);
    Task<CSampleReviewResultFrame> SetSampleResultJudgeAsync(CSampleReviewResultFrame frame,
        IReadOnlyCollection<CSampleReviewPointId> points, string judge);
    Task<CSampleReviewResultFrame> CopySampleResultAsync(CSampleReviewResultFrame frame,
        CSampleReviewPointId reference, IReadOnlyCollection<CSampleReviewPointId> targets, ENSampleResultCopyAxes axes);
    Task MoveSampleResultShotAsync(CSampleReviewResultFrame frame, CSampleReviewPointId point);
    Task<CSampleReviewResultFrame?> FindSampleResultMarkAsync(CSampleReviewResultFrame frame, CSampleReviewPointId point);
    Task<CSampleReviewResultFrame?> ReinspectSampleResultAsync(CSampleReviewResultFrame frame,
        IReadOnlyCollection<CSampleReviewPointId> points);
}
