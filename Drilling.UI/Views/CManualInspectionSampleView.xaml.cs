namespace Drilling.UI.Views;

using Drilling.UI.Popup;
using Microsoft.Win32;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;

public partial class CManualInspectionSampleView : UserControl
{
    public static readonly DependencyProperty InspectionPreviewProviderProperty = DependencyProperty.Register(
        nameof(InspectionPreviewProvider),
        typeof(ISampleInspectionPreviewProvider),
        typeof(CManualInspectionSampleView),
        new PropertyMetadata(null, InspectionPreviewProviderChanged));

    public ISampleInspectionPreviewProvider? InspectionPreviewProvider
    {
        get => (ISampleInspectionPreviewProvider?)GetValue(InspectionPreviewProviderProperty);
        set => SetValue(InspectionPreviewProviderProperty, value);
    }

    private sealed record ViewChoice(string Basis, int Number)
    {
        public string Label => Basis switch
        {
            "HEAD" => $"H{Number:00}",
            "CELL" when Number == 0 => "ALL",
            _ => $"CELL {Number:00}"
        };
        public override string ToString() => Label;
    }

    private sealed class InspectionHeadChoice(int number, bool isSelected)
    {
        public int Number { get; } = number;
        public string Label => $"H{Number:00}";
        public bool IsSelected { get; set; } = isSelected;
    }

    private sealed record InspectionProjection(
        CManualInspectionUiPoint[] Points,
        HashSet<string> PointKeys,
        HashSet<string> TargetKeys);

    private sealed record PreviewPointIndex(
        IReadOnlyDictionary<string, CManualInspectionUiPoint> ByUiKey,
        IReadOnlyDictionary<string, CManualInspectionUiPoint> ByPlanKey);

    private const string ResultEditMode = "RESULT EDIT";
    private static readonly string[] InspectionModes = ["ROUGH", "FINE", "ALL SHOT", "SELECT SHOT", "SELECT LINE", ResultEditMode];
    private const double GlassLineToleranceMm = 0.001;

    private IManualInspectionController? _controller;
    private int _viewGeneration;
    private WeakReference<IManualInspectionController>? _workspaceController;
    private CManualInspectionUiSnapshot _snapshot = new();
    private readonly HashSet<string> _selected = new(StringComparer.Ordinal);
    private readonly HashSet<int> _inspectionHeads = [];
    private string? _focusKey;
    private string _workspaceIdentity = "";
    private string _viewChoiceSignature = "";
    private string? _inspectionHeadSignature;
    private string _viewBasis = "CELL";
    private string _inspectionMode = "ROUGH";
    private string _selectionScope = "CELL";
    private int _selectedCell;
    private int _selectedHead;
    private bool _inspectionFilterEnabled;
    private int _refreshPending;
    private bool _attached;
    private bool _updating;
    private bool _resultDispersion;
    private bool _offsetDispersion;
    private bool _offsetCollapsed = true;
    private string _levelLegendSignature = "";
    private IReadOnlyList<CManualInspectionUiPoint>? _offsetScatterSource;
    private IReadOnlyList<CManualInspectionUiPoint> _offsetScatterPoints = [];
    private string _offsetScatterScope = "";
    private bool _resultAxisInitialized;
    private bool _offsetAxisInitialized;
    private bool _syncingMapScroll;
    private bool _resetMapScrollPending;
    private int _mapCanvasUpdatePending;
    private string _mapCanvasScope = "";
    private CancellationTokenSource? _inspectionPreviewPreparationCancellation;
    private CSampleInspectionPreview _inspectionPreview = CSampleInspectionPreview.Empty("");
    private ISampleInspectionPreviewProvider? _inspectionPreviewCacheProvider;
    private IReadOnlyList<CManualInspectionUiPoint>? _inspectionPreviewCacheSource;
    private string _inspectionPreviewRequestSignature = "";
    private readonly Dictionary<(string Scope, int HeadNo, int CellNo), string> _roughRepresentativeOverrides = [];
    private IReadOnlyList<CManualInspectionUiPoint>? _basisPointSource;
    private string _basisPointCacheKey = "";
    private CManualInspectionUiPoint[] _basisPointCache = [];
    private IReadOnlyList<CManualInspectionUiPoint>? _inspectionProjectionSource;
    private CSampleInspectionPreview? _inspectionProjectionPreview;
    private string _inspectionProjectionMode = "";
    private int _inspectionProjectionBeam;
    private HashSet<string> _inspectionProjectionSelection = new(StringComparer.Ordinal);
    private InspectionProjection _inspectionProjection = new([], new(StringComparer.Ordinal), new(StringComparer.Ordinal));
    private IReadOnlyList<CManualInspectionUiPoint>? _resultPointBasisSource;
    private InspectionProjection? _resultPointProjection;
    private CManualInspectionUiPoint[] _filteredResultPointCache = [];
    private IReadOnlyList<CManualInspectionUiPoint> _renderedResultPoints = [];
    private IReadOnlyList<CManualInspectionUiPoint> _resultLayoutPoints = [];
    private IReadOnlyList<CManualInspectionUiPoint> _renderedOffsetPoints = [];
    private CManualInspectionReviewViewerWindow? _reviewViewerWindow;
    private bool _sampleStartClickInProgress;
    private bool _sampleResultPending;
    private CSampleReviewResultFrame? _loadedSampleResult;
    private CSampleReviewResultFrame? _sampleDisplayFrame;
    private readonly Dictionary<string, (CManualInspectionUiPoint Source, CSampleReviewMeasurement? Result, CManualInspectionUiPoint Display)> _sampleDisplayPoints = new(StringComparer.Ordinal);

    public Func<string, string, bool> RoughReferenceConfirmation { get; set; } =
        (title, message) => CRecipeConfirmDialog.ShowConfirmation(title, message, "변경");
    public Action<string, string> FineSelectionBlockedNotice { get; set; } =
        (title, message) => CRecipeConfirmDialog.ShowWarning(title, message);

    public CManualInspectionSampleView()
    {
        InitializeComponent();
        InspectionModeSelector.ItemsSource = InspectionModes;
        InspectionModeSelector.SelectedItem = _inspectionMode;
        BeamSelector.ItemsSource = Enumerable.Range(1, 16).ToArray();
        BeamSelector.SelectedItem = 11;
        ResultLevelSelector.ItemsSource = new[] { "L1", "L2", "L3", "L4" };
        ResultLevelSelector.SelectedIndex = 0;
        ResultMap.SelectionRequested += ResultMap_SelectionRequested;
        ResultMap.CellRequested += ResultMap_CellRequested;
        ResultMap.OperationMenuFactory = BuildSampleResultOperationMenu;
        ResultScatter.SelectionRequested += ResultMap_SelectionRequested;
        IsVisibleChanged += (_, _) =>
        {
            ++_viewGeneration;
            if (!IsLoaded || !IsVisible) return;
            Refresh();
            if (_inspectionPreviewPreparationCancellation is null)
                _ = PrepareInspectionPreviewAsync();
        };
        UpdateInspectionOptions();
        UpdateOffsetCollapse();
    }

    private static void InspectionPreviewProviderChanged(DependencyObject target, DependencyPropertyChangedEventArgs e)
    {
        if (target is not CManualInspectionSampleView view || !view.IsInitialized) return;
        if (view.IsLoaded)
        {
            if (e.OldValue is ISampleInspectionPreviewProvider previous)
                previous.SampleReviewResultsChanged -= view.SampleReviewResultsChanged;
            if (e.NewValue is ISampleInspectionPreviewProvider next)
                next.SampleReviewResultsChanged += view.SampleReviewResultsChanged;
        }
        view.InvalidateInspectionPreviewCache();
        view.ClearSampleOffsetPreview();
        if (!view.IsLoaded || !view.IsVisible)
        {
            view._inspectionPreviewPreparationCancellation?.Cancel();
            view._inspectionPreviewPreparationCancellation?.Dispose();
            view._inspectionPreviewPreparationCancellation = null;
            return;
        }
        view.Refresh();
        _ = view.PrepareInspectionPreviewAsync();
    }

    private async void View_Loaded(object sender, RoutedEventArgs e)
    {
        if (InspectionPreviewProvider is { } provider)
            provider.SampleReviewResultsChanged += SampleReviewResultsChanged;
        AttachController();
        UpdateViewModes();
        if (!IsVisible) return;
        Refresh();
        await PrepareInspectionPreviewAsync();
    }

    private void View_Unloaded(object sender, RoutedEventArgs e)
    {
        ClearSampleOffsetPreview();
        if (InspectionPreviewProvider is { } provider)
            provider.SampleReviewResultsChanged -= SampleReviewResultsChanged;
        _inspectionPreviewPreparationCancellation?.Cancel();
        _inspectionPreviewPreparationCancellation?.Dispose();
        _inspectionPreviewPreparationCancellation = null;
        _reviewViewerWindow?.Close();
        _reviewViewerWindow = null;
        DetachController();
    }

    private async Task PrepareInspectionPreviewAsync()
    {
        _inspectionPreviewPreparationCancellation?.Cancel();
        _inspectionPreviewPreparationCancellation?.Dispose();
        var cancellation = new CancellationTokenSource();
        _inspectionPreviewPreparationCancellation = cancellation;
        var provider = InspectionPreviewProvider;
        if (provider is null) return;
        try
        {
            await provider.PrepareSampleInspectionPreviewAsync(cancellation.Token);
            if (!cancellation.IsCancellationRequested && IsLoaded && IsVisible
                && ReferenceEquals(provider, InspectionPreviewProvider))
            {
                InvalidateInspectionPreviewCache();
                Refresh();
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            if (!cancellation.IsCancellationRequested && IsLoaded)
                GlassCellPreviewSummary.Text = $"INSPECTION 도면을 불러올 수 없습니다. {error.Message}";
        }
    }

    private void View_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        ++_viewGeneration;
        DetachController();
        _controller = DataContext as IManualInspectionController;
        if (IsLoaded) AttachController();
        // Bindings can change even while another Correction tab is active.
        if (_controller is not null)
        {
            _inspectionPreviewPreparationCancellation?.Cancel();
            _inspectionPreviewPreparationCancellation?.Dispose();
            _inspectionPreviewPreparationCancellation = null;
        }
        if (!IsInitialized || !IsLoaded || !IsVisible) return;
        Refresh();
        if (_controller is not null) _ = PrepareInspectionPreviewAsync();
    }

    private void AttachController()
    {
        _controller = DataContext as IManualInspectionController;
        if (_controller is null || _attached) return;
        _controller.Changed += Controller_Changed;
        _attached = true;
    }

    private void DetachController()
    {
        if (_controller is not null && _attached) _controller.Changed -= Controller_Changed;
        _attached = false;
    }

    private void Controller_Changed(object? sender, EventArgs e)
    {
        if (Dispatcher.CheckAccess()) { if (IsVisible) Refresh(); return; }
        if (Interlocked.Exchange(ref _refreshPending, 1) != 0) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            Interlocked.Exchange(ref _refreshPending, 0);
            if (IsVisible) Refresh();
        }));
    }

    private void Refresh()
    {
        if (!IsInitialized || _updating) return;
        _updating = true;
        try
        {
            _snapshot = _controller?.Snapshot ?? new();
            // The view may temporarily lose its DataContext when another tab opens.
            // Only a replacement controller starts a different recipe workspace.
            if (_controller is not null && (_workspaceController is null
                || !_workspaceController.TryGetTarget(out var previous) || !ReferenceEquals(previous, _controller)))
            {
                _workspaceController = new(_controller);
                _workspaceIdentity = "";
                _mapCanvasScope = "";
                _loadedSampleResult = null;
                _sampleCopyReference = null;
                _sampleDisplayFrame = null;
                _sampleDisplayPoints.Clear();
                InvalidateInspectionPreviewCache();
                if (_inspectionMode == ResultEditMode) ResetResultEditViewFilters();
                _reviewViewerWindow?.Close();
                _reviewViewerWindow = null;
            }
            var identity = _snapshot.RecipeId + "|" + _snapshot.RunId + "|" + _snapshot.CoordinateSignature;
            var cells = _snapshot.Points.Select(point => point.CellNo)
                .Concat(_snapshot.CellLayouts.Select(cell => cell.CellNo))
                .Where(cell => cell > 0).Distinct().OrderBy(cell => cell).ToArray();
            var heads = _snapshot.Points.Select(point => point.HeadNo)
                .Where(head => head > 0).Distinct().OrderBy(head => head).ToArray();
            if (_workspaceIdentity != identity)
            {
                ClearSampleOffsetPreview();
                _workspaceIdentity = identity;
                _selectedCell = cells.FirstOrDefault();
                _selectedHead = heads.FirstOrDefault();
                _inspectionHeads.Clear();
                var firstHead = heads.FirstOrDefault();
                if (firstHead > 0) _inspectionHeads.Add(firstHead);
                _inspectionHeadSignature = null;
                _selected.Clear();
                _focusKey = null;
                _roughRepresentativeOverrides.Clear();
                _inspectionPreview = CSampleInspectionPreview.Empty("");
            }
            if (_selectedCell < 0 || (_selectedCell > 0 && !cells.Contains(_selectedCell))) _selectedCell = cells.FirstOrDefault();
            if (_selectedHead <= 0 || !heads.Contains(_selectedHead)) _selectedHead = heads.FirstOrDefault();
            _inspectionHeads.RemoveWhere(head => !heads.Contains(head));

            var allowAllCells = _inspectionFilterEnabled || _inspectionMode == ResultEditMode;
            if (_viewBasis == "CELL" && !allowAllCells && _selectedCell == 0)
                _selectedCell = cells.FirstOrDefault();
            var viewValues = _viewBasis == "HEAD"
                ? heads
                : allowAllCells ? new[] { 0 }.Concat(cells).ToArray() : cells;
            var selectedViewNumber = _viewBasis == "HEAD" ? _selectedHead : _selectedCell;
            var signature = _viewBasis + "|" + string.Join(",", viewValues);
            if (_viewChoiceSignature != signature)
            {
                _viewChoiceSignature = signature;
                var choices = viewValues.Select(number => new ViewChoice(_viewBasis, number)).ToArray();
                CellSelector.ItemsSource = choices;
                CellSelector.SelectedItem = choices.FirstOrDefault(choice => choice.Number == selectedViewNumber);
            }
            else if (CellSelector.SelectedItem is not ViewChoice choice || choice.Number != selectedViewNumber || choice.Basis != _viewBasis)
            {
                CellSelector.SelectedItem = (CellSelector.ItemsSource as IEnumerable<ViewChoice>)?
                    .FirstOrDefault(item => item.Number == selectedViewNumber && item.Basis == _viewBasis);
            }

            var inspectionHeadSignature = string.Join(",", heads);
            if (_inspectionHeadSignature != inspectionHeadSignature)
            {
                _inspectionHeadSignature = inspectionHeadSignature;
                InspectionHeadItems.ItemsSource = heads
                    .Select(head => new InspectionHeadChoice(head, _inspectionHeads.Contains(head))).ToArray();
            }
            UpdateInspectionHeadSelectionText();

            CellBasisMode.IsChecked = _viewBasis == "CELL";
            HeadBasisMode.IsChecked = _viewBasis == "HEAD";
            InspectionBasisMode.IsChecked = _inspectionFilterEnabled;
            UpdateInspectionOptions();
            RefreshMaps();
        }
        finally { _updating = false; }
    }

    private void CellSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updating || CellSelector.SelectedItem is not ViewChoice choice || choice.Basis != _viewBasis) return;
        if (_viewBasis == "HEAD")
        {
            if (choice.Number == _selectedHead) return;
            _selectedHead = choice.Number;
        }
        else
        {
            if (choice.Number == _selectedCell) return;
            _selectedCell = choice.Number;
        }
        ClearTransientMapSelection();
        _focusKey = null;
        RefreshMaps();
    }

    private void GlassCellPreviewLabel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: int cellNo }) return;
        if (cellNo <= 0 || !_snapshot.Points.Any(point => point.CellNo == cellNo)) return;
        _selectedCell = cellNo;
        ClearTransientMapSelection();
        _focusKey = null;
        Refresh();
    }

    private void ResultMap_CellRequested(object? sender, int cellNo)
    {
        if (!ResultMap.NavigateCellHeadersOnClick || cellNo <= 0 || !_snapshot.Points.Any(point => point.CellNo == cellNo)) return;
        _viewBasis = "CELL";
        _selectedCell = cellNo;
        _viewChoiceSignature = "";
        ClearTransientMapSelection();
        _focusKey = null;
        Refresh();
    }

    private void CellBasisMode_Click(object sender, RoutedEventArgs e) => SetViewBasis("CELL");
    private void HeadBasisMode_Click(object sender, RoutedEventArgs e) => SetViewBasis("HEAD");
    private void InspectionBasisMode_Click(object sender, RoutedEventArgs e)
    {
        _inspectionFilterEnabled = InspectionBasisMode.IsChecked == true;
        if (_inspectionMode == ResultEditMode)
        {
            RefreshResultEditViewFilters();
            return;
        }
        if (!_inspectionFilterEnabled && _viewBasis == "CELL" && _selectedCell == 0)
            _selectedCell = _snapshot.Points.Select(point => point.CellNo).Where(cell => cell > 0).Distinct().Order().FirstOrDefault();
        _viewChoiceSignature = "";
        Refresh();
    }

    private bool ResultEditOnlyNg => _inspectionMode == ResultEditMode && OnlyNgBasisMode.IsChecked == true;
    private int ResultEditLevel => _inspectionMode == ResultEditMode && ResultLevelBasisMode.IsChecked == true
        ? ResultLevelSelector.SelectedIndex : -1;
    private bool HasResultScopeFilter => _inspectionFilterEnabled || ResultEditOnlyNg;

    private void ResultEditViewFilter_Click(object sender, RoutedEventArgs e) => RefreshResultEditViewFilters();

    private void ResultLevelSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ResultEditLevel >= 0) RefreshResultEditViewFilters();
    }

    private void RefreshResultEditViewFilters()
    {
        if (_inspectionMode != ResultEditMode) return;
        ResultLevelSelector.Visibility = ResultLevelBasisMode.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        RefreshMapsCore(resultOnly: true);
        RefreshOpenReviewViewerRequest();
    }

    private void ResetResultEditViewFilters()
    {
        _inspectionFilterEnabled = false;
        OnlyNgBasisMode.IsChecked = false;
        ResultLevelBasisMode.IsChecked = false;
        ResultLevelSelector.SelectedIndex = 0;
        ResultLevelSelector.Visibility = Visibility.Collapsed;
    }

    private void SetViewBasis(string basis)
    {
        if (_viewBasis == basis) return;
        _viewBasis = basis;
        _viewChoiceSignature = "";
        ClearTransientMapSelection();
        _focusKey = null;
        Refresh();
    }

    private void InspectionModeSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (InspectionModeSelector.SelectedItem is not string mode) return;
        var previousMode = _inspectionMode;
        if (previousMode != mode)
        {
            ClearSampleOffsetPreview();
            _selected.Clear();
            _focusKey = null;
        }
        _inspectionMode = mode;
        if (previousMode != mode && mode == "FINE")
            FlyingMethod.IsChecked = true;
        if (mode == ResultEditMode || previousMode == ResultEditMode)
        {
            ResetResultEditViewFilters();
            if (mode == ResultEditMode)
            {
                _viewBasis = "CELL";
                _selectedCell = 0;
            }
            UpdateInspectionOptions();
            Refresh();
            RefreshOpenReviewViewerRequest();
            return;
        }
        UpdateInspectionOptions();
        RefreshInspectionView();
    }

    private static bool UsesModeDefinedInspectionTargets(string mode) =>
        mode is "ROUGH" or "FINE" or "ALL SHOT";

    private void ClearTransientMapSelection()
    {
        // SELECT 모드의 선택은 화면 강조가 아니라 실제 검사 대상이다.
        // CELL/HEAD/ALL 보기 이동만으로 검사 대상까지 지우지 않는다.
        if (_inspectionMode is not ("SELECT SHOT" or "SELECT LINE"))
            _selected.Clear();
    }

    private void InspectionHeadToggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton { Tag: int head } toggle) return;
        if (toggle.IsChecked == true) _inspectionHeads.Add(head);
        else _inspectionHeads.Remove(head);
        UpdateInspectionHeadSelectionText();
        RefreshInspectionView();
    }

    private void UpdateInspectionHeadSelectionText()
    {
        if (!IsInitialized) return;
        var heads = _inspectionHeads.Order().ToArray();
        InspectionHeadSelectionText.Text = heads.Length switch
        {
            0 => "선택 없음",
            <= 3 => string.Join(", ", heads.Select(head => $"H{head:00}")),
            _ => $"H{heads[0]:00} 외 {heads.Length - 1}"
        };
    }

    private void RoughScope_Click(object sender, RoutedEventArgs e)
    {
        UpdateInspectionOptions();
        RefreshInspectionView();
    }

    private void InspectionOption_Click(object sender, RoutedEventArgs e) => RefreshInspectionView();
    private void BeamSelector_SelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshInspectionView();

    private void SelectionScope_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton button) return;
        var scope = button.Name switch
        {
            nameof(SelectionGlassScope) => "GLASS",
            nameof(SelectionHeadScope) => "HEAD",
            _ => "CELL"
        };
        if (_selectionScope == scope) return;
        _selectionScope = scope;
        _selected.Clear();
        _focusKey = null;
        RefreshMaps();
    }

    private void RefreshInspectionView()
    {
        if (!IsInitialized || _updating) return;
        if (UsesModeDefinedInspectionTargets(_inspectionMode))
        {
            // MODE뿐 아니라 ROUGH HEAD/기준, FINE LINE, METHOD, BEAM이 바뀌어도
            // 검사 대상은 조건에서 다시 결정된다. 이전 수동 선택 테두리는 남기지 않는다.
            _selected.Clear();
            _focusKey = null;
        }
        RefreshMaps();
    }

    private void UpdateInspectionOptions()
    {
        if (!IsInitialized) return;
        var pointOnly = _inspectionMode is "ROUGH" or "SELECT SHOT";
        var flyingOnly = _inspectionMode == "SELECT LINE";
        PtoPMethod.IsEnabled = !flyingOnly;
        FlyingMethod.IsEnabled = !pointOnly;
        if (pointOnly) PtoPMethod.IsChecked = true;
        if (flyingOnly) FlyingMethod.IsChecked = true;
        RoughOptionsPanel.Visibility = _inspectionMode == "ROUGH" ? Visibility.Visible : Visibility.Collapsed;
        FineOptionsPanel.Visibility = _inspectionMode == "FINE" ? Visibility.Visible : Visibility.Collapsed;
        SelectionOptionsPanel.Visibility = _inspectionMode is "SELECT SHOT" or "SELECT LINE"
            ? Visibility.Visible
            : Visibility.Collapsed;
        var editing = _inspectionMode == ResultEditMode;
        ResultEditFilesPanel.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
        ResultEditDetailsPanel.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
        ResultEditCopyReferencePanel.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
        InspectionMethodPanel.Visibility = editing ? Visibility.Collapsed : Visibility.Visible;
        ResultEditViewFilters.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ResultMap_SelectionRequested(object? sender, CManualInspectionSelectionEventArgs e)
    {
        if (InspectionPreviewProvider?.IsSampleReviewActive == true) return;
        if (_inspectionMode == ResultEditMode && _sampleResultPending) return;
        if (TryBlockFineSelectionChange(e)) return;
        if (ReferenceEquals(sender, ResultMap) && TryChangeRoughRepresentative(e)) return;
        if (_inspectionMode is "SELECT SHOT" or "SELECT LINE")
        {
            ApplyScopedSelection(e);
            return;
        }
        if (!e.Additive) _selected.Clear();
        var resultKeys = _inspectionMode == ResultEditMode
            ? _renderedResultPoints.Where(IsDirectlyInspectedResultShot).Select(point => point.Key).ToHashSet(StringComparer.Ordinal)
            : null;
        foreach (var key in e.Keys)
        {
            if (resultKeys is not null && !resultKeys.Contains(key)) continue;
            if (e.Toggle && !_selected.Add(key)) _selected.Remove(key);
            else if (!e.Toggle) _selected.Add(key);
        }
        if (e.ClearFocus) _focusKey = null;
        else if (!string.IsNullOrWhiteSpace(e.FocusKey)) _focusKey = e.FocusKey;
        RefreshMaps();
        if (_inspectionMode == ResultEditMode) RefreshOpenReviewViewerRequest();
    }

    private void SampleReviewResultsChanged(object? sender, EventArgs e)
    {
        if (IsVisible) RefreshMapsCore(resultOnly: true);
    }

    private void ApplyScopedSelection(CManualInspectionSelectionEventArgs e)
    {
        var expanded = ExpandScopedSelectionKeys(e.Keys);
        if (!e.Additive) _selected.Clear();
        if (e.Toggle && expanded.Count > 0 && expanded.All(_selected.Contains))
            _selected.ExceptWith(expanded);
        else
            _selected.UnionWith(expanded);

        if (e.ClearFocus) _focusKey = null;
        else if (!string.IsNullOrWhiteSpace(e.FocusKey)) _focusKey = e.FocusKey;
        RefreshMaps();
    }

    private HashSet<string> ExpandScopedSelectionKeys(IReadOnlyList<string> requestedKeys)
    {
        var requested = requestedKeys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidates = _snapshot.Points
            .Where(point => IsInspectionCandidate(point) && !point.IsMasked)
            .DistinctBy(point => point.Key, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var anchors = candidates.Where(point => requested.Contains(point.Key)).ToArray();
        if (anchors.Length == 0) return new(StringComparer.OrdinalIgnoreCase);

        var models = BuildCellModelIdentities(candidates);
        if (_inspectionMode == "SELECT SHOT")
        {
            if (_selectionScope == "CELL")
                return anchors.Select(point => point.Key)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (_selectionScope == "GLASS")
            {
                var locations = anchors.Select(point => (
                    Model: models.GetValueOrDefault(point.CellNo), point.Row, point.Column, point.BeamNo)).ToHashSet();
                return candidates.Where(point => locations.Contains((
                        models.GetValueOrDefault(point.CellNo), point.Row, point.Column, point.BeamNo)))
                    .Select(point => point.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            }

            var headLocations = anchors.Select(point => (
                point.HeadNo, Model: models.GetValueOrDefault(point.CellNo), point.Row, point.Column, point.BeamNo)).ToHashSet();
            return candidates.Where(point => headLocations.Contains((
                    point.HeadNo, models.GetValueOrDefault(point.CellNo), point.Row, point.Column, point.BeamNo)))
                .Select(point => point.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        if (_selectionScope == "CELL")
        {
            var cellLines = anchors.Select(point => (point.CellNo, point.Row, point.BeamNo)).ToHashSet();
            return candidates.Where(point => cellLines.Contains((point.CellNo, point.Row, point.BeamNo)))
                .Select(point => point.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        if (_selectionScope == "HEAD")
        {
            var headLines = anchors.Select(point => (
                point.HeadNo, Model: models.GetValueOrDefault(point.CellNo), point.Row, point.BeamNo)).ToHashSet();
            return candidates.Where(point => headLines.Contains((
                    point.HeadNo, models.GetValueOrDefault(point.CellNo), point.Row, point.BeamNo)))
                .Select(point => point.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        var glassLineYs = anchors.Select(point => point.DesignYmm).Distinct().Order().ToArray();
        bool IsSelectedGlassLine(double designY)
        {
            var index = Array.BinarySearch(glassLineYs, designY);
            if (index >= 0) return true;
            index = ~index;
            return index < glassLineYs.Length && Math.Abs(glassLineYs[index] - designY) <= GlassLineToleranceMm
                || index > 0 && Math.Abs(glassLineYs[index - 1] - designY) <= GlassLineToleranceMm;
        }
        var selectedBeams = anchors.Select(point => point.BeamNo).ToHashSet();
        return candidates.Where(point => selectedBeams.Contains(point.BeamNo) && IsSelectedGlassLine(point.DesignYmm))
            .Select(point => point.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private Dictionary<int, string> BuildCellModelIdentities(
        IReadOnlyList<CManualInspectionUiPoint> points)
    {
        var explicitModels = _snapshot.CellLayouts
            .Where(layout => layout.CellNo > 0 && layout.ModelType > 0)
            .GroupBy(layout => layout.CellNo)
            .ToDictionary(group => group.Key, group => $"MODEL:{group.First().ModelType}");
        var result = new Dictionary<int, string>(explicitModels);
        foreach (var cell in points.GroupBy(point => point.CellNo))
        {
            if (result.ContainsKey(cell.Key)) continue;
            var rows = cell.Max(point => point.Row) + 1;
            var columns = cell.Max(point => point.Column) + 1;
            result[cell.Key] = $"GRID:{rows}x{columns}";
        }
        return result;
    }

    private bool TryBlockFineSelectionChange(CManualInspectionSelectionEventArgs e)
    {
        if (_inspectionMode != "FINE" || e.Keys.Count == 0)
            return false;

        var requestedKeys = e.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidates = _snapshot.Points.Where(point => requestedKeys.Contains(point.Key))
            .DistinctBy(point => point.Key, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (candidates.Length == 0)
            return true;

        var fineTargets = GetInspectionProjection().TargetKeys;
        var additions = candidates.Count(candidate => !fineTargets.Contains(candidate.Key));
        var removals = e.Toggle ? candidates.Count(candidate => fineTargets.Contains(candidate.Key)) : 0;
        if (additions == 0 && removals == 0)
            return false;

        FineSelectionBlockedNotice(
            "FINE 검사 대상 변경 불가",
            "FINE MODE에서는 검사 대상 SHOT을 추가하거나 해제할 수 없습니다.\n\n" +
            "검사 대상을 직접 변경하려면 MODE를 SELECT SHOT 또는 SELECT LINE으로 변경해 주세요.");
        return true;
    }

    private bool TryChangeRoughRepresentative(CManualInspectionSelectionEventArgs e)
    {
        if (_inspectionMode != "ROUGH" || e.Keys.Count != 1 || e.Additive || e.Toggle)
            return false;

        var requestedPoint = _snapshot.Points.FirstOrDefault(point =>
            point.Key.Equals(e.Keys[0], StringComparison.OrdinalIgnoreCase));
        if (requestedPoint is null)
            return false;
        var candidate = _inspectionPreview.SelectableShots.FirstOrDefault(shot =>
            PreviewTargetMatchesPoint(shot, requestedPoint));
        if (candidate is null)
            return false;

        var headCellScope = RoughHeadCellScope.IsChecked == true;
        var current = _inspectionPreview.Targets.FirstOrDefault(shot =>
            shot.HeadNo == candidate.HeadNo && (!headCellScope || shot.CellNo == candidate.CellNo));
        if (current is null || SamePreviewTarget(current, candidate))
            return false;

        var message = headCellScope
            ? $"H{candidate.HeadNo:00}가 가공하는 CELL {candidate.CellNo:00}의 ROUGH 측정 기준 SHOT을 {current.ShotName} → {candidate.ShotName}로 변경하시겠습니까?"
            : $"H{candidate.HeadNo:00}의 ROUGH 측정 기준 SHOT을 CELL {current.CellNo:00} {current.ShotName} → CELL {candidate.CellNo:00} {candidate.ShotName}로 변경하시겠습니까?";
        if (!RoughReferenceConfirmation("ROUGH 기준 SHOT 변경", message))
            return true;

        var scope = headCellScope ? "HEAD_CELL" : "HEAD";
        _roughRepresentativeOverrides[(scope, candidate.HeadNo, headCellScope ? candidate.CellNo : 0)] = candidate.ShotKey;
        _selected.Clear();
        _focusKey = null;
        RefreshMaps();
        return true;
    }

    private void ResultMapMode_Click(object sender, RoutedEventArgs e) => SetResultMode(false);
    private void ResultDispersionMode_Click(object sender, RoutedEventArgs e) => SetResultMode(true);
    private void OffsetMapMode_Click(object sender, RoutedEventArgs e) => SetOffsetMode(false);
    private void OffsetDispersionMode_Click(object sender, RoutedEventArgs e) => SetOffsetMode(true);
    private void OffsetCollapse_Click(object sender, RoutedEventArgs e) => SetOffsetCollapsed(true);
    private void OffsetExpand_Click(object sender, RoutedEventArgs e) => SetOffsetCollapsed(false);
    private void ResultScatterAxisApply_Click(object sender, RoutedEventArgs e) => ApplyScatterAxis(
        ResultScatter, ResultScatterMinInput, ResultScatterMaxInput, ResultScatterUnitInput);
    private void OffsetScatterAxisApply_Click(object sender, RoutedEventArgs e) => ApplyScatterAxis(
        OffsetScatter, OffsetScatterMinInput, OffsetScatterMaxInput, OffsetScatterUnitInput);

    private void SetResultMode(bool dispersion)
    {
        if (_resultDispersion == dispersion) return;
        _resultDispersion = dispersion;
        UpdateViewModes();
        RefreshMapsCore(resultOnly: true);
    }

    private void SetOffsetMode(bool dispersion)
    {
        if (_offsetDispersion == dispersion) return;
        _offsetDispersion = dispersion;
        UpdateViewModes();
        RefreshMaps();
    }

    private void SetOffsetCollapsed(bool collapsed)
    {
        if (_offsetCollapsed == collapsed) return;
        _offsetCollapsed = collapsed;
        UpdateOffsetCollapse();
        if (!collapsed) RefreshMaps();
    }

    private void UpdateViewModes()
    {
        if (!IsInitialized) return;
        UpdateGlassCellPreviewVisibility(false);
        ResultMapScrollViewer.Visibility = _resultDispersion ? Visibility.Collapsed : Visibility.Visible;
        ResultScatter.Visibility = _resultDispersion ? Visibility.Visible : Visibility.Collapsed;
        OffsetMapScrollViewer.Visibility = _offsetDispersion ? Visibility.Collapsed : Visibility.Visible;
        OffsetScatter.Visibility = _offsetDispersion ? Visibility.Visible : Visibility.Collapsed;
        ResultMapMode.IsChecked = !_resultDispersion;
        ResultDispersionMode.IsChecked = _resultDispersion;
        OffsetMapMode.IsChecked = !_offsetDispersion;
        OffsetDispersionMode.IsChecked = _offsetDispersion;
        ResultMapHeaderInfo.Visibility = _resultDispersion ? Visibility.Collapsed : Visibility.Visible;
        ResultScatterAxisPanel.Visibility = _resultDispersion ? Visibility.Visible : Visibility.Collapsed;
        ResultSummaryText.Visibility = Visibility.Visible;
        OffsetSummaryText.Visibility = Visibility.Visible;
        OffsetScatterAxisPanel.Visibility = _offsetDispersion ? Visibility.Visible : Visibility.Collapsed;
        UpdateOffsetCollapse();
        QueueMapCanvasUpdate(false);
    }

    private void UpdateOffsetCollapse()
    {
        if (!IsInitialized) return;
        UpdateGlassCellPreviewVisibility(false);
        QueueMapCanvasUpdate(false);
    }

    private CManualInspectionUiPoint[] GetScopedPoints()
    {
        var basisPoints = GetBasisPoints();
        if (!_inspectionFilterEnabled) return basisPoints;
        var inspectionKeys = GetInspectionProjection().PointKeys;
        return basisPoints.Where(point => inspectionKeys.Contains(point.Key)).ToArray();
    }

    private CManualInspectionUiPoint[] GetBasisPoints()
    {
        var key = _viewBasis == "HEAD" ? $"HEAD:{_selectedHead}" : $"CELL:{_selectedCell}";
        if (ReferenceEquals(_basisPointSource, _snapshot.Points) && _basisPointCacheKey == key)
            return _basisPointCache;
        _basisPointSource = _snapshot.Points;
        _basisPointCacheKey = key;
        _basisPointCache = (_viewBasis == "HEAD"
            ? _snapshot.Points.Where(point => point.HeadNo == _selectedHead)
            : _selectedCell == 0 ? _snapshot.Points : _snapshot.Points.Where(point => point.CellNo == _selectedCell)).ToArray();
        return _basisPointCache;
    }

    private bool IsAllCellScope() => _viewBasis == "CELL" && _selectedCell == 0;

    private void UpdateGlassCellPreviewVisibility(bool visible)
    {
        GlassCellPreviewHeaderPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        GlassCellPreviewPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        ResultHeaderPanel.Visibility = visible ? Visibility.Collapsed : Visibility.Visible;
        ResultMapPanel.Visibility = visible ? Visibility.Collapsed : Visibility.Visible;
        OffsetAreaColumn.Width = _offsetCollapsed ? new GridLength(58) : new GridLength(1, GridUnitType.Star);
        OffsetHeaderPanel.Visibility = _offsetCollapsed ? Visibility.Collapsed : Visibility.Visible;
        OffsetMapPanel.Visibility = _offsetCollapsed ? Visibility.Collapsed : Visibility.Visible;
        OffsetCollapsedRail.Visibility = _offsetCollapsed ? Visibility.Visible : Visibility.Collapsed;
    }

    private InspectionProjection GetInspectionProjection()
    {
        var selectionSensitive = _inspectionMode is "SELECT SHOT" or "SELECT LINE";
        var previewSensitive = _inspectionMode is "ROUGH" or "FINE";
        var beam = SelectedBeamNo();
        if (ReferenceEquals(_inspectionProjectionSource, _snapshot.Points)
            && _inspectionProjectionMode == _inspectionMode
            && _inspectionProjectionBeam == beam
            && (!previewSensitive || ReferenceEquals(_inspectionProjectionPreview, _inspectionPreview))
            && (!selectionSensitive || _inspectionProjectionSelection.SetEquals(_selected)))
        {
            return _inspectionProjection;
        }

        var layoutPoints = _snapshot.Points
            .Where(point => double.IsFinite(point.DesignXmm) && double.IsFinite(point.DesignYmm))
            .ToArray();

        HashSet<string> targetKeys;
        CManualInspectionUiPoint[] points;
        if (_inspectionMode is "ROUGH" or "FINE")
        {
            var index = BuildPreviewPointIndex(layoutPoints, _inspectionPreview, beam);
            targetKeys = ResolvePreviewPointKeys(_inspectionPreview.Targets, index);
            targetKeys.RemoveWhere(key => index.ByUiKey.TryGetValue(key, out var point) && point.IsMasked);
            if (_inspectionMode == "ROUGH")
            {
                points = layoutPoints.Where(point => !point.IsMasked && targetKeys.Contains(point.Key)).ToArray();
            }
            else
            {
                var displayKeys = ResolvePreviewPointKeys(_inspectionPreview.DisplayShots, index);
                points = layoutPoints.Where(point => targetKeys.Contains(point.Key)
                    || point.IsMasked && displayKeys.Contains(point.Key)).ToArray();
            }
        }
        else
        {
            var candidates = layoutPoints.Where(IsInspectionCandidate);
            points = _inspectionMode switch
            {
                "SELECT SHOT" or "SELECT LINE" => candidates.Where(point => _selected.Contains(point.Key)).ToArray(),
                _ => candidates.ToArray()
            };
            targetKeys = points.Where(point => !point.IsMasked).Select(point => point.Key)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        _inspectionProjectionSource = _snapshot.Points;
        _inspectionProjectionPreview = _inspectionPreview;
        _inspectionProjectionMode = _inspectionMode;
        _inspectionProjectionBeam = beam;
        _inspectionProjectionSelection = selectionSensitive
            ? new HashSet<string>(_selected, StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        _inspectionProjection = new(points,
            points.Select(point => point.Key).ToHashSet(StringComparer.OrdinalIgnoreCase),
            targetKeys);
        return _inspectionProjection;
    }

    private static PreviewPointIndex BuildPreviewPointIndex(CManualInspectionUiPoint[] points,
        CSampleInspectionPreview preview, int beamNo)
    {
        // Resolve only the requested targets. A full glass can have hundreds of thousands
        // of locations but a ROUGH plan usually references just a few of them.
        var requested = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var locations = new Dictionary<(int Cell, int Shot), string>();
        foreach (var target in preview.Targets.Concat(preview.DisplayShots))
        {
            var key = target.ShotKey;
            if (!requested.Add(key)) continue;
            var separator = key.IndexOf("_SHOT", StringComparison.OrdinalIgnoreCase);
            if (separator > 4 && key.StartsWith("CELL", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(key.AsSpan(4, separator - 4), out var cell)
                && int.TryParse(key.AsSpan(separator + 5), out var shot)
                && key.Equals(PlanShotKey(cell, shot), StringComparison.OrdinalIgnoreCase))
                locations[(cell, shot)] = key;
        }

        var byUiKey = new Dictionary<string, CManualInspectionUiPoint>(StringComparer.OrdinalIgnoreCase);
        var byPlanKey = new Dictionary<string, CManualInspectionUiPoint>(StringComparer.OrdinalIgnoreCase);
        int Rank(CManualInspectionUiPoint point) => point.BeamNo == beamNo ? 0 : point.BeamNo == 11 ? 1 : 2;
        foreach (var point in points)
        {
            if (requested.Contains(point.Key)) byUiKey.TryAdd(point.Key, point);
            if (locations.TryGetValue((Math.Max(1, point.CellNo), Math.Max(1, point.ShotNo)), out var key)
                && (!byPlanKey.TryGetValue(key, out var previous) || Rank(point) < Rank(previous)))
                byPlanKey[key] = point;
        }
        // Mask checks use the resolved UI key, including physical-key fallbacks.
        var fallbackKeys = byPlanKey.Values.Where(point => !byUiKey.ContainsKey(point.Key))
            .Select(point => point.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (fallbackKeys.Count > 0)
            foreach (var point in points)
                if (fallbackKeys.Contains(point.Key)) byUiKey.TryAdd(point.Key, point);
        return new(byUiKey, byPlanKey);
    }

    private static HashSet<string> ResolvePreviewPointKeys(
        IEnumerable<CSampleInspectionTarget> targets, PreviewPointIndex index)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in targets)
            if (index.ByUiKey.TryGetValue(target.ShotKey, out var matched)
                || index.ByPlanKey.TryGetValue(target.ShotKey, out matched))
                result.Add(matched.Key);
        return result;
    }

    private static bool PreviewTargetMatchesPoint(
        CSampleInspectionTarget target,
        CManualInspectionUiPoint point) =>
        point.Key.Equals(target.ShotKey, StringComparison.OrdinalIgnoreCase)
        || target.ShotKey.Equals(PlanShotKey(point.CellNo, point.ShotNo), StringComparison.OrdinalIgnoreCase);

    private static bool SamePreviewTarget(CSampleInspectionTarget left, CSampleInspectionTarget right) =>
        left.ShotKey.Equals(right.ShotKey, StringComparison.OrdinalIgnoreCase);

    private static string PlanShotKey(int cellNo, int shotNo) =>
        $"CELL{Math.Max(1, cellNo):000}_SHOT{Math.Max(1, shotNo):0000}";

    private int SelectedFineLineCount() => FineLine7.IsChecked == true ? 7
        : FineLine5.IsChecked == true ? 5
        : FineLine3.IsChecked == true ? 3
        : 1;

    private int SelectedBeamNo() => BeamSelector.SelectedItem is int beam ? beam : 11;
    private string SelectedInspectionMethod() => _inspectionMode switch
    {
        "ROUGH" or "SELECT SHOT" => "PtoP",
        "SELECT LINE" => "FLYING",
        _ => FlyingMethod.IsChecked == true ? "FLYING" : "PtoP"
    };
    private static bool IsInspectionCandidate(CManualInspectionUiPoint point) =>
        point.HeadNo > 0 && double.IsFinite(point.DesignXmm) && double.IsFinite(point.DesignYmm);

    private void RefreshInspectionPreview()
    {
        if (_inspectionMode == ResultEditMode) return;
        var provider = InspectionPreviewProvider;
        if (provider is null)
        {
            _inspectionPreview = CSampleInspectionPreview.Empty("INSPECTION 계산기를 찾을 수 없습니다.");
            InvalidateInspectionPreviewCache();
            return;
        }

        var request = BuildInspectionPreviewRequest();
        var selectionSensitive = _inspectionMode is "SELECT SHOT" or "SELECT LINE";
        var selectedShots = request.SelectedShots;
        var scope = request.UseHeadCellScope ? "HEAD_CELL" : "HEAD";
        var representativeKeys = request.RoughRepresentativeShotKeys;
        var requestSignature = string.Join("|",
            _snapshot.Version,
            _inspectionMode,
            string.Join(",", _inspectionHeads.Order()),
            scope,
            SelectedFineLineCount(),
            SelectedInspectionMethod(),
            SelectedBeamNo(),
            string.Join(",", representativeKeys),
            selectionSensitive ? string.Join(",", selectedShots
                .OrderBy(shot => shot.CellNo).ThenBy(shot => shot.ShotNo)
                .Select(shot => $"{shot.CellNo}:{shot.ShotNo}")) : "");
        if (ReferenceEquals(_inspectionPreviewCacheProvider, provider)
            && ReferenceEquals(_inspectionPreviewCacheSource, _snapshot.Points)
            && _inspectionPreviewRequestSignature == requestSignature)
        {
            return;
        }

        try
        {
            _inspectionPreview = provider.BuildSampleInspectionPreview(request);
        }
        catch (Exception error)
        {
            _inspectionPreview = CSampleInspectionPreview.Empty($"INSPECTION 대상을 계산할 수 없습니다. {error.Message}");
        }
        _inspectionPreviewCacheProvider = provider;
        _inspectionPreviewCacheSource = _snapshot.Points;
        _inspectionPreviewRequestSignature = requestSignature;
    }

    private CSampleInspectionPreviewRequest BuildInspectionPreviewRequest()
    {
        // 자동 규칙은 Provider가 한 번만 계산해 화면, Viewer, 실제 검사 조건을 동일하게 유지한다.
        var selectionSensitive = _inspectionMode is "SELECT SHOT" or "SELECT LINE";
        var selectedShots = selectionSensitive && _selected.Count > 0
            ? _snapshot.Points
                .Where(point => _selected.Contains(point.Key) && point.CellNo > 0 && point.ShotNo > 0)
                .Select(point => new CSampleInspectionShot(point.CellNo, point.ShotNo))
                .Distinct()
                .ToArray()
            : [];
        var scope = RoughHeadCellScope.IsChecked == true ? "HEAD_CELL" : "HEAD";
        var representativeKeys = _roughRepresentativeOverrides
            .Where(item => item.Key.Scope == scope && _inspectionHeads.Contains(item.Key.HeadNo))
            .Select(item => item.Value)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return new(
            _inspectionMode,
            _inspectionHeads.Order().ToArray(),
            RoughHeadCellScope.IsChecked == true,
            SelectedFineLineCount(),
            SelectedInspectionMethod(),
            SelectedBeamNo(),
            selectedShots)
        {
            RoughRepresentativeShotKeys = representativeKeys
        };
    }

    // Wait before opening a confirmation, never queue a confirmed movement or write.
    // An operator may still browse the map or leave this screen while the files are read.
    private async Task<bool> ReadyForInspectionConfirmationAsync()
    {
        var controller = _controller;
        if (controller?.PendingDataRefresh is not { } refresh) return true;
        var generation = _viewGeneration;
        var mode = _inspectionMode;
        var before = _snapshot;
        var ready = await refresh;
        if (generation != _viewGeneration || !IsLoaded || !IsVisible || mode != _inspectionMode
            || !ReferenceEquals(controller, _controller) || InspectionPreviewProvider?.IsSampleReviewActive == true)
            return false;
        var now = controller.Snapshot;
        if (ready && before.RecipeId == now.RecipeId && before.RunId == now.RunId
            && before.CoordinateSignature == now.CoordinateSignature && before.ActiveRevisionId == now.ActiveRevisionId
            && before.SourcePath == now.SourcePath) return true;

        CRecipeConfirmDialog.ShowWarning("검사 데이터 확인", ready
            ? "검사 데이터가 변경되었습니다. 갱신된 맵과 검사 대상을 확인한 후 다시 시도해 주세요."
            : "검사 데이터 갱신을 완료하지 못했습니다. 현재 레시피와 검사 결과를 다시 확인해 주세요.");
        return false;
    }

    private async void ReviewStartButton_Click(object sender, RoutedEventArgs e)
    {
        var provider = InspectionPreviewProvider;
        if (_inspectionMode == ResultEditMode || _sampleStartClickInProgress || _sampleResultPending || _offsetWriteBusy
            || provider is null || provider.IsSampleReviewActive) return;
        _sampleStartClickInProgress = true;
        try
        {
            if (!await ReadyForInspectionConfirmationAsync() || !ReferenceEquals(provider, InspectionPreviewProvider)) return;
            var request = BuildInspectionPreviewRequest();
            var (recipeId, runId) = (_snapshot.RecipeId, _snapshot.RunId);
            await OpenReviewViewerAsync();
            if (!IsLoaded || !ReferenceEquals(provider, InspectionPreviewProvider)) return;
            var path = await provider.StartSampleReviewAsync(request, recipeId, runId);
            if (!string.IsNullOrWhiteSpace(path) && IsLoaded)
            {
                CRecipeConfirmDialog.ShowCompletion("검사 완료",
                    "검사가 완료되었습니다.\n검사 방식에 따라 범위에 포함되는 SHOT들의 OFFSET 계산을 진행합니다.",
                    _reviewViewerWindow is { IsLoaded: true } viewer ? viewer : Window.GetWindow(this));
                _reviewViewerWindow?.Close();
                await OpenSampleResult(path, recipeId, runId);
            }
        }
        catch (Exception error)
        {
            CRecipeConfirmDialog.ShowWarning("SAMPLE 검사 확인", error.Message);
        }
        finally
        {
            _sampleStartClickInProgress = false;
        }
    }

    private void ReviewStopButton_Click(object sender, RoutedEventArgs e)
    {
        if (InspectionPreviewProvider is not { CanStopSampleReview: true } provider) return;
        try { provider.StopSampleReview(); }
        catch (Exception error) { CRecipeConfirmDialog.ShowWarning("SAMPLE 검사 중지 확인", error.Message); }
    }

    private async void SampleResultFile_Click(object sender, RoutedEventArgs e)
    {
        if (_sampleResultPending || _sampleStartClickInProgress || _offsetWriteBusy || InspectionPreviewProvider is not { } provider) return;
        var dialog = new OpenFileDialog { Filter = "Review Result (*.csv)|*.csv", CheckFileExists = true };
        if (Directory.Exists(provider.SampleResultDirectory)) dialog.InitialDirectory = provider.SampleResultDirectory;
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) await OpenSampleResult(dialog.FileName, _snapshot.RecipeId, _snapshot.RunId);
    }

    private async void SampleLastResult_Click(object sender, RoutedEventArgs e)
    {
        if (!_sampleStartClickInProgress) await OpenSampleResult(null, _snapshot.RecipeId, _snapshot.RunId);
    }

    private async Task OpenSampleResult(string? path, string recipeId, string runId)
    {
        if (_sampleResultPending || _offsetWriteBusy || InspectionPreviewProvider is not { } provider) return;
        var controller = _controller;
        _sampleResultPending = true;
        InspectionModeSelector.IsEnabled = false;
        try
        {
            var frame = await provider.OpenSampleResultAsync(path, recipeId, runId);
            if (IsLoaded && ReferenceEquals(controller, _controller) && ReferenceEquals(provider, InspectionPreviewProvider)
                && recipeId == _snapshot.RecipeId && runId == _snapshot.RunId)
                ShowLoadedSampleResult(frame);
        }
        catch (Exception error)
        {
            CRecipeConfirmDialog.ShowWarning("검사 결과 열기 실패", error.Message);
        }
        finally
        {
            _sampleResultPending = false;
            InspectionModeSelector.IsEnabled = true;
        }
        await EnsureSampleOffsetPreviewAsync();
    }

    private void ShowLoadedSampleResult(CSampleReviewResultFrame frame)
    {
        ClearSampleOffsetPreview();
        _loadedSampleResult = frame;
        if (_inspectionMode == ResultEditMode) ResetResultEditViewFilters();
        _sampleCopyReference = null;
        _viewBasis = "CELL";
        _selectedCell = 0;
        _selected.Clear();
        _focusKey = null;
        SetResultMode(false);
        if (_inspectionMode == ResultEditMode)
        {
            Refresh();
            RefreshOpenReviewViewerRequest();
        }
        else InspectionModeSelector.SelectedItem = ResultEditMode;
    }

    private static CSampleReviewPointId SamplePointId(CManualInspectionUiPoint point) =>
        new(point.CellNo, point.ShotNo, point.HeadNo);

    private CSampleReviewResultFrame? CurrentLoadedSampleResult() => _loadedSampleResult is { } frame
        && frame.RecipeId == _snapshot.RecipeId && frame.RunId == _snapshot.RunId ? frame : null;

    private CSampleReviewResultFrame? CurrentLiveSampleResult()
    {
        var saved = CurrentLoadedSampleResult();
        return _sampleResultPending && saved is not null && InspectionPreviewProvider?.SampleResultMotion?.DisplayResult is { } live
            && live.RecipeId == saved.RecipeId && live.RunId == saved.RunId && live.FilePath == saved.FilePath ? live : null;
    }

    private CSampleReviewResultFrame? CurrentDisplayedSampleResult() => CurrentLiveSampleResult() ?? CurrentLoadedSampleResult();

    private bool IsLoadedResultShot(CManualInspectionUiPoint point) => !point.IsMasked
        && CurrentLoadedSampleResult()?.Shots.ContainsKey(SamplePointId(point)) == true;

    private bool IsDirectlyInspectedResultShot(CManualInspectionUiPoint point) => !point.IsMasked
        && CurrentLoadedSampleResult()?.Shots.GetValueOrDefault(SamplePointId(point)) is { IsDirectlyInspected: true };

    private async void ReviewViewerButton_Click(object sender, RoutedEventArgs e) => await OpenReviewViewerAsync();

    private async Task OpenReviewViewerAsync()
    {
        var provider = InspectionPreviewProvider;
        if (provider is null)
        {
            CRecipeConfirmDialog.ShowWarning("REVIEW VIEWER", "INSPECTION 도면을 준비할 수 없습니다.");
            return;
        }

        try
        {
            await provider.PrepareSampleInspectionPreviewAsync();
            if (!IsLoaded || !ReferenceEquals(InspectionPreviewProvider, provider)) return;
            var request = BuildReviewViewerRequest();
            if (_reviewViewerWindow is { IsLoaded: true })
            {
                _reviewViewerWindow.UpdateRequest(request, _selectedCell);
                if (_reviewViewerWindow.WindowState == WindowState.Minimized)
                    _reviewViewerWindow.WindowState = WindowState.Normal;
                _reviewViewerWindow.Activate();
                return;
            }

            var viewer = new CManualInspectionReviewViewerWindow(provider, request, _selectedCell)
            {
                Owner = Window.GetWindow(this)
            };
            _reviewViewerWindow = viewer;
            viewer.Closed += (_, _) =>
            {
                if (ReferenceEquals(_reviewViewerWindow, viewer)) _reviewViewerWindow = null;
            };
            viewer.Show();
        }
        catch (Exception error)
        {
            CRecipeConfirmDialog.ShowWarning("REVIEW VIEWER", $"Viewer를 열 수 없습니다.\n{error.Message}");
        }
    }

    private CSampleInspectionPreviewRequest BuildReviewViewerRequest()
    {
        if (_inspectionMode != ResultEditMode) return BuildInspectionPreviewRequest();
        var frame = CurrentLoadedSampleResult();
        var points = frame is null || _selected.Count == 0 ? [] : _snapshot.Points
            .Where(point => _selected.Contains(point.Key) && !point.IsMasked && frame.Shots.ContainsKey(SamplePointId(point)))
            .OrderByDescending(point => point.Key == _focusKey)
            .Select(point => new CSampleInspectionShot(point.CellNo, point.ShotNo)).Distinct().ToArray();
        return new(ResultEditMode, [], false, 1, "PtoP", frame?.BeamNo ?? SelectedBeamNo(), points);
    }

    private void RefreshOpenReviewViewerRequest()
    {
        if (_reviewViewerWindow is { IsLoaded: true } viewer)
            viewer.UpdateRequest(BuildReviewViewerRequest(), _selectedCell);
    }

    private void InvalidateInspectionPreviewCache()
    {
        _inspectionPreviewCacheProvider = null;
        _inspectionPreviewCacheSource = null;
        _inspectionPreviewRequestSignature = "";
    }

    private string InspectionConditionSummary()
    {
        var option = _inspectionMode switch
        {
            "ROUGH" => $"{(_inspectionHeads.Count == 0 ? "HEAD 선택 없음" : string.Join(",", _inspectionHeads.Order().Select(head => $"H{head:00}")))} · {(RoughHeadCellScope.IsChecked == true ? "HEAD + CELL" : "HEAD")}",
            "FINE" => $"{SelectedFineLineCount()} LINE",
            "SELECT SHOT" => $"{_selectionScope} · 선택 SHOT {_selected.Count:N0}개",
            "SELECT LINE" => $"{_selectionScope} · 선택 SHOT {_selected.Count:N0}개",
            _ => "전체 SHOT"
        };
        return $"{_inspectionMode} · {option} · {SelectedInspectionMethod()} · Beam{SelectedBeamNo()}";
    }

    private void RefreshMaps() => RefreshMapsCore(resultOnly: false);

    private void RefreshMapsCore(bool resultOnly)
    {
        if (!IsInitialized) return;
        if (!resultOnly) RefreshInspectionPreview();
        var editing = _inspectionMode == ResultEditMode;
        var projection = editing ? null : GetInspectionProjection();
        var basisPoints = GetBasisPoints();
        var writePreview = CurrentSampleOffsetWritePreview();
        var offsetPoints = writePreview is null ? basisPoints : OverlaySampleOffsetWritePreview(basisPoints, writePreview);
        var displaySnapshot = _snapshot with
        {
            LevelMetric = "MAX_AXIS",
            LevelBoundsUm = _snapshot.CommonReviewLevelBoundsUm,
            LevelColors = _snapshot.CommonReviewLevelColors
        };
        var savedPreview = CurrentSampleOffsetPreview();
        var livePreview = CurrentLiveSampleOffsetPreview();
        var preview = livePreview ?? (CurrentLiveSampleResult() is null ? SavedSampleOffsetPreview() : null);
        var layoutPoints = OverlaySampleReviewResults(projection is null
            ? FilterEditedResultPoints(basisPoints)
            : GetResultPoints(basisPoints, projection));
        if (preview is not null)
            layoutPoints = OverlaySampleOffsetPreview(layoutPoints, preview);
        var level = ResultEditLevel;
        var points = level >= 0 ? FilterEditedResultLevel(layoutPoints, displaySnapshot, level) : layoutPoints;
        var fitResultTiles = editing && HasResultScopeFilter;
        // Keep masked positions within inspected FINE lines as map placeholders only.
        // They remain outside the result counts, selection and dispersion data.
        var resultMapPoints = editing ? AddEditedFineLineMasks(basisPoints, layoutPoints) : layoutPoints;
        // LEVEL hides tiles without changing their slots, canvas size or view position.
        var visibleResultMapPoints = level >= 0 ? points : resultMapPoints;
        _renderedResultPoints = points;
        _resultLayoutPoints = layoutPoints;
        _renderedOffsetPoints = offsetPoints;
        var allCellScope = IsAllCellScope();
        ResultMap.NavigateCellHeadersOnClick = _viewBasis == "HEAD" ? _selectedHead == 0 : _selectedCell == 0;
        UpdateGlassCellPreviewVisibility(false);
        var basisScope = _viewBasis == "HEAD" ? $"HEAD:{_selectedHead}" : $"CELL:{_selectedCell}";
        var scope = editing ? $"{basisScope}:{ResultEditMode}:{_inspectionFilterEnabled}:{ResultEditOnlyNg}"
            : _inspectionFilterEnabled
            ? $"{basisScope}:INSPECTION:{InspectionConditionSummary()}"
            : basisScope;
        var scopeLabel = _viewBasis == "HEAD" ? $"HEAD H{_selectedHead:00}" : allCellScope
            ? editing ? "ALL" : "ALL INSPECTION"
            : $"CELL {_selectedCell:00}";
        var preserveHeadCellPlacement = TryGetHeadCellGrid(layoutPoints, out _, out _);
        var preserveOffsetHeadCellPlacement = TryGetHeadCellGrid(offsetPoints, out _, out _);
        var headCellNumbers = preserveHeadCellPlacement ? layoutPoints.Select(point => point.CellNo).ToHashSet() : null;
        var offsetHeadCellNumbers = preserveOffsetHeadCellPlacement ? offsetPoints.Select(point => point.CellNo).ToHashSet() : null;
        var mapSnapshot = preserveHeadCellPlacement
            ? displaySnapshot with
            {
                CellLayouts = displaySnapshot.CellLayouts
                    .Where(layout => headCellNumbers!.Contains(layout.CellNo))
                    .ToArray()
            }
            : displaySnapshot;
        var offsetMapSnapshot = preserveOffsetHeadCellPlacement
            ? displaySnapshot with
            {
                CellLayouts = displaySnapshot.CellLayouts
                    .Where(layout => offsetHeadCellNumbers!.Contains(layout.CellNo))
                    .ToArray()
            }
            : displaySnapshot;
        var trimSelection = _selected.Count > 0 && _inspectionMode is not ("SELECT SHOT" or "SELECT LINE");
        if (trimSelection || _focusKey is not null)
        {
            var keys = points.Select(point => point.Key).ToHashSet(StringComparer.Ordinal);
            if (trimSelection) _selected.RemoveWhere(key => !keys.Contains(key));
            if (_focusKey is not null && !keys.Contains(_focusKey)) _focusKey = null;
        }

        var arrangeHeadGroupsHorizontally = _viewBasis == "CELL";
        var singleCellScope = _viewBasis == "CELL" && _selectedCell > 0;
        ResultMap.ShowTileValues = preview is not null || fitResultTiles || !allCellScope || _inspectionMode is "ROUGH" or "ALL SHOT";
        ResultMap.ShowMeasuredTileValues = editing || InspectionPreviewProvider?.IsSampleReviewActive == true;
        ResultMap.LimitShotTileSize = fitResultTiles;
        ResultMap.MaximumTileHeight = HasResultScopeFilter ? 64 : double.PositiveInfinity;
        OffsetMap.MaximumTileHeight = double.PositiveInfinity;
        if (!resultOnly && !_offsetCollapsed && !_offsetDispersion)
        {
            OffsetMap.Configure(offsetMapSnapshot, offsetPoints, offsetPoints, [], null, null,
                "offsetplain", $"SAMPLE|OFFSET|{basisScope}",
                preserveCellPlacement: preserveOffsetHeadCellPlacement,
                arrangeHeadGroupsHorizontally: arrangeHeadGroupsHorizontally,
                arrangeCellGroupsByRecipeLayout: allCellScope,
                fitCellGroupsToViewport: allCellScope);
        }
        if (!resultOnly && !_offsetCollapsed && _offsetDispersion)
        {
            OffsetScatter.Configure(OffsetScatterPoints(offsetPoints, basisScope), [], singleCellScope, _snapshot.ToleranceXUm, _snapshot.ToleranceYUm,
                $"{scopeLabel}에 저장된 Review Offset이 없습니다.", null,
                $"{_snapshot.RecipeId}|{_snapshot.RunId}", $"SAMPLE|OFFSET|{basisScope}", "OFFSETS");
            if (!_offsetAxisInitialized)
            {
                SeedScatterAxis(OffsetScatter, OffsetScatterMinInput, OffsetScatterMaxInput, OffsetScatterUnitInput);
                _offsetAxisInitialized = true;
            }
        }
        // INSPECTION ON은 대상 Shot만 보여주므로 검사 대상 테두리를 중복 표시하지 않는다.
        // OFF에서는 전체 맵 안에서 검사 조건에 해당하는 Shot만 굵게 표시한다.
        var inspectionOutlineKeys = editing
            ? points.Where(IsDirectlyInspectedResultShot).Select(point => point.Key)
            : _inspectionFilterEnabled || projection is null
            ? Enumerable.Empty<string>()
            : points.Where(point => projection.TargetKeys.Contains(point.Key)).Select(point => point.Key);
        if (!_resultDispersion)
        {
            ResultMap.Configure(mapSnapshot, resultMapPoints, visibleResultMapPoints, _selected, _focusKey, editing ? _sampleCopyReference?.Key : null,
                preview is null ? "level" : "offsetpreview", $"SAMPLE|RESULT|{scope}", preserveCellPlacement: preserveHeadCellPlacement,
                arrangeHeadGroupsHorizontally: arrangeHeadGroupsHorizontally,
                arrangeCellGroupsByRecipeLayout: allCellScope,
                fitCellGroupsToViewport: allCellScope,
                inspectionTargetKeys: inspectionOutlineKeys);
        }
        else
        {
            var scatterScope = editing ? $"{scope}:{level}" : scope;
            ResultScatter.Configure(points, _selected, singleCellScope, _snapshot.ToleranceXUm, _snapshot.ToleranceYUm,
                $"{scopeLabel}에 유효한 검사 결과가 없습니다.", _focusKey,
                $"{_snapshot.RecipeId}|{_snapshot.RunId}", $"SAMPLE|RESULT|{scatterScope}", "WORKING");
            if (!_resultAxisInitialized)
            {
                SeedScatterAxis(ResultScatter, ResultScatterMinInput, ResultScatterMaxInput, ResultScatterUnitInput);
                _resultAxisInitialized = true;
            }
        }
        GlassCellPreviewImage.Source = null;
        GlassCellPreviewOverlayImage.Source = null;
        GlassCellPreviewLabels.ItemsSource = null;
        GlassCellPreviewSummary.Text = "";
        RefreshLevelLegend();
        var resetMapScroll = _mapCanvasScope != scope;
        _mapCanvasScope = scope;
        QueueMapCanvasUpdate(resetMapScroll);

        var shotCount = points.Select(point => (point.CellNo, point.ShotNo)).Distinct().Count();
        var measured = points.Count(HasDisplayedResult);
        var ok = points.Count(point => point.HasMeasurementHistory && point.WorkingJudge == "OK");
        var ng = points.Count(point => HasDisplayedResult(point) && point.WorkingJudge == "NG");
        var offsets = offsetPoints.Count(point => point.HasAppliedOffset && !point.IsMeasurementOffsetInitialized);
        var initialized = offsetPoints.Count(point => point.IsMeasurementOffsetInitialized);

        var inspectionSummary = !editing && _inspectionFilterEnabled ? $" · INSPECTION · {InspectionConditionSummary()}" : "";
        var allScopeMapName = preview is not null ? "계산된 OFFSET MAP" : editing ? "검사 결과 MAP" : "검사 대상 SHOT MAP";
        var planError = editing ? null : _inspectionPreview.ValidationMessage;
        CellBasisText.Text = planError ?? ((_viewBasis == "HEAD"
            ? $"H{_selectedHead:00} 기준 · {(preserveHeadCellPlacement ? "실제 CELL 행열" : "CELL 배치 정보 없음")} · CELL {points.Select(point => point.CellNo).Distinct().Count():N0}개 · SHOT {shotCount:N0}개"
            : allCellScope
                ? $"ALL · {allScopeMapName} · CELL {points.Select(point => point.CellNo).Distinct().Count():N0}개 · SHOT {shotCount:N0}개"
                : $"CELL {_selectedCell:00} 기준 · HEAD {points.Select(point => point.HeadNo).Distinct().Count():N0}개 · SHOT {shotCount:N0}개")
            + inspectionSummary);
        CellBasisText.ToolTip = planError;
        ResultMapTitle.Text = livePreview is not null ? "재검사 OFFSET 미리보기" : preview is null ? "검사 결과" : "계산된 OFFSET";
        ResultSummaryText.Text = preview is null
            ? $"측정 {measured:N0} · OK {ok:N0} · NG {ng:N0} · 미측정 {Math.Max(0, points.Length - measured):N0}"
            : $"계산 {measured:N0} · 값 없음 {Math.Max(0, points.Length - measured):N0}";
        var offsetTitle = writePreview?.Mode switch
        {
            ENSampleOffsetApplyMode.Replace => "갱신 OFFSET 미리보기",
            ENSampleOffsetApplyMode.Accumulate => "누적 OFFSET 미리보기",
            _ => "현재 REVIEW OFFSET"
        };
        OffsetMapTitle.Text = OffsetCollapsedTitle.Text = offsetTitle;
        var offsetCountLabel = writePreview is null ? "현재값" : "미리보기";
        OffsetSummaryText.Text = $"{offsetCountLabel} {offsets:N0} · 초기화 {initialized:N0} · 값 없음 {Math.Max(0, offsetPoints.Length - offsets - initialized):N0}";
        var offsetFileName = writePreview?.BasisFileName ?? _snapshot.FinalOffsetFileName;
        OffsetFileNameText.Text = !string.IsNullOrWhiteSpace(offsetFileName) ? offsetFileName : "Review Offset 파일 없음";
        OffsetFileNameText.ToolTip = writePreview is not null ? OffsetFileNameText.Text
            : !string.IsNullOrWhiteSpace(_snapshot.FinalOffsetFilePath) ? _snapshot.FinalOffsetFilePath : _snapshot.FinalOffsetStatusText;
        var loadedResult = editing ? CurrentLoadedSampleResult() : null;
        UpdateSampleOffsetControls(loadedResult, savedPreview is not null);
        var resultPath = loadedResult?.FilePath;
        SampleResultInspectionText.Text = string.IsNullOrWhiteSpace(loadedResult?.InspectionSummary) ? "-" : loadedResult.InspectionSummary;
        SampleResultFileText.Text = string.IsNullOrWhiteSpace(resultPath) ? "-" : Path.GetFileName(resultPath);
        SampleResultFileText.ToolTip = resultPath;
        var reference = loadedResult is not null ? _sampleCopyReference : null;
        var referenceResult = reference is null ? null : loadedResult?.Shots.GetValueOrDefault(SamplePointId(reference));
        SampleCopyReferenceText.Text = reference is null ? "-" : SampleResultShotLabel(reference);
        SampleCopyReferenceXText.Text = FormatReferenceAxis(referenceResult?.XUm);
        SampleCopyReferenceYText.Text = FormatReferenceAxis(referenceResult?.YUm);
        var selectedShotCount = editing ? BuildSampleSelectedShotRows().Count : 0;
        SampleSelectedShotCountText.Text = $"현재 선택 SHOT 갯수 : {selectedShotCount:N0}개";
        SampleSelectedShotListButton.IsEnabled = selectedShotCount > 0;
        _ = EnsureSampleOffsetPreviewAsync();
    }

    private static string FormatReferenceAxis(double? valueUm) => valueUm is double value && double.IsFinite(value)
        ? (value / 1000.0).ToString("+0.0000;-0.0000;0.0000", CultureInfo.InvariantCulture) + " mm"
        : "-";

    private const string SampleReviewMeasurementSource = "SAMPLE_REVIEW";

    private static bool HasDisplayedResult(CManualInspectionUiPoint point) =>
        point.HasMeasurementHistory || (point.Source == SampleReviewMeasurementSource && point.WorkingJudge is "OK" or "NG");

    private CManualInspectionUiPoint[] FilterEditedResultPoints(CManualInspectionUiPoint[] basisPoints)
    {
        if (!HasResultScopeFilter) return basisPoints;
        if (CurrentDisplayedSampleResult() is not { } frame) return [];
        var onlyNg = ResultEditOnlyNg;
        return basisPoints.Where(point => !point.IsMasked
            && frame.Shots.GetValueOrDefault(SamplePointId(point)) is { Judge: "OK" or "NG" } result
            && (!_inspectionFilterEnabled || result.IsDirectlyInspected)
            && (!onlyNg || result.Judge == "NG")).ToArray();
    }

    private CManualInspectionUiPoint[] FilterEditedResultLevel(CManualInspectionUiPoint[] layoutPoints,
        CManualInspectionUiSnapshot displaySnapshot, int level)
    {
        if (CurrentDisplayedSampleResult() is not { } frame) return [];
        return layoutPoints.Where(point => !point.IsMasked
            && frame.Shots.GetValueOrDefault(SamplePointId(point)) is { Judge: "OK" or "NG" } result
            && CManualInspectionLevels.Evaluate(result.XUm, result.YUm,
                displaySnapshot.LevelMetric, displaySnapshot.LevelBoundsUm) == level).ToArray();
    }

    private CManualInspectionUiPoint[] AddEditedFineLineMasks(CManualInspectionUiPoint[] basisPoints,
        CManualInspectionUiPoint[] results)
    {
        if (!_inspectionFilterEnabled || ResultEditOnlyNg || results.Length == 0
            || !string.Equals(CurrentLoadedSampleResult()?.Mode, "FINE", StringComparison.OrdinalIgnoreCase)) return results;
        var measuredLines = results.Select(point => (point.CellNo, point.HeadNo, point.Row)).ToHashSet();
        return [..results, ..basisPoints.Where(point => point.IsMasked
            && measuredLines.Contains((point.CellNo, point.HeadNo, point.Row)))
            .Select(point => point with { WorkingJudge = "UNMEASURED", WorkingXUm = null, WorkingYUm = null })];
    }

    private CManualInspectionUiPoint[] OverlaySampleReviewResults(CManualInspectionUiPoint[] points)
    {
        var editing = _inspectionMode == ResultEditMode;
        var frame = editing ? CurrentDisplayedSampleResult() : InspectionPreviewProvider?.SampleReviewResults;
        if (!ReferenceEquals(frame, _sampleDisplayFrame))
        {
            _sampleDisplayFrame = frame;
            _sampleDisplayPoints.Clear();
        }
        if (!editing && (frame is null || !frame.RecipeId.Equals(_snapshot.RecipeId, StringComparison.OrdinalIgnoreCase)
            || frame.RunId != _snapshot.RunId || frame.BeamNo != SelectedBeamNo()))
            return points;

        return points.Select(point =>
        {
            if (point.IsMasked) return point;
            var id = SamplePointId(point);
            CSampleReviewMeasurement? result = null;
            if (frame?.Shots.TryGetValue(id, out result) != true && !editing) return point;
            if (_sampleDisplayPoints.TryGetValue(point.Key, out var cached)
                && ReferenceEquals(point, cached.Source) && Equals(cached.Result, result))
                return cached.Display;
            var display = point with
            {
                WorkingJudge = result?.Judge ?? "UNMEASURED",
                WorkingXUm = result?.XUm,
                WorkingYUm = result?.YUm,
                BeamNo = result is null ? point.BeamNo : frame!.GetShotBeam(id),
                IsMeasurementOffsetInitialized = false,
                IsMeasurementStateCleared = result is { Judge: "NG", XUm: null },
                Source = SampleReviewMeasurementSource,
                IsProxy = false,
                ReferenceKey = "",
                DisplayedMeasurementOrigin = result is null ? "" : $"SAMPLE {frame!.Mode} · Beam {frame.GetShotBeam(id)}"
            };
            _sampleDisplayPoints[point.Key] = (point, result, display);
            return display;
        }).ToArray();
    }

    private CManualInspectionUiPoint[] GetResultPoints(
        CManualInspectionUiPoint[] basisPoints,
        InspectionProjection projection)
    {
        if (!_inspectionFilterEnabled) return basisPoints;
        if (ReferenceEquals(_resultPointBasisSource, basisPoints)
            && ReferenceEquals(_resultPointProjection, projection))
        {
            return _filteredResultPointCache;
        }

        _resultPointBasisSource = basisPoints;
        _resultPointProjection = projection;
        _filteredResultPointCache = basisPoints
            .Where(point => projection.PointKeys.Contains(point.Key))
            .ToArray();
        return _filteredResultPointCache;
    }

    private void MapViewport_SizeChanged(object sender, SizeChangedEventArgs e) => QueueMapCanvasUpdate(false);

    private void ResultMapScrollViewer_ScrollChanged(object sender, ScrollChangedEventArgs e) =>
        SynchronizeMapScroll(ResultMapScrollViewer, OffsetMapScrollViewer);

    private void OffsetMapScrollViewer_ScrollChanged(object sender, ScrollChangedEventArgs e) =>
        SynchronizeMapScroll(OffsetMapScrollViewer, ResultMapScrollViewer);

    private void SynchronizeMapScroll(ScrollViewer source, ScrollViewer target)
    {
        if (_syncingMapScroll || _viewBasis != "HEAD" || HasResultScopeFilter) return;
        try
        {
            _syncingMapScroll = true;
            target.ScrollToHorizontalOffset(source.HorizontalOffset);
            target.ScrollToVerticalOffset(source.VerticalOffset);
        }
        finally { _syncingMapScroll = false; }
    }

    private void QueueMapCanvasUpdate(bool resetScroll)
    {
        _resetMapScrollPending |= resetScroll;
        if (!IsLoaded || Interlocked.Exchange(ref _mapCanvasUpdatePending, 1) != 0) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            Interlocked.Exchange(ref _mapCanvasUpdatePending, 0);
            if (!IsLoaded) return;
            var reset = _resetMapScrollPending;
            _resetMapScrollPending = false;
            UpdateMapCanvasSize(reset);
        }));
    }

    private void UpdateMapCanvasSize(bool resetScroll)
    {
        var resultLayoutPoints = _resultLayoutPoints;
        var offsetPoints = _renderedOffsetPoints;
        var resultViewport = ViewportSize(ResultMapScrollViewer);
        var offsetViewport = ViewportSize(OffsetMapScrollViewer);
        var resultCompact = TryGetHeadCellGrid(resultLayoutPoints, out _, out var resultRows);
        var offsetCompact = TryGetHeadCellGrid(offsetPoints, out _, out var offsetRows);
        var offsetPhysical = TryGetAllCellCardGrid(offsetPoints, out _, out _);
        OffsetMapScrollViewer.VerticalScrollBarVisibility = offsetPhysical
            ? ScrollBarVisibility.Disabled
            : ScrollBarVisibility.Auto;
        var allInspectionMap = IsAllCellScope() && HasResultScopeFilter;
        ResultMapScrollViewer.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        ResultMapScrollViewer.VerticalScrollBarVisibility = allInspectionMap
            ? ScrollBarVisibility.Disabled
            : ScrollBarVisibility.Auto;
        if (allInspectionMap)
        {
            // ALL은 개별 숫자 대신 결과 색 분포를 한눈에 보는 화면이다.
            // 실제 Glass Cell 행렬은 유지하되 전체 카드를 현재 뷰포트에 맞춘다.
            SetMapCanvasSize(ResultMap, resultViewport.Width, resultViewport.Height);
        }
        else if (resultCompact)
        {
            var cardHeight = HeadCardHeight(resultLayoutPoints);
            var height = Math.Max(resultViewport.Height,
                resultRows * cardHeight + Math.Max(0, resultRows - 1) * 17 + 16);
            SetMapCanvasSize(ResultMap, resultViewport.Width, height);
        }
        else
            SetMapCanvasSize(ResultMap, resultViewport.Width, resultViewport.Height);

        if (offsetPhysical)
        {
            // ALL은 실제 Cell 행/좌우 순서만 유지하고 전체 카드를 현재 화면에 맞춘다.
            // Shot 행 수에 비례해 Canvas를 늘리면 카드가 불필요하게 길어지고 스크롤이 생긴다.
            SetMapCanvasSize(OffsetMap, offsetViewport.Width, offsetViewport.Height);
        }
        else if (offsetCompact)
        {
            var cardHeight = HeadCardHeight(offsetPoints);
            var height = Math.Max(offsetViewport.Height,
                offsetRows * cardHeight + Math.Max(0, offsetRows - 1) * 17 + 16);
            SetMapCanvasSize(OffsetMap, offsetViewport.Width, height);
        }
        else
            SetMapCanvasSize(OffsetMap, offsetViewport.Width, offsetViewport.Height);

        ResultMapScrollViewer.UpdateLayout();
        OffsetMapScrollViewer.UpdateLayout();
        if (!resetScroll) return;
        try
        {
            _syncingMapScroll = true;
            ResultMapScrollViewer.ScrollToHorizontalOffset(0);
            ResultMapScrollViewer.ScrollToVerticalOffset(0);
            OffsetMapScrollViewer.ScrollToHorizontalOffset(0);
            OffsetMapScrollViewer.ScrollToVerticalOffset(0);
        }
        finally { _syncingMapScroll = false; }
    }

    private double HeadCardHeight(IReadOnlyList<CManualInspectionUiPoint> points)
    {
        var maximumShotRows = points.GroupBy(point => (point.CellNo, point.HeadNo))
            .Select(group => group.Select(point => point.Row).Distinct().Count())
            .DefaultIfEmpty(1)
            .Max();
        return Math.Max(280, 24 + maximumShotRows * 20);
    }

    private static Size ViewportSize(ScrollViewer viewer)
    {
        var width = viewer.ViewportWidth > 1 ? viewer.ViewportWidth : viewer.ActualWidth;
        var height = viewer.ViewportHeight > 1 ? viewer.ViewportHeight : viewer.ActualHeight;
        return new Size(Math.Max(80, width), Math.Max(160, height));
    }

    private static void SetMapCanvasSize(FrameworkElement map, double width, double height)
    {
        width = Math.Max(80, Math.Ceiling(width));
        height = Math.Max(160, Math.Ceiling(height));
        if (Math.Abs(map.Width - width) > .5 || double.IsNaN(map.Width)) map.Width = width;
        if (Math.Abs(map.Height - height) > .5 || double.IsNaN(map.Height)) map.Height = height;
    }

    private bool TryGetHeadCellGrid(IReadOnlyList<CManualInspectionUiPoint> points, out int columns, out int rows)
    {
        columns = rows = 0;
        if (_viewBasis != "HEAD" || points.Count == 0 || _snapshot.CellLayouts.Count == 0) return false;
        var cellNumbers = points.Select(point => point.CellNo).Where(cell => cell > 0).ToHashSet();
        return CManualInspectionMapControl.TryGetCompactCellGrid(_snapshot, cellNumbers, out _, out columns, out rows);
    }

    private bool TryGetAllCellCardGrid(IReadOnlyList<CManualInspectionUiPoint> points, out int columns, out int rows)
    {
        columns = rows = 0;
        if (_viewBasis != "CELL" || _selectedCell != 0 || points.Count == 0 || _snapshot.CellLayouts.Count == 0)
            return false;
        var groups = points.Select(point => (point.CellNo, point.HeadNo)).Distinct();
        return CManualInspectionMapControl.TryGetPhysicalCellGroupGrid(_snapshot, groups, out _, out columns, out rows);
    }

    private IReadOnlyList<CManualInspectionUiPoint> OffsetScatterPoints(IReadOnlyList<CManualInspectionUiPoint> points, string scope)
    {
        if (ReferenceEquals(_offsetScatterSource, points) && _offsetScatterScope == scope)
            return _offsetScatterPoints;
        _offsetScatterSource = points;
        _offsetScatterScope = scope;
        _offsetScatterPoints = points.Select(point =>
        {
            var hasValue = point.HasAppliedOffset || point.IsMeasurementOffsetInitialized;
            return point with
            {
                WorkingJudge = hasValue ? "OK" : "UNMEASURED",
                WorkingXUm = hasValue ? point.BaseXUm : null,
                WorkingYUm = hasValue ? point.BaseYUm : null,
                IsMeasurementOffsetInitialized = false,
                IsMeasurementStateCleared = false,
                IsOperatorResult = false,
                IsProxy = false
            };
        }).ToArray();
        return _offsetScatterPoints;
    }

    private void RefreshLevelLegend()
    {
        var bounds = _snapshot.CommonReviewLevelBoundsUm;
        var colors = _snapshot.CommonReviewLevelColors;
        var signature = string.Join("|", bounds.Select(value => value.ToString("R", CultureInfo.InvariantCulture)))
            + "|" + string.Join("|", colors);
        if (_levelLegendSignature == signature) return;
        _levelLegendSignature = signature;
        ResultLevelLegend.Children.Clear();
        if (bounds.Count < 3 || colors.Count < 4) return;
        var ranges = new[]
        {
            $"0.0000 ~ {bounds[0] / 1000.0:0.0000} mm",
            $"> {bounds[0] / 1000.0:0.0000} ~ {bounds[1] / 1000.0:0.0000} mm",
            $"> {bounds[1] / 1000.0:0.0000} ~ {bounds[2] / 1000.0:0.0000} mm",
            $"> {bounds[2] / 1000.0:0.0000} mm"
        };
        for (var i = 0; i < 4; i++)
        {
            var content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            content.Children.Add(new Border
            {
                Width = 9,
                Height = 9,
                Background = CManualInspectionDrawing.Color(colors[i]),
                Margin = new Thickness(0, 0, 5, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            var text = new TextBlock
            {
                Text = $"L{i + 1}  {ranges[i]}",
                FontSize = 9,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            text.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            content.Children.Add(text);
            var chip = new Border
            {
                Margin = new Thickness(2, 0, 2, 0),
                Padding = new Thickness(5, 2, 5, 2),
                BorderThickness = new Thickness(1),
                Child = content
            };
            chip.SetResourceReference(Border.BorderBrushProperty, "PanelBorderBrush");
            chip.SetResourceReference(Border.BackgroundProperty, "GridBackgroundBrush");
            ResultLevelLegend.Children.Add(chip);
        }
    }

    private static void SeedScatterAxis(CManualInspectionScatterControl scatter, TextBox minimum, TextBox maximum, TextBox unit)
    {
        var displayScale = scatter.DisplayValuesInMm ? 0.001 : 1.0;
        var min = Math.Min(scatter.MinXUm, scatter.MinYUm) * displayScale;
        var max = Math.Max(scatter.MaxXUm, scatter.MaxYUm) * displayScale;
        var step = (max - min) / 4;
        minimum.Text = AxisText(min);
        maximum.Text = AxisText(max);
        unit.Text = AxisText(step > 0 && double.IsFinite(step) ? step : 1);
    }

    private void ApplyScatterAxis(CManualInspectionScatterControl scatter, TextBox minimumBox, TextBox maximumBox, TextBox unitBox)
    {
        if (!TryAxisValue(minimumBox.Text, out var minimum) || !TryAxisValue(maximumBox.Text, out var maximum)
            || !TryAxisValue(unitBox.Text, out var unit) || minimum >= maximum || unit <= 0
            || (maximum - minimum) / unit > 40)
        {
            ShowAxisError("최소값은 최대값보다 작아야 하고, 한 칸 간격은 0보다 커야 합니다. 격자 수는 최대 40칸입니다. (단위: mm)");
            return;
        }
        var internalScale = scatter.DisplayValuesInMm ? 1000.0 : 1.0;
        scatter.SetFixedRange(minimum * internalScale, maximum * internalScale, minimum * internalScale, maximum * internalScale);
        scatter.SetGridUnit(unit * internalScale);
        minimumBox.Text = AxisText(minimum);
        maximumBox.Text = AxisText(maximum);
        unitBox.Text = AxisText(unit);
    }

    private static bool TryAxisValue(string text, out double value)
    {
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value) && double.IsFinite(value)) return true;
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
    }

    private static string AxisText(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);

    private void ShowAxisError(string message)
    {
        if (Window.GetWindow(this) is { } owner)
            MessageBox.Show(owner, message, "산포도 축 설정", MessageBoxButton.OK, MessageBoxImage.Warning);
        else MessageBox.Show(message, "산포도 축 설정", MessageBoxButton.OK, MessageBoxImage.Warning);
    }
}
