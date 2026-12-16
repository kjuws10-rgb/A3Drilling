namespace Drilling.UI.Views;

using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

public sealed class CManualInspectionSelectionEventArgs(
    IReadOnlyList<string> keys, string? focusKey, bool additive = false, bool toggle = false, bool clearFocus = false) : EventArgs
{
    public IReadOnlyList<string> Keys { get; } = keys;
    public string? FocusKey { get; } = focusKey;
    public bool Additive { get; } = additive;
    public bool Toggle { get; } = toggle;
    public bool ClearFocus { get; } = clearFocus;
}

public sealed class CManualInspectionOperationEventArgs(
    EN_MANUAL_INSPECTION_UI_ACTION action, IReadOnlyList<string> keys, long expectedVersion) : EventArgs
{
    public EN_MANUAL_INSPECTION_UI_ACTION Action { get; } = action;
    public IReadOnlyList<string> Keys { get; } = keys;
    public long ExpectedVersion { get; } = expectedVersion;
}

/// <summary>
/// One retained WPF drawing surface for the Cell/Head/Shot/Beam matrix. Filtering only
/// hides slots: it never repacks a visible NG point into another physical/logical slot.
/// Selection/zoom/pan are visual operations and have no motion-controller reference.
/// </summary>
public sealed class CManualInspectionMapControl : Control
{
    internal const double InspectionCardMinWidth = 108;
    internal const double InspectionTileWidth = 22;
    internal const double InspectionTileHeight = 20;
    internal const double InspectionCardTitleHeight = 22;
    private sealed record Slot(CManualInspectionUiPoint Point, Rect Bounds);
    private IReadOnlyList<CManualInspectionUiPoint> _all = [];
    private IReadOnlyList<CManualInspectionUiPoint> _visible = [];
    private HashSet<string> _selected = new(StringComparer.Ordinal);
    private HashSet<string> _inspectionTargets = new(StringComparer.Ordinal);
    private readonly List<Slot> _slots = [];
    private readonly List<(CManualInspectionUiPoint Point, Rect Bounds)> _hits = [];
    private readonly Dictionary<string, int> _hitByKey = new(StringComparer.Ordinal);
    private readonly DrawingGroup _pointerOverlay = new();
    private readonly DrawingGroup _selectionOverlay = new();
    private readonly List<(Rect Bounds, Rect Grid, string Title, string Extents)> _frames = [];
    private readonly List<(int CellNo, Rect Header, Rect AllCells)> _cellHeaders = [];
    private sealed record CellLabel(int CellNo, Rect Bounds, string Text, bool Enabled, double FontSize, Point[]? CellPolygon);
    private readonly List<CellLabel> _cellLabels = [];
    private string _cellLabelLayoutKey = "";
    private readonly Dictionary<string, Point[]> _overviewPolygons = new(StringComparer.Ordinal);
    private readonly List<Point[]> _overviewFrames = [];
    private readonly List<Point[]?> _hitPolygons = [];
    private bool _showCellOverview;
    private bool _preserveCellPlacement;
    private bool _arrangeHeadGroupsHorizontally;
    private bool _arrangeCellGroupsByRecipeLayout;
    private bool _fitCellGroupsToViewport;
    private bool _hasRecipeLayout;
    private bool _hasCompactCellLayout;
    private string _cellLayoutFingerprint = "";
    private IReadOnlyList<CManualInspectionUiCellLayout>? _fingerprintedLayouts;
    private double _fingerprintGlassWidth, _fingerprintGlassHeight;
    private bool _fingerprintYDown, _fingerprintOverview, _fingerprintPlacement, _fingerprintHeadRow,
        _fingerprintCellGroupLayout, _fingerprintFitCellGroups;
    private Rect _glassBounds;
    private Rect _allCellsButton;
    private readonly Dictionary<(int X, int Y), List<int>> _hitBuckets = [];
    private Dictionary<string, CManualInspectionUiPoint> _pointByKey = new(StringComparer.Ordinal);
    private HashSet<string> _visibleKeys = new(StringComparer.Ordinal);
    private CManualInspectionUiSnapshot _snapshot = new();
    private string? _representative;
    private string? _focusKey;
    private string? _keyboardAnchorKey;
    private bool _publishingKeyboardSelection;
    private string _colorMode = "level";
    private string _layoutSignature = "";
    private bool _layoutDirty = true;
    private bool _slotsMatchPoints;
    private bool _gesture;
    private bool _panning;
    private bool _additive;
    private bool _moved;
    private int? _overviewClickCell;
    private sealed record ClickSelection(string[] Keys, string? FocusKey, long Version, string Scope);
    private ClickSelection? _selectionBeforeClick;
    private bool _canRestoreClickSelection;
    private bool _previousPressWasOverview;
    private Point _start;
    private Point _last;
    private Vector _startPan;
    private Vector _pan;
    private double _zoom = 1;
    private string? _hoverKey;
    private readonly ToolTip _tip = new() { Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint };
    private readonly DispatcherTimer _measurementBlinkTimer;
    private HashSet<string> _measurementBlinkKeys = new(StringComparer.Ordinal);
    private bool _measurementBlinkVisible;
    private readonly DispatcherTimer _locationBlinkTimer;
    private string? _locatedPointKey;
    private bool _locationBlinkVisible;
    private int _locationBlinkTicks;

    public event EventHandler<CManualInspectionSelectionEventArgs>? SelectionRequested;
    public event EventHandler<CManualInspectionOperationEventArgs>? OperationRequested;
    public event EventHandler<CManualInspectionOperationEventArgs>? ValueInputRequested;
    public event EventHandler? ViewChanged;
    public event EventHandler<int>? CellRequested;
    public event EventHandler? AllCellsRequested;
    public event Action<string>? MessageRequested;
    internal Func<IReadOnlyList<string>, string?, ContextMenu?>? OperationMenuFactory { get; set; }
    public double Zoom => _zoom;
    public Vector Pan => _pan;
    public bool IsPanTool { get; set; }
    public bool NavigateCellHeadersOnClick { get; set; }
    public bool IsReadOnly { get; set; }
    public bool UseCompactShotToolTips { get; set; }
    public bool DisplayValuesInMm
    {
        get => _displayValuesInMm;
        set { if (_displayValuesInMm == value) return; _displayValuesInMm = value; InvalidateVisual(); }
    }
    public bool ShowTileValues
    {
        get => _showTileValues;
        set { if (_showTileValues == value) return; _showTileValues = value; InvalidateVisual(); }
    }
    private bool _showMeasuredTileValues;
    public bool ShowMeasuredTileValues
    {
        get => _showMeasuredTileValues;
        set { if (_showMeasuredTileValues == value) return; _showMeasuredTileValues = value; InvalidateVisual(); }
    }
    public bool ShowMapDescription
    {
        get => _showMapDescription;
        set
        {
            if (_showMapDescription == value) return;
            _showMapDescription = value;
            _layoutDirty = true;
            InvalidateVisual();
        }
    }
    public bool ShowAllCellsButton
    {
        get => _showAllCellsButton;
        set
        {
            if (_showAllCellsButton == value) return;
            _showAllCellsButton = value;
            _layoutDirty = true;
            InvalidateVisual();
        }
    }
    private bool _showTileValues;
    private bool _displayValuesInMm;
    private bool _showMapDescription = true;
    private bool _showAllCellsButton = true;
    private double _maximumTileHeight = double.PositiveInfinity;
    private bool _limitShotTileSize;

    internal bool LimitShotTileSize
    {
        get => _limitShotTileSize;
        set
        {
            if (_limitShotTileSize == value) return;
            _limitShotTileSize = value;
            _layoutDirty = true;
            InvalidateVisual();
        }
    }

    public double MaximumTileHeight
    {
        get => _maximumTileHeight;
        set
        {
            var next = double.IsFinite(value) && value > 0 ? value : double.PositiveInfinity;
            if (_maximumTileHeight.Equals(next)) return;
            _maximumTileHeight = next;
            _layoutDirty = true;
            InvalidateVisual();
        }
    }

    public CManualInspectionMapControl()
    {
        _measurementBlinkTimer = new DispatcherTimer(DispatcherPriority.Render, Dispatcher)
        { Interval = TimeSpan.FromMilliseconds(500) };
        _measurementBlinkTimer.Tick += (_, _) => AdvanceMeasurementBlink();
        _locationBlinkTimer=new DispatcherTimer(DispatcherPriority.Render,Dispatcher)
        { Interval=TimeSpan.FromMilliseconds(500) };
        _locationBlinkTimer.Tick+=(_,_)=>AdvanceLocationBlink();
        Focusable = true;
        ClipToBounds = true;
        SnapsToDevicePixels = true;
        MinHeight = 100;
        Cursor = Cursors.Cross;
        SetResourceReference(BackgroundProperty, "GridBackgroundBrush");
        SetResourceReference(ForegroundProperty, "TextPrimaryBrush");
        SetResourceReference(BorderBrushProperty, "GridLineBrush");
        ToolTip = _tip;
        _tip.SetResourceReference(Control.BackgroundProperty, "PreviewHoverTipBackgroundBrush");
        _tip.SetResourceReference(Control.ForegroundProperty, "PreviewHoverTipTextBrush");
        ToolTipService.SetInitialShowDelay(this, 180);
        ToolTipService.SetShowDuration(this, 15000);
        AutomationProperties.SetName(this, "리뷰 측정 위치 논리 행렬");
        AutomationProperties.SetHelpText(this, "전체 Cell 보기에서는 셀 내부를 클릭하면 해당 Cell을 엽니다. 드래그로 측정점을 선택하고 Ctrl 드래그로 추가합니다. 단일 Cell에서는 Ctrl 클릭으로 복수 선택합니다. 방향키는 한 점, Ctrl 방향키는 행·열 끝, Shift 방향키는 사각 범위, Ctrl Shift 방향키는 끝까지 범위를 선택합니다. Space는 동작 메뉴, Esc는 메뉴 닫기, Ctrl 휠은 확대, Alt 방향키는 화면 이동입니다. 단일 Cell의 측정점 더블클릭은 편차 키패드 입력, 빈 공간 더블클릭은 맞춤입니다.");
        SizeChanged += (_, _) => { _layoutDirty = true; InvalidateVisual(); };
        Loaded += (_, _) => UpdateMeasurementBlink();
        IsVisibleChanged += (_, _) => { UpdateMeasurementBlink(); if (!IsVisible) ClearLocationBlink(); };
        Unloaded += (_, _) =>
        {
            CancelGesture(true); _tip.IsOpen = false; if (ContextMenu is not null) ContextMenu.IsOpen = false;
            _measurementBlinkTimer.Stop(); _measurementBlinkVisible = false;
            ClearLocationBlink();
        };
    }


    protected override AutomationPeer OnCreateAutomationPeer() => new CManualInspectionSurfacePeer(this);

    public void Configure(CManualInspectionUiSnapshot snapshot,
        IReadOnlyList<CManualInspectionUiPoint> allScopedPoints,
        IReadOnlyList<CManualInspectionUiPoint> visiblePoints, IEnumerable<string> selectedKeys,
        string? focusKey, string? representativeKey, string colorMode, string scopeSignature,
        bool showCellOverview = false, bool preserveCellPlacement = false, bool arrangeHeadGroupsHorizontally = false,
        bool arrangeCellGroupsByRecipeLayout = false, bool fitCellGroupsToViewport = false,
        IEnumerable<string>? inspectionTargetKeys = null)
    {
        if (ContextMenu?.IsOpen == true) ContextMenu.IsOpen = false;
        var workspaceChanged = _snapshot.RecipeId != snapshot.RecipeId || _snapshot.RunId != snapshot.RunId
            || _snapshot.CoordinateSignature != snapshot.CoordinateSignature;
        if (_locatedPointKey is not null && workspaceChanged) ClearLocationBlink();
        var hadHover = _hoverKey is not null;
        var colorChanged = _colorMode != colorMode || _snapshot.LevelMetric != snapshot.LevelMetric
            || !_snapshot.LevelBoundsUm.SequenceEqual(snapshot.LevelBoundsUm)
            || !_snapshot.LevelColors.SequenceEqual(snapshot.LevelColors);
        if (workspaceChanged)
        { _measurementBlinkTimer.Stop(); _measurementBlinkKeys.Clear(); }
        var samePoints = ReferenceEquals(_all, allScopedPoints) || _all.Count == allScopedPoints.Count
            && _all.Zip(allScopedPoints).All(pair => ReferenceEquals(pair.First, pair.Second));
        var sameGeometry = !workspaceChanged && (samePoints || _all.Count == allScopedPoints.Count && _all.Zip(allScopedPoints).All(pair =>
            pair.First.Key == pair.Second.Key && pair.First.CellNo == pair.Second.CellNo && pair.First.HeadNo == pair.Second.HeadNo
            && pair.First.Row == pair.Second.Row && pair.First.Column == pair.Second.Column && pair.First.BeamNo == pair.Second.BeamNo));
        var nextVisibleKeys = ReferenceEquals(_visible, visiblePoints)
            || samePoints && ReferenceEquals(_visible, _all) && ReferenceEquals(visiblePoints, allScopedPoints)
            ? _visibleKeys
            : visiblePoints.Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
        var nextSelected = new HashSet<string>(selectedKeys, StringComparer.Ordinal);
        var nextInspectionTargets = inspectionTargetKeys is null
            ? new HashSet<string>(StringComparer.Ordinal)
            : new HashSet<string>(inspectionTargetKeys, StringComparer.Ordinal);
        var visibleChanged = !ReferenceEquals(_visibleKeys, nextVisibleKeys) && !_visibleKeys.SetEquals(nextVisibleKeys);
        var selectionChanged = !_selected.SetEquals(nextSelected);
        var inspectionTargetsChanged = !_inspectionTargets.SetEquals(nextInspectionTargets);
        var selectionPresentationChanged = selectionChanged || _focusKey != focusKey;
        var presentationChanged = inspectionTargetsChanged || _representative != representativeKey || colorChanged;
        var layoutFingerprint = _cellLayoutFingerprint;
        if (!ReferenceEquals(_fingerprintedLayouts,snapshot.CellLayouts) || _fingerprintYDown!=snapshot.CellLayoutYDown
            || _fingerprintGlassWidth!=snapshot.GlassWidthMm || _fingerprintGlassHeight!=snapshot.GlassHeightMm
            || _fingerprintOverview!=showCellOverview || _fingerprintPlacement!=preserveCellPlacement
            || _fingerprintHeadRow!=arrangeHeadGroupsHorizontally
            || _fingerprintCellGroupLayout!=arrangeCellGroupsByRecipeLayout
            || _fingerprintFitCellGroups!=fitCellGroupsToViewport)
        {
            _fingerprintedLayouts=snapshot.CellLayouts;_fingerprintYDown=snapshot.CellLayoutYDown;
            _fingerprintGlassWidth=snapshot.GlassWidthMm;_fingerprintGlassHeight=snapshot.GlassHeightMm;
            _fingerprintOverview=showCellOverview;_fingerprintPlacement=preserveCellPlacement;
            _fingerprintHeadRow=arrangeHeadGroupsHorizontally;
            _fingerprintCellGroupLayout=arrangeCellGroupsByRecipeLayout;
            _fingerprintFitCellGroups=fitCellGroupsToViewport;
            layoutFingerprint = string.Join(";", snapshot.CellLayouts.Select(cell => cell.CellNo + ":" + cell.Enabled + ":"
                + string.Join("/", cell.BoundaryMm.Select(vertex => FormattableString.Invariant($"{vertex.Xmm:R},{vertex.Ymm:R}")))))
                + FormattableString.Invariant($"|{snapshot.CellLayoutYDown}|{snapshot.GlassWidthMm:R}|{snapshot.GlassHeightMm:R}|{showCellOverview}|{preserveCellPlacement}|{arrangeHeadGroupsHorizontally}|{arrangeCellGroupsByRecipeLayout}|{fitCellGroupsToViewport}");
        }
        var scopeIdentity = snapshot.RecipeId + "|" + snapshot.RunId + "|" + snapshot.CoordinateSignature
            + "|" + scopeSignature + "|" + allScopedPoints.Count + "|" + layoutFingerprint;
        var scopeChanged = _layoutSignature != scopeIdentity;
        if (!sameGeometry || visibleChanged || _layoutSignature != scopeIdentity
            || !_publishingKeyboardSelection && (selectionChanged || _focusKey != focusKey))
            _keyboardAnchorKey = null;
        if (_cellLayoutFingerprint != layoutFingerprint)
        { _cellLayoutFingerprint = layoutFingerprint; sameGeometry = false; InvalidateClickSelection(); }
        if (!samePoints || visibleChanged || _snapshot.Version != snapshot.Version
            || _layoutSignature != scopeIdentity)
            InvalidateClickSelection();
        if (_gesture && (!sameGeometry || visibleChanged || _snapshot.Version != snapshot.Version
            || _layoutSignature != scopeIdentity))
            CancelGesture(true);
        if (!samePoints || _snapshot.Version != snapshot.Version) { _hoverKey = null; _tip.IsOpen = false; }
        _snapshot = snapshot;
        _showCellOverview = showCellOverview;
        _preserveCellPlacement = preserveCellPlacement;
        _arrangeHeadGroupsHorizontally = arrangeHeadGroupsHorizontally;
        _arrangeCellGroupsByRecipeLayout = arrangeCellGroupsByRecipeLayout;
        _fitCellGroupsToViewport = fitCellGroupsToViewport;
        _all = allScopedPoints;
        _visible = visiblePoints;
        if (!samePoints)
        {
            _pointByKey = allScopedPoints.ToDictionary(p => p.Key, StringComparer.Ordinal);
            _slotsMatchPoints = false;
        }
        _visibleKeys = nextVisibleKeys;
        if (_locatedPointKey is {} located && (snapshot.CurrentPositionPointKey!=located || !_visibleKeys.Contains(located)))
            ClearLocationBlink();
        _selected = nextSelected;
        _inspectionTargets = nextInspectionTargets;
        _focusKey = focusKey;
        var oldBlinkKeys = _measurementBlinkKeys;
        var oldBlinkVisible = _measurementBlinkVisible;
        UpdateMeasurementBlink();
        var blinkChanged = oldBlinkVisible != _measurementBlinkVisible || !oldBlinkKeys.SetEquals(_measurementBlinkKeys);
        _representative = representativeKey;
        _colorMode = colorMode;
        var nextSignature = scopeIdentity;
        if (_layoutSignature != nextSignature)
        {
            _layoutSignature = nextSignature;
            _zoom = 1; _pan = default;
            ViewChanged?.Invoke(this, EventArgs.Empty);
        }
        // Only real geometry/scope/size changes rebuild layout. Hidden slots remain.
        if (!sameGeometry) _layoutDirty = true;
        if (_hoverKey is not null && !_visibleKeys.Contains(_hoverKey)) { _hoverKey = null; _tip.IsOpen = false; }
        if (!samePoints || !sameGeometry || visibleChanged || presentationChanged || scopeChanged)
            InvalidateVisual();
        else if (blinkChanged) InvalidateVisual();
        else
        {
            if (selectionPresentationChanged) RedrawSelectionOverlay();
            if (selectionPresentationChanged || hadHover && _hoverKey is null) RedrawPointerOverlay();
        }
    }

    public void ResetView()
    {
        CancelGesture(false); _tip.IsOpen = false; _hoverKey = null;
        _zoom = 1; _pan = default;
        ViewChanged?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
    }

    public void RestoreView(double zoom, Vector pan)
    {
        if (!double.IsFinite(zoom) || !double.IsFinite(pan.X) || !double.IsFinite(pan.Y))
            throw new ArgumentOutOfRangeException(nameof(zoom), "보기 배율과 이동값은 유한한 숫자여야 합니다.");
        CancelGesture(false); _tip.IsOpen = false; _hoverKey = null;
        _zoom = Math.Clamp(zoom, .4, 12); _pan = pan;
        ViewChanged?.Invoke(this, EventArgs.Empty); InvalidateVisual();
    }

    public void PanBy(Vector delta)
    {
        if (!double.IsFinite(delta.X) || !double.IsFinite(delta.Y)) return;
        var next = _pan + delta; if (!double.IsFinite(next.X) || !double.IsFinite(next.Y)) return;
        _pan = next; InvalidateVisual();
    }
    public bool TryCancelGesture()
    {
        if (TryCloseOperationMenu()) return true;
        if (!_gesture) return false;
        CancelGesture(true); return true;
    }

    public void ZoomAt(double factor, Point origin)
    {
        if (!double.IsFinite(factor) || factor <= 0 || !double.IsFinite(origin.X) || !double.IsFinite(origin.Y)) return;
        var old = _zoom;
        var zoom = Math.Clamp(old * factor, 0.4, 12);
        var pan = new Vector(origin.X - (origin.X - _pan.X) * zoom / old,
            origin.Y - (origin.Y - _pan.Y) * zoom / old);
        if (!double.IsFinite(pan.X) || !double.IsFinite(pan.Y)) return;
        _zoom = zoom; _pan = pan;
        ViewChanged?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
    }

    private void BuildLayout()
    {
        if (!_layoutDirty) return;
        _layoutDirty = false;
        _slotsMatchPoints = true;
        _slots.Clear(); _frames.Clear(); _cellHeaders.Clear(); _overviewPolygons.Clear(); _overviewFrames.Clear(); _glassBounds = Rect.Empty;
        _cellLabels.Clear(); _cellLabelLayoutKey = "";
        _hasRecipeLayout = false;
        _hasCompactCellLayout = false;
        var width = Math.Max(80, ActualWidth);
        var height = Math.Max(80, ActualHeight);
        _allCellsButton = ShowAllCellsButton && !_showCellOverview && (_snapshot.Points.Count > 0 || _snapshot.CellLayouts.Count > 0)
            ? new Rect(Math.Max(8, width - 93), 1, 82, 18) : Rect.Empty;
        _slots.EnsureCapacity(_all.Count);
        var groups = _all.GroupBy(p => (p.CellNo, p.HeadNo))
            .OrderBy(g => g.Key.CellNo)
            // Head 0 is an unassigned diagnostic group, not a scanner located before H01.
            // Keep every real H01-H08 group in physical order and place unassigned/invalid
            // groups after them so the H08-side matrix is not visually mirrored.
            .ThenBy(g => g.Key.HeadNo is >= 1 and <= 8 ? g.Key.HeadNo : int.MaxValue)
            .ThenBy(g => g.Key.HeadNo)
            .ToArray();
        if (_showCellOverview && BuildRecipeOverview(width, height)) { _hasRecipeLayout = true; return; }
        if (groups.Length == 0) return;
        // A logical Row/Column matrix, not a drawing in stage millimetres. HEAD view keeps the
        // recipe's Cell row/column order while removing unrelated empty bands. CELL view keeps
        // each Head as its own card and joins those cards horizontally.
        var shapes = groups.Select(g => (Columns: g.Select(p => p.Column).Distinct().Count(), Rows: g.Select(p => p.Row).Distinct().Count())).ToArray();
        var compactPlacement = new Dictionary<int, (int Column, int Row)>();
        var compactColumns = 0;
        var compactRows = 0;
        var groupPlacement = new Dictionary<(int CellNo, int HeadNo), (int Column, int Row)>();
        var groupColumns = 0;
        var groupRows = 0;
        var hasRecipeGroupPlacement = _arrangeCellGroupsByRecipeLayout
            && TryGetPhysicalCellGroupGrid(_snapshot, groups.Select(group => group.Key),
                out groupPlacement, out groupColumns, out groupRows);
        var hasCompactPlacement = !hasRecipeGroupPlacement && _preserveCellPlacement
            && TryGetCompactCellGrid(_snapshot, groups.Select(group => group.Key.CellNo), out compactPlacement, out compactColumns, out compactRows);
        var horizontalHeadRow = _arrangeHeadGroupsHorizontally
            && groups.Select(group => group.Key.CellNo).Distinct().Count() == 1;
        var columns = hasRecipeGroupPlacement ? groupColumns : hasCompactPlacement ? compactColumns : horizontalHeadRow ? groups.Length : 1;
        var rows = hasRecipeGroupPlacement ? groupRows : hasCompactPlacement ? compactRows : 1;
        if (hasCompactPlacement || hasRecipeGroupPlacement) _hasCompactCellLayout = true;
        if (!hasRecipeGroupPlacement && !hasCompactPlacement && !horizontalHeadRow)
        {
            var bestPitch = 0d;
            var narrowestAspect = Math.Max(.05, shapes.Min(shape => (double)shape.Columns / Math.Max(1, shape.Rows)));
            var maximumColumns = Math.Min(groups.Length, Math.Max(12,
                (int)Math.Ceiling(Math.Sqrt(groups.Length * width / height / narrowestAspect) * 2) + 8));
            for (var candidate = 1; candidate <= maximumColumns; candidate++)
            {
                var lines = (int)Math.Ceiling((double)groups.Length / candidate);
                var candidateGap = Math.Min(17, Math.Max(.1, height / lines / 8));
                var candidateWidth = Math.Max(.01, (width - 40 - (candidate - 1) * candidateGap) / candidate);
                var candidateHeight = Math.Max(.01, (height - 40 - (lines - 1) * candidateGap) / lines);
                var candidateTitle = Math.Min(22, candidateHeight * .2);
                var pitch = shapes.Min(shape => Math.Min(candidateWidth / Math.Max(1, shape.Columns),
                    (candidateHeight - candidateTitle) / Math.Max(1, shape.Rows)));
                if (pitch > bestPitch) { bestPitch = pitch; columns = candidate; }
            }
            rows = Math.Max(1, (int)Math.Ceiling((double)groups.Length / columns));
        }
        var margin = hasRecipeGroupPlacement ? 3d : ShowMapDescription ? 20d : 8d;
        // A full 6GH dataset may contain hundreds of Cell/Head groups. Scale the
        // gutters and heading bands too, so Fit does not silently crop lower cells.
        var gap = hasRecipeGroupPlacement
            ? 4d
            : Math.Min(17, Math.Max(0.1, height / Math.Max(1, rows) / 8));
        var placements = groups.Select((group, index) => hasRecipeGroupPlacement
            ? groupPlacement[group.Key]
            : hasCompactPlacement ? compactPlacement[group.Key.CellNo]
            : horizontalHeadRow ? (index, 0) : (index % columns, index / columns)).ToArray();
        var frameX = new double[groups.Length];
        var frameY = new double[groups.Length];
        var frameWidth = new double[groups.Length];
        var frameHeight = new double[groups.Length];
        var frameTitle = new double[groups.Length];
        var equalizeShotSize = hasRecipeGroupPlacement || hasCompactPlacement || horizontalHeadRow;
        if (equalizeShotSize)
        {
            var rowNumbers = placements.Select(placement => placement.Item2).Distinct().Order().ToArray();
            var title = Math.Min(22, Math.Max(8,
                (height - margin * 2 - gap * Math.Max(0, rowNumbers.Length - 1)) / Math.Max(1, rowNumbers.Length) * .2));
            var rowIndexes = rowNumbers.ToDictionary(row => row,
                row => Enumerable.Range(0, groups.Length).Where(index => placements[index].Item2 == row)
                    .OrderBy(index => placements[index].Item1).ToArray());
            if (hasRecipeGroupPlacement && !_fitCellGroupsToViewport)
            {
                // 검사 결과 ALL은 대상 Shot만 담되 카드 순서는 Glass의 실제 Cell 행렬을 따른다.
                // X/Y를 읽을 수 있는 최소 타일 크기를 보장하므로 필요한 경우 결과 영역만 스크롤한다.
                var y = margin;
                foreach (var row in rowNumbers)
                {
                    var indexes = rowIndexes[row];
                    var rowHeight = indexes.Max(index => Math.Max(72,
                        InspectionCardTitleHeight + Math.Max(1, shapes[index].Rows) * InspectionTileHeight));
                    var x = margin;
                    foreach (var index in indexes)
                    {
                        var cardWidth = Math.Max(InspectionCardMinWidth,
                            Math.Max(1, shapes[index].Columns) * InspectionTileWidth);
                        frameX[index] = x;
                        frameY[index] = y;
                        frameWidth[index] = cardWidth;
                        frameHeight[index] = rowHeight;
                        frameTitle[index] = Math.Min(InspectionCardTitleHeight, rowHeight * .35);
                        x += cardWidth + gap;
                    }
                    y += rowHeight + gap;
                }
            }
            else if (hasRecipeGroupPlacement)
            {
                // ALL Review Offset은 Glass의 실제 Cell 행과 좌우 순서만 보존한다.
                // 내부 Shot 열 수로 카드 폭을 정하면 2열 Cell은 제목조차 보이지 않을 만큼
                // 가늘어지므로, 각 물리 행의 CELL/HEAD 카드를 같은 폭으로 한 화면에 맞춘다.
                var rowHeight = Math.Max(.1,
                    (height - margin * 2 - gap * Math.Max(0, rowNumbers.Length - 1))
                    / Math.Max(1, rowNumbers.Length));
                var y = margin;
                foreach (var row in rowNumbers)
                {
                    var indexes = rowIndexes[row];
                    var groupWidth = Math.Max(2,
                        (width - margin * 2 - gap * Math.Max(0, indexes.Length - 1))
                        / Math.Max(1, indexes.Length));
                    var x = margin;
                    foreach (var index in indexes)
                    {
                        frameX[index] = x;
                        frameY[index] = y;
                        frameWidth[index] = groupWidth;
                        frameHeight[index] = rowHeight;
                        frameTitle[index] = Math.Min(title, rowHeight * .35);
                        x += groupWidth + gap;
                    }
                    y += rowHeight + gap;
                }
            }
            else
            {
                var tileWidth = rowIndexes.Values.Min(indexes =>
                    Math.Max(.01, (width - margin * 2 - gap * Math.Max(0, indexes.Length - 1))
                        / Math.Max(1, indexes.Sum(index => Math.Max(1, shapes[index].Columns)))));
                var maximumRows = rowNumbers.ToDictionary(row => row,
                    row => rowIndexes[row].Max(index => Math.Max(1, shapes[index].Rows)));
                var availableGridHeight = height - margin * 2 - gap * Math.Max(0, rowNumbers.Length - 1)
                    - title * rowNumbers.Length;
                var tileHeight = Math.Min(_maximumTileHeight, Math.Max(.01, availableGridHeight
                    / Math.Max(1, maximumRows.Values.Sum())));
                var y = margin;
                foreach (var row in rowNumbers)
                {
                    var indexes = rowIndexes[row];
                    var rowWidth = indexes.Sum(index => Math.Max(1, shapes[index].Columns) * tileWidth)
                        + gap * Math.Max(0, indexes.Length - 1);
                    var x = margin + Math.Max(0, (width - margin * 2 - rowWidth) / 2);
                    foreach (var index in indexes)
                    {
                        frameX[index] = x;
                        frameY[index] = y;
                        frameWidth[index] = Math.Max(2, Math.Max(1, shapes[index].Columns) * tileWidth);
                        frameHeight[index] = Math.Max(.1, title + Math.Max(1, shapes[index].Rows) * tileHeight);
                        frameTitle[index] = title;
                        x += frameWidth[index] + gap;
                    }
                    y += title + maximumRows[row] * tileHeight + gap;
                }
            }
        }
        else
        {
            var groupWidth = Math.Max(2, (width - margin * 2 - gap * (columns - 1)) / columns);
            var groupHeight = Math.Max(0.1, (height - margin * 2 - gap * (rows - 1)) / rows);
            var title = Math.Min(22, groupHeight * 0.2);
            for (var index = 0; index < groups.Length; index++)
            {
                frameX[index] = margin + placements[index].Item1 * (groupWidth + gap);
                frameY[index] = margin + placements[index].Item2 * (groupHeight + gap);
                frameWidth[index] = groupWidth;
                frameHeight[index] = groupHeight;
                frameTitle[index] = title;
            }
        }
        var allCellsPlaced = false;
        for (var i = 0; i < groups.Length; i++)
        {
            var group = groups[i];
            var currentWidth = frameWidth[i];
            var currentHeight = frameHeight[i];
            var title = frameTitle[i];
            var gx = frameX[i];
            var gy = frameY[i];
            var gridHeight = Math.Max(.01, currentHeight - title);
            var gridX = gx;
            var gridY = gy + title;
            var columnKeys = group.Select(p => p.Column).Distinct().OrderBy(x => x).ToArray();
            var rowKeys = group.Select(p => p.Row).Distinct().OrderBy(x => x).ToArray();
            var tileWidth = currentWidth / columnKeys.Length;
            var tileHeight = gridHeight / rowKeys.Length;
            if (_limitShotTileSize)
            {
                // Fit the remaining rows and columns without wrapping SHOTs onto different lines.
                tileWidth = Math.Min(tileWidth, 104);
                tileHeight = Math.Min(tileHeight, _maximumTileHeight);
                currentWidth = columnKeys.Length * tileWidth;
                gridHeight = rowKeys.Length * tileHeight;
                currentHeight = title + gridHeight;
            }
            _frames.Add((new Rect(gx, gy, currentWidth, currentHeight), new Rect(gridX, gridY, currentWidth, gridHeight),
                $"CELL {group.Key.CellNo}  ·  " + (group.Key.HeadNo > 0 ? $"H{group.Key.HeadNo:00}" : "미배정"), $"{rowKeys.Length}행 × {columnKeys.Length}열"));
            // One overview action per map: prefer the first readable row/column heading.
            // Small multi-head groups retain the single fixed fallback above the matrix.
            var allCells = ShowAllCellsButton && !_showCellOverview && !allCellsPlaced && currentWidth > 180 && title > 14
                ? new Rect(gx + currentWidth - 77, gy + 2, 73, Math.Min(18, title - 2)) : Rect.Empty;
            _cellHeaders.Add((group.Key.CellNo, new Rect(gx, gy, Math.Min(currentWidth, 160), title), allCells));
            if (!allCells.IsEmpty) { allCellsPlaced = true; _allCellsButton = Rect.Empty; }
            var columnMap = columnKeys.Select((key, index) => (key, index)).ToDictionary(x => x.key, x => x.index);
            var rowMap = rowKeys.Select((key, index) => (key, index)).ToDictionary(x => x.key, x => x.index);
            // Most recipe grids have one beam per location. Keep the original group order
            // and avoid allocating and sorting hundreds of thousands of one-element groups.
            // A repeated location still uses the full beam ordering and subdivision below.
            var area = (long)columnKeys.Length * rowKeys.Length;
            if (area <= 4L * group.Count() && area <= int.MaxValue)
            {
                var occupied = new bool[(int)area];
                var start = _slots.Count;
                var unique = true;
                foreach (var point in group)
                {
                    var x = columnMap[point.Column];
                    var y = rowMap[point.Row];
                    var index = y * columnKeys.Length + x;
                    if (occupied[index]) { unique = false; break; }
                    occupied[index] = true;
                    _slots.Add(new Slot(point, new Rect(gridX + x * tileWidth, gridY + y * tileHeight, tileWidth, tileHeight)));
                }
                if (unique) continue;
                _slots.RemoveRange(start, _slots.Count - start);
            }
            foreach (var bucket in group.GroupBy(p => (p.Row, p.Column)))
            {
                var points = bucket.OrderBy(p => p.BeamNo).ThenBy(p => p.Key, StringComparer.Ordinal).ToArray();
                var subColumns = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(points.Length)));
                var subRows = Math.Max(1, (int)Math.Ceiling((double)points.Length / subColumns));
                for (var j = 0; j < points.Length; j++)
                {
                    var p = points[j];
                    _slots.Add(new Slot(p, new Rect(gridX + columnMap[p.Column] * tileWidth + j % subColumns * tileWidth / subColumns,
                        gridY + rowMap[p.Row] * tileHeight + j / subColumns * tileHeight / subRows,
                        tileWidth / subColumns, tileHeight / subRows)));
                }
            }
        }
    }

    internal static bool TryGetCompactCellGrid(CManualInspectionUiSnapshot snapshot, IEnumerable<int> cellNumbers,
        out Dictionary<int, (int Column, int Row)> placement, out int columns, out int rows)
    {
        placement = [];
        columns = rows = 0;
        var requested = cellNumbers.Where(cell => cell > 0).Distinct().ToArray();
        if (requested.Length == 0 || snapshot.CellLayouts.Count == 0) return false;
        var requestedSet = requested.ToHashSet();
        var layouts = snapshot.CellLayouts.Where(layout => requestedSet.Contains(layout.CellNo)).ToArray();
        if (layouts.Length != requested.Length || layouts.Select(layout => layout.CellNo).Distinct().Count() != requested.Length
            || layouts.Any(layout => !ValidCompactLayout(layout))) return false;

        static double CenterX(CManualInspectionUiCellLayout layout) => layout.BoundaryMm.Average(vertex => vertex.Xmm);
        static double CenterY(CManualInspectionUiCellLayout layout) => layout.BoundaryMm.Average(vertex => vertex.Ymm);
        static double SpanX(CManualInspectionUiCellLayout layout) =>
            layout.BoundaryMm.Max(vertex => vertex.Xmm) - layout.BoundaryMm.Min(vertex => vertex.Xmm);
        static double SpanY(CManualInspectionUiCellLayout layout) =>
            layout.BoundaryMm.Max(vertex => vertex.Ymm) - layout.BoundaryMm.Min(vertex => vertex.Ymm);
        var xTolerance = Math.Max(.000001, layouts.Select(SpanX).Where(value => value > 0).DefaultIfEmpty(.000004).Average() * .2);
        var yTolerance = Math.Max(.000001, layouts.Select(SpanY).Where(value => value > 0).DefaultIfEmpty(.000004).Average() * .2);
        var xBands = AxisBands(layouts.Select(CenterX), xTolerance, ascending: true);
        var yBands = AxisBands(layouts.Select(CenterY), yTolerance, ascending: snapshot.CellLayoutYDown);
        if (xBands.Count == 0 || yBands.Count == 0) return false;

        foreach (var layout in layouts)
        {
            var slot = (ClosestBand(xBands, CenterX(layout)), ClosestBand(yBands, CenterY(layout)));
            if (placement.Values.Contains(slot)) return false;
            placement[layout.CellNo] = slot;
        }
        columns = xBands.Count;
        rows = yBands.Count;
        return true;
    }

    internal static bool TryGetPhysicalCellGroupGrid(CManualInspectionUiSnapshot snapshot,
        IEnumerable<(int CellNo, int HeadNo)> groupKeys,
        out Dictionary<(int CellNo, int HeadNo), (int Column, int Row)> placement,
        out int columns,
        out int rows)
    {
        placement = [];
        columns = rows = 0;
        var groups = groupKeys.Distinct().ToArray();
        if (groups.Length == 0 || !TryGetCompactCellGrid(snapshot, groups.Select(group => group.CellNo),
                out var cellPlacement, out _, out var cellRows))
        {
            return false;
        }

        foreach (var row in groups.GroupBy(group => cellPlacement[group.CellNo].Row).OrderBy(group => group.Key))
        {
            var ordered = row
                .OrderBy(group => cellPlacement[group.CellNo].Column)
                .ThenBy(group => group.CellNo)
                .ThenBy(group => group.HeadNo is >= 1 and <= 8 ? group.HeadNo : int.MaxValue)
                .ThenBy(group => group.HeadNo)
                .ToArray();
            for (var column = 0; column < ordered.Length; column++)
            {
                placement[ordered[column]] = (column, row.Key);
            }
            columns = Math.Max(columns, ordered.Length);
        }
        rows = cellRows;
        return placement.Count == groups.Length && columns > 0 && rows > 0;
    }

    private static IReadOnlyList<double> AxisBands(IEnumerable<double> values, double tolerance, bool ascending)
    {
        var ordered = ascending ? values.Order().ToArray() : values.OrderDescending().ToArray();
        var bands = new List<double>();
        var counts = new List<int>();
        foreach (var value in ordered)
        {
            if (bands.Count == 0 || Math.Abs(value - bands[^1]) > tolerance)
            {
                bands.Add(value);
                counts.Add(1);
                continue;
            }
            var count = counts[^1] + 1;
            bands[^1] = (bands[^1] * counts[^1] + value) / count;
            counts[^1] = count;
        }
        return bands;
    }

    private static int ClosestBand(IReadOnlyList<double> bands, double value)
    {
        var best = 0;
        for (var index = 1; index < bands.Count; index++)
            if (Math.Abs(bands[index] - value) < Math.Abs(bands[best] - value)) best = index;
        return best;
    }

    private static bool ValidCompactLayout(CManualInspectionUiCellLayout layout) =>
        layout.CellNo > 0 && layout.BoundaryMm.Count == 4
        && layout.BoundaryMm.All(vertex => double.IsFinite(vertex.Xmm) && double.IsFinite(vertex.Ymm))
        && layout.BoundaryMm.Max(vertex => vertex.Xmm) > layout.BoundaryMm.Min(vertex => vertex.Xmm)
        && layout.BoundaryMm.Max(vertex => vertex.Ymm) > layout.BoundaryMm.Min(vertex => vertex.Ymm);

    private bool BuildRecipeOverview(double width, double height)
    {
        var grouped = _all.GroupBy(point => point.CellNo).ToArray();
        var scopedByCell = grouped.ToDictionary(group => group.Key, group => group.ToDictionary(point => point.Key, StringComparer.Ordinal));
        var completeByCell = _snapshot.Points.GroupBy(point => point.CellNo).ToDictionary(group => group.Key, group => group.ToArray());
        var cells = new Dictionary<int, CManualInspectionUiCellLayout>();
        foreach (var layout in _snapshot.CellLayouts)
        {
            if (layout.CellNo <= 0 || layout.BoundaryMm.Count != 4
                || layout.BoundaryMm.Any(vertex => !double.IsFinite(vertex.Xmm) || !double.IsFinite(vertex.Ymm))
                || !cells.TryAdd(layout.CellNo, layout)) return false;
            var a = layout.BoundaryMm[0]; var b = layout.BoundaryMm[1]; var d = layout.BoundaryMm[3];
            if (Math.Abs((b.Xmm - a.Xmm) * (d.Ymm - a.Ymm) - (b.Ymm - a.Ymm) * (d.Xmm - a.Xmm)) < 1e-12) return false;
            var c = layout.BoundaryMm[2];
            if (Math.Abs(c.Xmm - (b.Xmm + d.Xmm - a.Xmm)) > .000001 || Math.Abs(c.Ymm - (b.Ymm + d.Ymm - a.Ymm)) > .000001) return false;
        }
        if (grouped.Any(group => !cells.ContainsKey(group.Key))) return false;
        var layouts = cells.Values.ToArray(); if (layouts.Length == 0) return false;
        var xmin = layouts.Min(cell => cell.BoundaryMm.Min(vertex => vertex.Xmm));
        var xmax = layouts.Max(cell => cell.BoundaryMm.Max(vertex => vertex.Xmm));
        var ymin = layouts.Min(cell => cell.BoundaryMm.Min(vertex => vertex.Ymm));
        var ymax = layouts.Max(cell => cell.BoundaryMm.Max(vertex => vertex.Ymm));
        var hasGlass = double.IsFinite(_snapshot.GlassWidthMm) && _snapshot.GlassWidthMm > 0
            && double.IsFinite(_snapshot.GlassHeightMm) && _snapshot.GlassHeightMm > 0;
        if (hasGlass) { xmin = Math.Min(xmin, 0); ymin = Math.Min(ymin, 0); xmax = Math.Max(xmax, _snapshot.GlassWidthMm); ymax = Math.Max(ymax, _snapshot.GlassHeightMm); }
        if (!double.IsFinite(xmax - xmin) || !double.IsFinite(ymax - ymin) || xmax <= xmin || ymax <= ymin) return false;
        var scale = Math.Min(Math.Max(1, width - 48) / (xmax - xmin), Math.Max(1, height - 56) / (ymax - ymin));
        var ox = (width - (xmax - xmin) * scale) / 2; var oy = 32 + (height - 48 - (ymax - ymin) * scale) / 2;
        Point Display(double x, double y) => new(ox + (x - xmin) * scale,
            oy + (_snapshot.CellLayoutYDown ? y - ymin : ymax - y) * scale);
        if (hasGlass)
        {
            var a = Display(0, 0); var b = Display(_snapshot.GlassWidthMm, _snapshot.GlassHeightMm);
            _glassBounds = new Rect(a, b);
        }
        foreach (var layout in layouts)
        {
            var corners = layout.BoundaryMm.Select(vertex => Display(vertex.Xmm, vertex.Ymm)).ToArray();
            var bounds = Bounds(corners);
            var wholeCell = completeByCell.GetValueOrDefault(layout.CellNo) ?? [];
            var rows = wholeCell.Select(point => point.Row).Distinct().OrderBy(row => row).ToArray();
            var columns = wholeCell.Select(point => point.Column).Distinct().OrderBy(column => column).ToArray();
            _frames.Add((bounds, bounds, $"CELL {layout.CellNo}" + (layout.Enabled ? "" : " · 미사용"), $"{rows.Length}행 × {columns.Length}열"));
            _overviewFrames.Add(corners);
            _cellHeaders.Add((layout.CellNo, new Rect(bounds.Left, bounds.Top, Math.Min(bounds.Width, 170), Math.Min(19, Math.Max(4, bounds.Height * .2))), Rect.Empty));
            if (rows.Length == 0 || columns.Length == 0) continue;
            var rowIndices = rows.Select((key, index) => (key, index)).ToDictionary(pair => pair.key, pair => pair.index);
            var columnIndices = columns.Select((key, index) => (key, index)).ToDictionary(pair => pair.key, pair => pair.index);
            if (!scopedByCell.TryGetValue(layout.CellNo, out var cellPoints)) continue;
            Point Affine(double u, double v) => corners[0] + (corners[1] - corners[0]) * u + (corners[3] - corners[0]) * v;
            foreach (var bucket in wholeCell.GroupBy(point => (point.Row, point.Column)))
            {
                var points = bucket.OrderBy(point => point.BeamNo).ThenBy(point => point.Key, StringComparer.Ordinal).ToArray();
                var nc = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(points.Length))); var nr = Math.Max(1, (int)Math.Ceiling((double)points.Length / nc));
                for (var index = 0; index < points.Length; index++)
                {
                    if (!cellPoints.TryGetValue(points[index].Key, out var point)) continue;
                    var u0 = (columnIndices[point.Column] + (double)(index % nc) / nc) / columns.Length;
                    var u1 = (columnIndices[point.Column] + (double)(index % nc + 1) / nc) / columns.Length;
                    var v0 = (rowIndices[point.Row] + (double)(index / nc) / nr) / rows.Length;
                    var v1 = (rowIndices[point.Row] + (double)(index / nc + 1) / nr) / rows.Length;
                    var polygon = new[] { Affine(u0, v0), Affine(u1, v0), Affine(u1, v1), Affine(u0, v1) };
                    _overviewPolygons[point.Key] = polygon; _slots.Add(new(point, Bounds(polygon)));
                }
            }
        }
        return true;
    }

    private static Rect Bounds(IEnumerable<Point> points)
    { var values = points.ToArray(); return new Rect(new Point(values.Min(point => point.X), values.Min(point => point.Y)), new Point(values.Max(point => point.X), values.Max(point => point.Y))); }

    protected override void OnRender(DrawingContext context)
    {
        base.OnRender(context);
        BuildLayout(); _hits.Clear(); _hitBuckets.Clear(); _hitPolygons.Clear(); _hitByKey.Clear();
        context.DrawRectangle(Background ?? Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));
        context.PushClip(new RectangleGeometry(new Rect(0, 0, ActualWidth, ActualHeight)));
        var viewport = new Rect(0, 0, ActualWidth, ActualHeight);
        var line = BorderBrush ?? Brushes.Gray;
        var accent = CManualInspectionDrawing.Resource(this, "AccentBrush", Brushes.SteelBlue);
        // Reuse identical outlines within one frame. Giving thousands of individual WPF
        // pens the same theme brush makes both drawing and releasing the frame expensive.
        var outlinePens = new Dictionary<(Brush Brush, double Width), Pen>();
        Pen OutlinePen(Brush brush, double width)
        {
            if (!outlinePens.TryGetValue((brush, width), out var pen))
            {
                pen = new Pen(brush, width);
                if (brush.IsFrozen) pen.Freeze();
                outlinePens.Add((brush, width), pen);
            }
            return pen;
        }
        var compactInspectionPen = OutlinePen(accent, .8);
        if (ShowMapDescription && _frames.Count > 0) CManualInspectionDrawing.Text(context, this,
            _hasRecipeLayout ? "전체 CELL · 레시피 실제 배치 / 타일은 논리 측정 격자 / 이동은 원래 계획 좌표 사용"
                : _hasCompactCellLayout ? "선택 HEAD · 실제 CELL 행열 순서 / 빈 Glass 열은 압축 표시"
                : _showCellOverview ? "실제 배치 정보 미확인 · CELL/HEAD 논리 분리 표시" : "단일 CELL · 행/열 논리 측정 격자", new Point(12, 2), 9, Foreground, false,
            Math.Max(1, ActualWidth - (_allCellsButton.IsEmpty ? 24 : 112)), singleLine: true);
        if (!_glassBounds.IsEmpty) context.DrawRectangle(null, new Pen(line, 1), Screen(_glassBounds));
        for (var frameIndex = 0; frameIndex < _frames.Count; frameIndex++)
        {
            var frame = _frames[frameIndex];
            var r = Screen(frame.Bounds);
            if (!r.IntersectsWith(viewport)) continue;
            if (r.Width > 25 && r.Height > 22)
            {
                if (_hasRecipeLayout) DrawPolygon(context, _overviewFrames[frameIndex].Select(Screen).ToArray(), null, new Pen(line, 1));
                else context.DrawRoundedRectangle(null, new Pen(line, .7), r, 5, 5);
            }
            if (!_hasRecipeLayout && r.Height > 28 && r.Width > 32)
            {
                var all = _cellHeaders[frameIndex].AllCells;
                var fullTitle = r.Width > 95 && r.Height > 48;
                if (fullTitle)
                {
                    var extents = r.Width > (all.IsEmpty ? 195 : 245);
                    CManualInspectionDrawing.Text(context, this, frame.Title, new Point(r.Left + 6, r.Top + 2), 11, Foreground, true,
                        Math.Max(1, r.Width - (all.IsEmpty ? 12 : extents ? 164 : 88)), singleLine: true);
                    if (extents) CManualInspectionDrawing.Text(context, this, frame.Extents,
                        new Point(r.Right - (all.IsEmpty ? 94 : 154), r.Top + 3), 9, Foreground, false, all.IsEmpty ? 88 : 68, singleLine: true);
                    if (!all.IsEmpty)
                    {
                        var button = Screen(all);
                        context.DrawRoundedRectangle(CManualInspectionDrawing.Resource(this, "PanelBackgroundBrush", Background ?? Brushes.Transparent), new Pen(accent, .8), button, 3, 3);
                        CManualInspectionDrawing.Text(context, this, "전체 Cell", new Point(button.Left + 6, button.Top + 1), 10, Foreground, true, button.Width - 8, singleLine: true);
                    }
                }
                else
                {
                    var compactTitle = CompactFrameTitle(frame.Title);
                    var textUnits = compactTitle.Sum(character => character > 127 ? 1d : .58d);
                    var fontSize = Math.Clamp((r.Width - 6) / Math.Max(1, textUnits), 7.2, 11.5);
                    CManualInspectionDrawing.Text(context, this, compactTitle,
                        new Point(r.Left + 3, r.Top + 1), fontSize, Foreground, true,
                        Math.Max(1, r.Width - 6), singleLine: true);
                }
            }
        }
        var allVisible = ReferenceEquals(_visible, _all);
        Brush? lastFill = null;
        Brush textBrush = Brushes.Black;
        foreach (var slot in _slots)
        {
            if (!allVisible && !_visibleKeys.Contains(slot.Point.Key)) continue;
            var r = Screen(slot.Bounds);
            if (!r.IntersectsWith(viewport)) continue;
            var p = _slotsMatchPoints ? slot.Point : _pointByKey.GetValueOrDefault(slot.Point.Key) ?? slot.Point;
            // Most Recipe cells are axis aligned. Keep their 32k+ tile draws on the cheap rectangle
            // path; only genuinely rotated cells need per-slot polygon geometry and hit testing.
            var polygon = _overviewPolygons.TryGetValue(p.Key, out var sourcePolygon) && !AxisAligned(sourcePolygon)
                ? sourcePolygon.Select(Screen).ToArray() : null;
            var minimum = Math.Min(r.Width, r.Height);
            if (polygon is not null) minimum = Math.Min((polygon[1] - polygon[0]).Length, (polygon[3] - polygon[0]).Length);
            var inspectionTarget = _inspectionTargets.Contains(p.Key);
            var brush = CManualInspectionDrawing.PointBrush(this, p, _colorMode, _snapshot);
            // Screen-space gutters stay small at any zoom. Subpixel overview slots reduce the
            // gutter proportionally, so a large dataset still has a visibly filled heat-map area.
            var gap = Math.Min(1.5, minimum * .04);
            var tile = new Rect(r.Left + gap / 2, r.Top + gap / 2, Math.Max(.001, r.Width - gap), Math.Max(.001, r.Height - gap));
            if (!ReferenceEquals(lastFill, brush))
            {
                textBrush = TileTextBrush(brush);
                lastFill = brush;
            }
            Point[]? filledPolygon = polygon is null ? null : InsetPolygon(polygon, gap / 2);
            if (filledPolygon is not null)
            { DrawPolygon(context, filledPolygon, brush, null); context.PushClip(PolygonGeometry(filledPolygon)); }
            else context.DrawRectangle(brush, null, tile);
            if (p.IsMasked)
            {
                if (minimum > 4)
                {
                    var inset = Math.Min(5, minimum * .2); var pen = OutlinePen(textBrush, minimum > 12 ? 1.1 : .6);
                    context.DrawLine(pen, new(tile.Left + inset, tile.Top + inset), new(tile.Right - inset, tile.Bottom - inset));
                    context.DrawLine(pen, new(tile.Right - inset, tile.Top + inset), new(tile.Left + inset, tile.Bottom - inset));
                }
            }
            if (inspectionTarget)
            {
                // 전체 Shot을 한 화면에 맞추면 Offset 영역의 펼침 상태에 따라 타일 폭이
                // 4px 아래로 내려갈 수 있다. 화면 폭 때문에 검사 대상 표시가 사라지지
                // 않도록 작은 타일일수록 inset과 선 두께만 줄여서 항상 남긴다.
                var (outlineInset, outerThickness, accentThickness) = SelectionOutlineMetrics(minimum, true);
                var outline = Inset(tile, outlineInset);
                // 전체 Shot 축소 화면에서는 검사 대상이 수만 개가 될 수 있다. 작은 타일은
                // 단일 Accent 선만으로도 구분되므로 이중 외곽선 Draw를 생략한다.
                if (minimum <= 5)
                {
                    if (filledPolygon is not null)
                        DrawPolygon(context, InsetPolygon(filledPolygon, outlineInset), null, compactInspectionPen);
                    else
                        context.DrawRectangle(null, compactInspectionPen, outline);
                }
                else if (filledPolygon is not null)
                {
                    var outlinePolygon = InsetPolygon(filledPolygon, outlineInset);
                    DrawPolygon(context, outlinePolygon, null, OutlinePen(textBrush, outerThickness));
                    DrawPolygon(context, outlinePolygon, null, OutlinePen(accent, accentThickness));
                }
                else
                {
                    context.DrawRectangle(null, OutlinePen(textBrush, outerThickness), outline);
                    context.DrawRectangle(null, OutlinePen(accent, accentThickness), outline);
                }
            }
            if (p.Key == _representative && minimum > 12)
            {
                if (filledPolygon is not null)
                {
                    DrawPolygon(context, InsetPolygon(filledPolygon, 3), null, new Pen(textBrush, 3.8));
                    DrawPolygon(context, InsetPolygon(filledPolygon, 3), null, new Pen(CManualInspectionDrawing.Color("#D18B00"), 2));
                }
                else { context.DrawRectangle(null, new Pen(textBrush, 3.8), Inset(tile, 3)); context.DrawRectangle(null, new Pen(CManualInspectionDrawing.Color("#D18B00"), 2), Inset(tile, 3)); }
            }
            var showValues = ShowTileValues || (ShowMeasuredTileValues && p.HasMeasurementHistory);
            if (showValues && r.Width > 18 && r.Height > 15 && (polygon is null || minimum > 15))
            {
                DrawTileValues(context, p, tile, textBrush, false);
            }
            else if (ShowTileValues && r.Width > 28 && r.Height > 18 && (polygon is null || minimum > 18))
            {
                // Point identity stays readable; provenance is plain Korean in the tooltip rather
                // than unexplained square/diamond/circle glyphs repeated in every matrix slot.
                var state = _colorMode == "applied"
                    ? p.IsMeasurementOffsetInitialized ? "초기화" : p.HasAppliedOffset ? "" : "값 없음"
                    : p.Key == _representative ? "대표" : p.IsMasked ? "제외" : p.WorkingJudge == "NG" ? "NG"
                    : p.WorkingJudge == "ERROR" ? "오류" : p.IsMeasurementOffsetInitialized ? "초기화" : "";
                var label = "S" + p.ShotNo + (r.Width > 115 ? $" / B{p.BeamNo}" : "")
                    + (r.Width > 75 && state.Length > 0 ? " · " + state : "");
                var textWidth = Math.Max(1, polygon is null ? tile.Width - 10 : Math.Min(tile.Width - 10, minimum * .7));
                var textX = polygon is null ? tile.Left + 5 : polygon.Average(point => point.X) - textWidth / 2;
                CManualInspectionDrawing.Text(context, this, label, new Point(textX, tile.Top + Math.Max(2, tile.Height / 2 - 7)),
                    Math.Clamp(tile.Height / 3.3, 9, 12), textBrush, false, textWidth, singleLine: true);
            }
            else if (ShowTileValues && minimum > 12 && r.Width > 18 && p.WorkingJudge == "NG")
                CManualInspectionDrawing.Text(context, this, "NG", new Point(tile.Left + 2, tile.Top + 1), 9, textBrush, true);
            if (filledPolygon is not null) context.Pop();
            AddHit(p, r, viewport, polygon);
        }
        if (_showCellOverview)
        {
            BuildCellLabels(viewport);
            foreach (var label in _cellLabels)
            {
                // Captions belong to their Cell and scale with it. Transparent text avoids
                // fixed opaque boxes hiding neighbouring measurement positions at small zoom.
                if (label.CellPolygon is { } polygon) context.PushClip(PolygonGeometry(polygon));
                var pad = label.FontSize * .16;
                var origin = new Point(label.Bounds.Left + pad, label.Bounds.Top);
                CManualInspectionDrawing.Text(context, this, label.Text, origin + new Vector(label.FontSize * .04, label.FontSize * .04),
                    label.FontSize, CManualInspectionDrawing.Resource(this, "PanelBackgroundBrush", Background ?? Brushes.Transparent),
                    true, label.Bounds.Width - pad * 2, singleLine: true);
                CManualInspectionDrawing.Text(context, this, label.Text, origin, label.FontSize,
                    label.Enabled ? Foreground : CManualInspectionDrawing.Resource(this, "TextSecondaryBrush", Foreground ?? Brushes.Gray),
                    true, label.Bounds.Width - pad * 2, singleLine: true);
                if (label.CellPolygon is not null) context.Pop();
            }
        }
        if (!_allCellsButton.IsEmpty)
        {
            context.DrawRoundedRectangle(CManualInspectionDrawing.Resource(this, "PanelBackgroundBrush", Background ?? Brushes.Transparent), new Pen(accent, .8), _allCellsButton, 3, 3);
            CManualInspectionDrawing.Text(context, this, "전체 Cell", new Point(_allCellsButton.Left + 9, _allCellsButton.Top + 1), 10, Foreground, true, 67, singleLine: true);
        }
        if (_slots.Count == 0 && !_showCellOverview)
            CManualInspectionDrawing.Text(context, this, "표시할 위치가 없습니다. 현재 Recipe를 불러오거나 필터를 바꾸세요.", new Point(18, 30), 13, Foreground);
        DrawMeasurementBlink(context, viewport);
        RedrawSelectionOverlay();
        context.DrawDrawing(_selectionOverlay);
        RedrawPointerOverlay();
        context.DrawDrawing(_pointerOverlay);
        context.Pop();
        if (IsKeyboardFocusWithin)
            context.DrawRectangle(null, new Pen(CManualInspectionDrawing.Resource(this, "AccentBrush", Brushes.SteelBlue), 2),
                new Rect(1, 1, Math.Max(1, ActualWidth - 2), Math.Max(1, ActualHeight - 2)));
    }

    private void RedrawPointerOverlay()
    {
        // @성능 [검사맵] 포인터 - Hover와 드래그 표시만 바뀔 때 타일과 Hit 인덱스를 재생성하지 않는다.
        using var context = _pointerOverlay.Open();
        var accent = CManualInspectionDrawing.Resource(this, "AccentBrush", Brushes.SteelBlue);
        if (_hoverKey is { } key && _hitByKey.TryGetValue(key, out var index))
            DrawHitOutline(context, index, accent, _selected.Contains(key) || _inspectionTargets.Contains(key), false);
        if (_gesture && !_panning && _moved)
            context.DrawRectangle(CManualInspectionDrawing.Color("#223F83B5"), new Pen(accent, 1), new Rect(_start, _last));
    }

    private void RedrawSelectionOverlay()
    {
        using var context = _selectionOverlay.Open();
        var accent = CManualInspectionDrawing.Resource(this, "AccentBrush", Brushes.SteelBlue);
        foreach (var key in _selected)
            if (_hitByKey.TryGetValue(key, out var index))
                DrawHitOutline(context, index, accent, true, false);
        if (_focusKey is { } focus && _hitByKey.TryGetValue(focus, out var focusIndex))
            DrawHitOutline(context, focusIndex, accent, true, true);
    }

    private void DrawHitOutline(DrawingContext context, int index, Brush accent, bool strong, bool focus)
    {
        var hit = _hits[index];
        var bounds = hit.Bounds;
        var polygon = _hitPolygons[index];
        var size = polygon is null ? Math.Min(bounds.Width, bounds.Height) :
            Math.Min((polygon[1] - polygon[0]).Length, (polygon[3] - polygon[0]).Length);
        if (focus && size <= 12) return;
        var gap = Math.Min(1.5, size * .04);
        var (inset, outer, inner) = SelectionOutlineMetrics(size, strong);
        var brush = TileTextBrush(CManualInspectionDrawing.PointBrush(this, hit.Point, _colorMode, _snapshot));
        if (focus) inset = 4.5;
        var pen = focus ? new Pen(brush, 1.2) { DashStyle = DashStyles.Dot } : new Pen(brush, outer);
        var accentPen = focus ? null : new Pen(accent, inner);
        if (polygon is not null)
        {
            var outline = InsetPolygon(InsetPolygon(polygon, gap / 2), inset);
            DrawPolygon(context, outline, null, pen);
            if (accentPen is not null) DrawPolygon(context, outline, null, accentPen);
        }
        else
        {
            var outline = Inset(Inset(bounds, gap / 2), inset);
            context.DrawRectangle(null, pen, outline);
            if (accentPen is not null) context.DrawRectangle(null, accentPen, outline);
        }
    }

    private string CompactFrameTitle(string title) => title
        .Replace("CELL ", "C", StringComparison.Ordinal)
        .Replace("  ·  ", "-", StringComparison.Ordinal);

    private void DrawTileValues(DrawingContext context, CManualInspectionUiPoint point, Rect tile, Brush brush, bool emphasized)
    {
        var shot = point.ShotNo > 0 ? MatrixShotName(point) : "";
        double? x;
        double? y;
        if (IsOffsetMode)
        {
            var hasValue = point.HasAppliedOffset || point.IsMeasurementOffsetInitialized;
            x = hasValue ? point.BaseXUm : null;
            y = hasValue ? point.BaseYUm : null;
        }
        else
        {
            x = point.MeasurementXUm;
            y = point.MeasurementYUm;
        }

        var xText = "X " + DisplayNumber(x, true);
        var yText = "Y " + DisplayNumber(y, true);
        // Measure the three-line block against both dimensions without a second text layout per tile.
        var textLength = Math.Max(shot.Length, Math.Max(xText.Length, yText.Length));
        var font = TileValueFontSize(tile.Size, textLength);
        var lineHeight = font * 1.10;
        var top = tile.Top + Math.Max(1, (tile.Height - lineHeight * 3) / 2);
        var left = tile.Left + Math.Max(1.5, font * .25);
        var width = Math.Max(1, tile.Width - Math.Max(3, font * .5));
        CManualInspectionDrawing.Text(context, this, shot, new Point(left, top), font, brush, true, width, singleLine: true);
        CManualInspectionDrawing.Text(context, this, xText,
            new Point(left, top + lineHeight), font, brush, emphasized, width, singleLine: true);
        CManualInspectionDrawing.Text(context, this, yText,
            new Point(left, top + lineHeight * 2), font, brush, emphasized, width, singleLine: true);
    }

    internal static double TileValueFontSize(Size tile, int textLength) =>
        Math.Clamp(Math.Min((tile.Height - 2) / 3.6, (tile.Width - 3) / (Math.Max(9, textLength) * .55)), 5.5, 13);

    private bool IsOffsetMode => _colorMode is "applied" or "offsetplain";

    private string DisplayNumber(double? value, bool sign = false)
    {
        if (!CManualInspectionUiPoint.Finite(value)) return "—";
        var displayed = _displayValuesInMm ? value!.Value / 1000.0 : value!.Value;
        var format = _displayValuesInMm
            ? sign ? "+0.0000;-0.0000;0.0000" : "0.0000"
            : sign ? "+0.000;-0.000;0.000" : "0.000";
        return displayed.ToString(format, CultureInfo.InvariantCulture);
    }

    private string DisplayPair(double? x, double? y) => $"{DisplayNumber(x, true)} / {DisplayNumber(y, true)}";
    private string DisplayUnit => _displayValuesInMm ? "mm" : "µm";

    internal static string MatrixShotName(CManualInspectionUiPoint point)
    {
        var column = Math.Max(0, point.Column) + 1;
        var row = Math.Max(0, point.Row) + 1;
        var letters = "";
        while (column > 0)
        {
            column--;
            letters = (char)('A' + column % 26) + letters;
            column /= 26;
        }
        return letters + row.ToString(CultureInfo.InvariantCulture);
    }

    private string PointDisplayIdentity(CManualInspectionUiPoint point)
    {
        var shot = point.ShotNo > 0 ? MatrixShotName(point) : "-";
        return $"CELL {point.CellNo:00} / H{point.HeadNo:00} / {shot} / B{point.BeamNo}";
    }

    private void BuildCellLabels(Rect viewport)
    {
        var key = FormattableString.Invariant($"{_layoutSignature}|{_zoom:R}|{_pan.X:R}|{_pan.Y:R}|{ActualWidth:R}|{ActualHeight:R}");
        if (_cellLabelLayoutKey == key) return;
        _cellLabelLayoutKey = key;
        _cellLabels.Clear();
        if (ActualWidth < 45 || ActualHeight < 48) return;
        foreach (var group in _cellHeaders.Select((header, index) => (Header: header, Frame: _frames[index])).GroupBy(item => item.Header.CellNo))
        {
            var displayed = group.Select(item => Screen(item.Frame.Bounds)).Where(rect => rect.IntersectsWith(viewport)).ToArray();
            if (displayed.Length == 0) continue;
            var frame = displayed.Aggregate(Rect.Union);
            var enabled = _snapshot.CellLayouts.FirstOrDefault(cell => cell.CellNo == group.Key)?.Enabled != false;
            var text = $"CELL {group.Key}" + (enabled ? "" : " · 미사용");
            var index = _cellHeaders.FindIndex(header => header.CellNo == group.Key);
            var polygon = _hasRecipeLayout ? _overviewFrames[index].Select(Screen).ToArray() : null;
            var edgeWidth = polygon is null ? frame.Width : (polygon[1] - polygon[0]).Length;
            var edgeHeight = polygon is null ? frame.Height : (polygon[3] - polygon[0]).Length;
            var center = polygon is null ? new Point(frame.Left + frame.Width / 2, frame.Top + frame.Height * .16)
                : polygon[0] + (polygon[1] - polygon[0]) * .5 + (polygon[3] - polygon[0]) * .16;
            // No minimum badge dimensions: a small Cell must also have a small caption. Only
            // the upper font cap prevents very large zoom from producing a huge caption.
            var font = Math.Max(.05, Math.Min(22, Math.Min(14 * _zoom,
                Math.Min(edgeWidth * .82 / Math.Max(1, text.Length * .7), edgeHeight * .18))));
            Rect At(double size) => new(center.X - size * (text.Length * .7 + .32) / 2,
                center.Y - size * .72, size * (text.Length * .7 + .32), size * 1.44);
            var bounds = At(font);
            if (!viewport.Contains(bounds))
            {
                var visibleShape = ClipToViewport(polygon ?? [frame.TopLeft, frame.TopRight, frame.BottomRight, frame.BottomLeft], viewport);
                if (visibleShape.Count < 3) continue;
                center = new(visibleShape.Average(at => at.X), visibleShape.Average(at => at.Y));
                bounds = At(font);
            }
            bool InsideCell(Rect rect) => viewport.Contains(rect) && (polygon is null ? frame.Contains(rect)
                : new[] { rect.TopLeft, rect.TopRight, rect.BottomRight, rect.BottomLeft }.All(at => ContainsPolygon(polygon, at)));
            for (var attempt = 0; attempt < 24 && !InsideCell(bounds); attempt++)
            {
                font *= .8; bounds = At(font);
            }
            _cellLabels.Add(new(group.Key, bounds, text, enabled, font, polygon));
        }
    }

    private static IReadOnlyList<Point> ClipToViewport(IReadOnlyList<Point> polygon, Rect viewport)
    {
        static List<Point> Clip(IReadOnlyList<Point> input, Func<Point, bool> inside, Func<Point, Point, Point> crossing)
        {
            var output = new List<Point>();
            if (input.Count == 0) return output;
            var previous = input[^1];
            foreach (var current in input)
            {
                if (inside(current))
                { if (!inside(previous)) output.Add(crossing(previous, current)); output.Add(current); }
                else if (inside(previous)) output.Add(crossing(previous, current));
                previous = current;
            }
            return output;
        }
        Point AtX(Point a, Point b, double x) => new(x, a.Y + (b.Y - a.Y) * (x - a.X) / (b.X - a.X));
        Point AtY(Point a, Point b, double y) => new(a.X + (b.X - a.X) * (y - a.Y) / (b.Y - a.Y), y);
        var clipped = Clip(polygon, p => p.X >= viewport.Left, (a, b) => AtX(a, b, viewport.Left));
        clipped = Clip(clipped, p => p.X <= viewport.Right, (a, b) => AtX(a, b, viewport.Right));
        clipped = Clip(clipped, p => p.Y >= viewport.Top, (a, b) => AtY(a, b, viewport.Top));
        return Clip(clipped, p => p.Y <= viewport.Bottom, (a, b) => AtY(a, b, viewport.Bottom));
    }

    private void UpdateMeasurementBlink()
    {
        IReadOnlyList<string> keys = _snapshot.ActiveMeasurementPointKeys.Count > 0 ? _snapshot.ActiveMeasurementPointKeys
            : _snapshot.ActiveMeasurementPointKey is { } active ? [active] : [];
        var disabledCells = _snapshot.CellLayouts.Where(cell => !cell.Enabled).Select(cell => cell.CellNo).ToHashSet();
        var next = _snapshot.IsBusy && _snapshot.IsMeasurementInProgress
            ? keys.Where(key => _visibleKeys.Contains(key) && _pointByKey.TryGetValue(key, out var point)
                    && !point.IsMasked && !disabledCells.Contains(point.CellNo))
                .ToHashSet(StringComparer.Ordinal) : new HashSet<string>(StringComparer.Ordinal);
        var changed = !_measurementBlinkKeys.SetEquals(next);
        _measurementBlinkKeys = next;
        if (!IsLoaded || !IsVisible || next.Count == 0)
        {
            _measurementBlinkTimer.Stop();
            _measurementBlinkVisible = false;
        }
        else
        {
            if (changed || !_measurementBlinkTimer.IsEnabled) _measurementBlinkVisible = true;
            _measurementBlinkTimer.Start();
        }
    }

    private void AdvanceMeasurementBlink()
    {
        if (!IsLoaded || !IsVisible || !_snapshot.IsBusy || !_snapshot.IsMeasurementInProgress || _measurementBlinkKeys.Count == 0)
        { UpdateMeasurementBlink(); return; }
        _measurementBlinkVisible = !_measurementBlinkVisible;
        InvalidateVisual();
    }

    /// <summary>Reveal an explicitly verified point. This method neither finds a nearest target nor dispatches an equipment command.</summary>
    public bool LocatePoint(string key)
    {
        if (!_visibleKeys.Contains(key) || !_pointByKey.ContainsKey(key) || _snapshot.CurrentPositionPointKey!=key) return false;
        RevealPoint(key); Focus();
        _locatedPointKey=key; _locationBlinkVisible=true; _locationBlinkTicks=8;
        if (IsLoaded && IsVisible) _locationBlinkTimer.Start();
        InvalidateVisual(); return true;
    }

    private void ClearLocationBlink()
    {
        _locationBlinkTimer.Stop(); _locatedPointKey=null; _locationBlinkVisible=false; _locationBlinkTicks=0;
        InvalidateVisual();
    }

    private void AdvanceLocationBlink()
    {
        if (!IsLoaded || !IsVisible || _locatedPointKey is null || --_locationBlinkTicks<=0)
        { ClearLocationBlink(); return; }
        _locationBlinkVisible=!_locationBlinkVisible; InvalidateVisual();
    }

    private void DrawMeasurementBlink(DrawingContext context, Rect viewport)
    {
        if (!_measurementBlinkVisible && !_locationBlinkVisible) return;
        foreach (var slot in _slots)
        {
            var measuring=_measurementBlinkVisible && _measurementBlinkKeys.Contains(slot.Point.Key);
            if (!measuring && !(_locationBlinkVisible && slot.Point.Key==_locatedPointKey)) continue;
            var bounds = Screen(slot.Bounds);
            if (!bounds.IntersectsWith(viewport)) continue;
            var polygon = _overviewPolygons.TryGetValue(slot.Point.Key, out var shape) ? shape.Select(Screen).ToArray() : null;
            // This marker is display-only: retain the original NG/Level/Init fill and selection.
            var extent = polygon is null ? Math.Min(bounds.Width, bounds.Height)
                : Math.Min((polygon[1] - polygon[0]).Length, (polygon[3] - polygon[0]).Length);
            var dark = new Pen(Brushes.Black, Math.Min(4, extent * .12));
            var bright = new Pen(CManualInspectionDrawing.Color(measuring?"#FFFFD54F":"#FF27C9D5"), Math.Min(2, extent * .06));
            if (polygon is not null)
            { DrawPolygon(context, polygon, null, dark); DrawPolygon(context, polygon, null, bright); }
            else
            { context.DrawRectangle(null, dark, bounds); context.DrawRectangle(null, bright, bounds); }
            var centre = new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
            var length = Math.Min(12, extent * .15);
            context.DrawLine(bright, centre - new Vector(length, 0), centre + new Vector(length, 0));
            context.DrawLine(bright, centre - new Vector(0, length), centre + new Vector(0, length));
        }
    }

    private Point Screen(Point point) => new(point.X * _zoom + _pan.X, point.Y * _zoom + _pan.Y);
    private Rect Screen(Rect rect) => new(Screen(rect.TopLeft), new Size(rect.Width * _zoom, rect.Height * _zoom));
    private static Rect Inset(Rect rect, double value)
    {
        var inset = Math.Min(value, Math.Max(0, Math.Min(rect.Width, rect.Height) / 2 - .1));
        return new Rect(rect.Left + inset, rect.Top + inset, Math.Max(.1, rect.Width - inset * 2), Math.Max(.1, rect.Height - inset * 2));
    }

    private (double Inset, double OuterThickness, double AccentThickness) SelectionOutlineMetrics(
        double minimum, bool strongOutline)
    {
        var inset = Math.Min(1.4, Math.Max(.05, minimum * .18));
        var outer = strongOutline
            ? Math.Min(3.8, Math.Max(.7, minimum * .62))
            : Math.Min(2.2, Math.Max(.6, minimum * .42));
        var accent = strongOutline
            ? Math.Min(1.8, Math.Max(.55, minimum * .3))
            : Math.Min(1, Math.Max(.45, minimum * .22));
        return (inset, outer, accent);
    }
    private static Point[] InsetPolygon(Point[] polygon, double inset)
    {
        var a = polygon[0]; var u = polygon[1] - a; var v = polygon[3] - a;
        var du = Math.Min(.49, Math.Max(0, inset / Math.Max(.000001, u.Length)));
        var dv = Math.Min(.49, Math.Max(0, inset / Math.Max(.000001, v.Length)));
        return [a + u * du + v * dv, a + u * (1 - du) + v * dv,
            a + u * (1 - du) + v * (1 - dv), a + u * du + v * (1 - dv)];
    }
    private static StreamGeometry PolygonGeometry(Point[] polygon)
    {
        var geometry = new StreamGeometry();
        using (var drawing = geometry.Open())
        { drawing.BeginFigure(polygon[0], true, true); for (var i = 1; i < polygon.Length; i++) drawing.LineTo(polygon[i], true, false); }
        geometry.Freeze(); return geometry;
    }
    private static void DrawPolygon(DrawingContext context, Point[] polygon, Brush? fill, Pen? outline)
    {
        if (AxisAligned(polygon))
            context.DrawRectangle(fill, outline, Bounds(polygon));
        else context.DrawGeometry(fill, outline, PolygonGeometry(polygon));
    }
    private static bool AxisAligned(Point[] polygon) => Math.Abs(polygon[0].Y - polygon[1].Y) < .000001 && Math.Abs(polygon[0].X - polygon[3].X) < .000001
        || Math.Abs(polygon[0].X - polygon[1].X) < .000001 && Math.Abs(polygon[0].Y - polygon[3].Y) < .000001;
    private static bool ContainsPolygon(Point[] polygon, Point at)
    {
        var positive = false; var negative = false;
        for (var i = 0; i < polygon.Length; i++)
        {
            var a = polygon[i]; var b = polygon[(i + 1) % polygon.Length];
            var cross = (b.X - a.X) * (at.Y - a.Y) - (b.Y - a.Y) * (at.X - a.X);
            positive |= cross > .000001; negative |= cross < -.000001;
        }
        return !(positive && negative);
    }
    private static Brush TileTextBrush(Brush fill)
    {
        if (fill is not SolidColorBrush solid) return Brushes.Black;
        static double Linear(byte channel) { var value = channel / 255d; return value <= .04045 ? value / 12.92 : Math.Pow((value + .055) / 1.055, 2.4); }
        var luminance = .2126 * Linear(solid.Color.R) + .7152 * Linear(solid.Color.G) + .0722 * Linear(solid.Color.B);
        return (luminance + .05) / .05 >= 1.05 / (luminance + .05) ? Brushes.Black : Brushes.White;
    }
    private void AddHit(CManualInspectionUiPoint point, Rect rect, Rect viewport, Point[]? polygon = null)
    {
        var index = _hits.Count; _hits.Add((point, rect));
        _hitByKey[point.Key] = index;
        _hitPolygons.Add(polygon);
        var clipped = Rect.Intersect(rect, viewport);
        if (clipped.IsEmpty) return;
        for (var y = (int)(clipped.Top / 32); y <= (int)(clipped.Bottom / 32); y++)
            for (var x = (int)(clipped.Left / 32); x <= (int)(clipped.Right / 32); x++)
            {
                if (!_hitBuckets.TryGetValue((x, y), out var bucket)) _hitBuckets[(x, y)] = bucket = [];
                bucket.Add(index);
            }
    }
    private CManualInspectionUiPoint? Hit(Point point)
    {
        if (!double.IsFinite(point.X) || !double.IsFinite(point.Y) || point.X < 0 || point.Y < 0 || point.X > ActualWidth || point.Y > ActualHeight) return null;
        if (HitAllCells(point)) return null;
        if (!_hitBuckets.TryGetValue(((int)(point.X / 32), (int)(point.Y / 32)), out var bucket)) return null;
        for (var i = bucket.Count - 1; i >= 0; i--)
        {
            var index = bucket[i];
            if (_hits[index].Bounds.Contains(point) && (_hitPolygons[index] is not { } polygon || ContainsPolygon(polygon, point))) return _hits[index].Point;
        }
        return null;
    }

    private int? HitCell(Point at)
    {
        if (_showCellOverview)
            for (var i = _cellLabels.Count - 1; i >= 0; i--)
                if (_cellLabels[i].Bounds.Contains(at)
                    && (_cellLabels[i].CellPolygon is not { } polygon || ContainsPolygon(polygon, at))) return _cellLabels[i].CellNo;
        for (var i = _cellHeaders.Count - 1; i >= 0; i--) if (Screen(_cellHeaders[i].Header).Contains(at)) return _cellHeaders[i].CellNo;
        return null;
    }
    private int? HitOverviewCell(Point at)
    {
        if((!_showCellOverview && !NavigateCellHeadersOnClick) || !double.IsFinite(at.X) || !double.IsFinite(at.Y)
            || at.X<0 || at.Y<0 || at.X>ActualWidth || at.Y>ActualHeight) return null;
        BuildLayout();
        // The labelled Cell header remains a button even for a rotated Cell whose axis-aligned
        // label may extend beyond the polygon. Everywhere else must hit the actual Cell shape.
        if(HitCell(at) is int headerCell) return headerCell;
        // Sample ALL view opens a CELL only from its title; its body remains a SHOT selection surface.
        if (!_showCellOverview) return null;
        var modelAt=new Point((at.X-_pan.X)/_zoom,(at.Y-_pan.Y)/_zoom);
        for(var i=_frames.Count-1;i>=0;i--)
        {
            var inside=_showCellOverview && _hasRecipeLayout
                ?ContainsPolygon(_overviewFrames[i],modelAt)
                :_frames[i].Bounds.Contains(modelAt);
            if(inside) return _cellHeaders[i].CellNo;
        }
        return null;
    }
    private bool HitAllCells(Point at) => ShowAllCellsButton
        && ((!_allCellsButton.IsEmpty && _allCellsButton.Contains(at))
            || _cellHeaders.Any(header => !header.AllCells.IsEmpty && Screen(header.AllCells).Contains(at)));
    private bool ActivateCellHeader(Point at, bool control)
    {
        if (HitAllCells(at))
        { CancelGesture(false); AllCellsRequested?.Invoke(this, EventArgs.Empty); return true; }
        var cell = HitCell(at); if (cell is null) return false;
        CancelGesture(false);
        if (_showCellOverview || !control) CellRequested?.Invoke(this, cell.Value);
        else
        {
            var enabled = _snapshot.CellLayouts.FirstOrDefault(layout => layout.CellNo == cell.Value)?.Enabled != false;
            var points = _snapshot.Points.Where(point => point.CellNo == cell.Value && !point.IsMasked && enabled).ToArray();
            if (points.Length > 0) SelectionRequested?.Invoke(this, new(points.Select(point => point.Key).ToArray(), points[0].Key,
                additive: true, toggle: points.All(point => _selected.Contains(point.Key))));
            else MessageRequested?.Invoke($"셀 {cell.Value}에는 선택할 측정 대상이 없습니다.");
        }
        return true;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (IsReadOnly) { e.Handled = true; return; }
        Focus(); _tip.IsOpen = false;
        BeginPointerGesture(e.GetPosition(this),Keyboard.Modifiers,e.ClickCount);
        if(_gesture) CaptureMouse();
        e.Handled=true;
    }

    private void BeginPointerGesture(Point at,ModifierKeys modifiers,int clickCount)
    {
        if(!double.IsFinite(at.X) || !double.IsFinite(at.Y)) return;
        if(_gesture) CancelGesture(true);
        var navigateCells = _showCellOverview || (NavigateCellHeadersOnClick && HitCell(at) is not null);
        var followedOverviewClick = clickCount >= 2 && _previousPressWasOverview;
        _previousPressWasOverview = navigateCells;
        if (clickCount == 2 && !followedOverviewClick && !navigateCells && !IsPanTool && modifiers == ModifierKeys.None
            && Hit(at) is { IsMasked: false } inputPoint)
        {
            InvalidateClickSelection();
            if (!_snapshot.IsBusy && !_snapshot.IsOffsetEditPending)
            {
                SelectionRequested?.Invoke(this, new([inputPoint.Key], inputPoint.Key));
                ValueInputRequested?.Invoke(this, new(EN_MANUAL_INSPECTION_UI_ACTION.ForceMeasurement, [inputPoint.Key], _snapshot.Version));
            }
            return;
        }
        if(TryResetOnDoubleClick(clickCount)) return;
        var pan=IsPanTool || modifiers.HasFlag(ModifierKeys.Alt);
        // Defer overview navigation until release. A header/body press can become a rectangle
        // selection, and Ctrl changes drag additivity rather than the meaning of a Cell click.
        if(!pan && !navigateCells && ActivateCellHeader(at,modifiers.HasFlag(ModifierKeys.Control))) return;
        RememberSelectionBeforeClick();
        _gesture = true; _moved = false;
        _panning = pan;
        if (_panning) InvalidateClickSelection();
        _additive = modifiers.HasFlag(ModifierKeys.Control);
        _overviewClickCell=!pan?HitOverviewCell(at):null;
        _start = _last = at; _startPan = _pan;
        Cursor = _panning ? Cursors.ScrollAll : Cursors.Cross;
    }

    private bool TryResetOnDoubleClick(int clickCount)
    {
        if (clickCount < 2) return false;
        var before = _canRestoreClickSelection && _selectionBeforeClick is { } captured
            && captured.Version == _snapshot.Version && captured.Scope == _layoutSignature ? captured : null;
        InvalidateClickSelection();
        if (before is not null && (!_selected.SetEquals(before.Keys) || _focusKey != before.FocusKey))
            SelectionRequested?.Invoke(this, new(before.Keys, before.FocusKey, clearFocus: before.FocusKey is null));
        ResetView(); return true;
    }

    private void RememberSelectionBeforeClick()
    {
        _selectionBeforeClick = new(_selected.ToArray(), _focusKey, _snapshot.Version, _layoutSignature);
        _canRestoreClickSelection = false;
    }

    private void CompleteClickSelectionTracking(bool panning, bool moved)
    {
        if (panning || moved) { InvalidateClickSelection(); return; }
        _canRestoreClickSelection = _selectionBeforeClick is not null;
    }

    private void InvalidateClickSelection() { _selectionBeforeClick = null; _canRestoreClickSelection = false; }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var at = e.GetPosition(this);
        if (_gesture)
        {
            UpdatePointerGesture(at);e.Handled = true; return;
        }
        var overviewCell=HitOverviewCell(at);
        var cell = overviewCell ?? HitCell(at);
        var allCells = HitAllCells(at);
        if (cell.HasValue || allCells)
        {
            var hadHover = _hoverKey is not null;
            _hoverKey = null; Cursor = IsReadOnly ? Cursors.Arrow : IsPanTool || Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)?Cursors.ScrollAll:Cursors.Hand;
            var disabled = _snapshot.CellLayouts.FirstOrDefault(layout => layout.CellNo == cell)?.Enabled == false;
            var tip = IsReadOnly
                ? $"셀 {cell}" + (disabled ? " · 미사용 셀" : UseCompactShotToolTips ? "" : " · 현재 Review Offset")
                : allCells ? "전체 셀의 레시피 배치 보기" : $"셀 {cell}" + (disabled ? " · 미사용 셀 · 활성 측정점 없음" : _showCellOverview || NavigateCellHeadersOnClick ? " 열기 · 드래그: 측정점 선택 · Ctrl+드래그: 추가 선택" : " 열기 · Ctrl+클릭: 셀 전체 측정점 선택 추가/해제");
            if (!Equals(_tip.Content, tip)) _tip.Content = tip;
            _tip.IsOpen = true;
            if (hadHover) RedrawPointerOverlay();
            return;
        }
        Cursor = IsReadOnly ? Cursors.Arrow : IsPanTool ? Cursors.ScrollAll : Cursors.Cross;
        var point = Hit(at);
        if (_hoverKey == point?.Key && (point is not null || !_tip.IsOpen)) return;
        _hoverKey = point?.Key;
        RedrawPointerOverlay();
        _tip.Content = point is null ? null : BuildShotToolTip(point);
        _tip.IsOpen = point is not null;
    }

    private string BuildShotToolTip(CManualInspectionUiPoint point)
    {
        var identity = PointDisplayIdentity(point);
        if (!UseCompactShotToolTips)
            return IsOffsetMode
                ? $"{identity}\n현재 Review Offset X/Y {DisplayPair(point.BaseXUm, point.BaseYUm)} {DisplayUnit}\n"
                    + (point.IsMeasurementOffsetInitialized ? "초기화 · 값 없음" : point.HasAppliedOffset ? "저장된 현재값" : "저장된 Offset 없음")
                : $"{identity}\n{point.MeasurementStatusText} · 편차 {DisplayPair(point.MeasurementXUm, point.MeasurementYUm)} {DisplayUnit}\n출처: {CManualInspectionDrawing.MeasurementOrigin(point)}"
                    + (point.IsMasked ? "\nMasking · 측정 제외" : point.Key == _representative ? "\n대표값으로 선택됨" : "");

        string Axis(double? value) => CManualInspectionUiPoint.Finite(value)
            ? $"{DisplayNumber(value, true)} {DisplayUnit}" : DisplayNumber(null);
        if (_colorMode == "offsetpreview")
            return $"{identity}\nX: {Axis(point.MeasurementXUm)}\nY: {Axis(point.MeasurementYUm)}";
        if (IsOffsetMode)
        {
            var hasValue = point.HasAppliedOffset || point.IsMeasurementOffsetInitialized;
            return $"{identity}\nX: {Axis(hasValue ? point.BaseXUm : null)}\nY: {Axis(hasValue ? point.BaseYUm : null)}";
        }

        var result = point.IsMasked ? "MASKING"
            : !point.IsMeasurementOffsetInitialized && point.WorkingJudge is ("OK" or "NG" or "ERROR")
                ? point.WorkingJudge : "미측정";
        return $"{identity}\nX: {Axis(point.MeasurementXUm)}\nY: {Axis(point.MeasurementYUm)}\nRESULT: {result}";
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if(CompletePointerGesture(e.GetPosition(this))) e.Handled=true;
    }

    private void UpdatePointerGesture(Point at)
    {
        if(!_gesture || !double.IsFinite(at.X) || !double.IsFinite(at.Y)) return;
        _last=at;_moved|=(at-_start).Length>4;
        if(_moved) InvalidateClickSelection();
        if (_panning) { _pan = _startPan + at - _start; InvalidateVisual(); }
        else if (_moved) RedrawPointerOverlay();
    }

    private bool CompletePointerGesture(Point end)
    {
        if (!_gesture) return false;
        if(!double.IsFinite(end.X) || !double.IsFinite(end.Y)) { CancelGesture(true);return true; }
        UpdatePointerGesture(end); // A fast drag may release before WPF delivers the next move event.
        var panning = _panning; var moved = _moved; var additive = _additive;
        var overviewCell=_overviewClickCell;_overviewClickCell=null;_gesture = false;
        ReleaseMouseCapture(); Cursor = IsPanTool ? Cursors.ScrollAll : Cursors.Cross;
        CompleteClickSelectionTracking(panning, moved);
        if (!panning)
        {
            if (moved)
            {
                SelectRectangle(new Rect(_start, end), additive);
            }
            else if(overviewCell is int cell)
            {
                if(HitOverviewCell(end)==cell) CellRequested?.Invoke(this,cell);
            }
            else if(!_showCellOverview)
            {
                var point = Hit(end);
                if (point?.IsMasked == true)
                {
                    SelectionRequested?.Invoke(this, new([], point.Key, true));
                    MessageRequested?.Invoke("Masking 위치는 대표점으로 지정할 수 있으며 이동·측정 대상에서는 제외됩니다.");
                }
                else if (point is not null) SelectionRequested?.Invoke(this, new([point.Key], point.Key, additive, additive));
                else if (!additive) SelectionRequested?.Invoke(this, new([], null));
            }
        }
        RedrawPointerOverlay();return true;
    }

    public void SelectRectangle(Rect rectangle, bool additive)
    {
        var points = _hits.Where(x => !x.Point.IsMasked && rectangle.Contains(
            new Point(x.Bounds.Left + x.Bounds.Width / 2, x.Bounds.Top + x.Bounds.Height / 2))).Select(x => x.Point).ToArray();
        SelectionRequested?.Invoke(this, new(points.Select(x => x.Key).ToArray(), points.LastOrDefault()?.Key, additive));
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_gesture) CancelGesture(true);
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (!_gesture) { _tip.IsOpen = false; _hoverKey = null; RedrawPointerOverlay(); }
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (IsReadOnly) { base.OnMouseWheel(e); return; }
        if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) { base.OnMouseWheel(e); return; }
        ZoomAt(Math.Exp(Math.Sign(e.Delta) * 0.14), e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);
        // WPF may reopen the previous ContextMenu on button-up even when the new target rejects a menu.
        if (ContextMenu is { } previousMenu) previousMenu.IsOpen = false;
        ContextMenu = null;
        if (IsReadOnly) { e.Handled = true; return; }
        CancelGesture(false);
        var point = Hit(e.GetPosition(this));
        if (point is null) return;
        Focus();
        if (point.IsMasked)
        {
            SelectionRequested?.Invoke(this, new([], point.Key, true));
            MessageRequested?.Invoke("Masking 위치는 대표점으로 지정할 수 있으며 이동·측정·보정 대상에서는 제외됩니다.");
        }
        else
        {
            if (!_selected.Contains(point.Key)) SelectionRequested?.Invoke(this, new([point.Key], point.Key));
            else SelectionRequested?.Invoke(this, new([], point.Key, true));
            ShowOperationMenu();
        }
        e.Handled = true;
    }

    public void ShowOperationMenu()
    {
        if (IsReadOnly || ContextMenu?.IsOpen == true) return;
        ContextMenu = null;
        CancelGesture(false); _tip.IsOpen = false;
        if (_selected.Count == 0 && _focusKey is not null)
            SelectionRequested?.Invoke(this, new([_focusKey], _focusKey));
        var keys = _snapshot.Points.Where(p => _selected.Contains(p.Key) && !p.IsMasked).Select(p => p.Key).ToArray();
        if (keys.Length == 0) { MessageRequested?.Invoke("먼저 작업할 위치를 선택하세요."); return; }
        if (OperationMenuFactory is { } createMenu)
        {
            if (createMenu(keys, _focusKey) is { } custom)
            {
                ContextMenu = custom;
                custom.IsOpen = true;
            }
            return;
        }
        var version = _snapshot.Version;
        var menu = CManualInspectionDrawing.CreateContextMenu(this);
        var hidden = keys.Count(key => !_visibleKeys.Contains(key));
        menu.Items.Add(new MenuItem { Header = $"선택 {keys.Length}점" + (hidden > 0 ? $" · 현재 화면 숨김 {hidden}점 포함" : "")
            + $"\n{_focusKey ?? keys[0]}", IsEnabled = false });
        menu.ToolTip = "숨김 선택도 대상에 포함됩니다. 이동 동작은 대상 확인 후 실행합니다.";
        menu.Items.Add(new Separator());
        foreach (var (title, action) in new[]
        {
            ("이동만", EN_MANUAL_INSPECTION_UI_ACTION.Move),
            ("이동 후 측정", EN_MANUAL_INSPECTION_UI_ACTION.MoveMeasure)
        })
        {
            var item = new MenuItem { Header = title, IsEnabled = !_snapshot.IsBusy && !_snapshot.IsOffsetEditPending,
                ToolTip = _snapshot.IsOffsetEditPending ? "통합 보정값을 모델에 저장하거나 편집을 취소한 뒤 이동·측정하세요." : title };
            ToolTipService.SetShowOnDisabled(item, true);
            item.SetResourceReference(ForegroundProperty, "TextPrimaryBrush");
            item.Click += (_, _) => OperationRequested?.Invoke(this, new(action, keys, version));
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var force = new MenuItem { Header = $"측정 완료 · OK로 변경 · {keys.Length}점",
            IsEnabled = !_snapshot.IsBusy && !_snapshot.IsOffsetEditPending,
            ToolTip = "기존 유효 편차 또는 최종값을 수동 OK로 확정합니다. 원측정은 보존하며, 값이 없으면 편차를 직접 입력하세요. 보정 저장은 별도입니다." };
        force.SetResourceReference(ForegroundProperty, "TextPrimaryBrush");
        ToolTipService.SetShowOnDisabled(force, true);
        force.Click += (_, _) => OperationRequested?.Invoke(this, new(EN_MANUAL_INSPECTION_UI_ACTION.ForceMeasurement, keys, version));
        menu.Items.Add(force);
        var focus = _snapshot.Points.FirstOrDefault(p => p.Key == _focusKey && !p.IsMasked)
            ?? _snapshot.Points.First(p => p.Key == keys[0]);
        var edit = new MenuItem { Header = "편차 직접 입력 · " + focus.Key,
            IsEnabled = !_snapshot.IsBusy && !_snapshot.IsOffsetEditPending,
            ToolTip = "숫자 키패드에서 X/Y 편차(µm)를 입력하고 수동 OK로 기록합니다. 측정점 더블클릭도 같은 동작입니다." };
        edit.SetResourceReference(ForegroundProperty, "TextPrimaryBrush");
        ToolTipService.SetShowOnDisabled(edit, true);
        edit.Click += (_, _) => ValueInputRequested?.Invoke(this, new(EN_MANUAL_INSPECTION_UI_ACTION.ForceMeasurement, [focus.Key], version));
        menu.Items.Add(edit);
        foreach (var (title, action) in new[]
        {
            ("현재 위치 한 점 측정", EN_MANUAL_INSPECTION_UI_ACTION.Measure),
            ("측정 · 출처 상세", EN_MANUAL_INSPECTION_UI_ACTION.ShowPoint)
        })
        {
            var item = new MenuItem { Header = title + " · " + focus.Key,
                IsEnabled = !_snapshot.IsBusy && (action == EN_MANUAL_INSPECTION_UI_ACTION.ShowPoint || !_snapshot.IsOffsetEditPending),
                ToolTip = action == EN_MANUAL_INSPECTION_UI_ACTION.Measure && _snapshot.IsOffsetEditPending
                    ? "통합 보정값을 모델에 저장하거나 편집을 취소한 뒤 측정하세요." : title };
            ToolTipService.SetShowOnDisabled(item, true);
            item.SetResourceReference(ForegroundProperty, "TextPrimaryBrush");
            item.Click += (_, _) => OperationRequested?.Invoke(this, new(action, [focus.Key], version));
            menu.Items.Add(item);
        }
        ContextMenu = menu; menu.IsOpen = true;
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (IsReadOnly) { base.OnPreviewKeyDown(e); return; }
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (HandleMapKey(key, Keyboard.Modifiers, e.IsRepeat))
        { e.Handled = true; return; }
        base.OnPreviewKeyDown(e);
    }

    private bool HandleMapKey(Key key, ModifierKeys modifiers, bool isRepeat)
    {
        // A ContextMenu has its own keyboard focus/navigation. Never replace it or consume its
        // arrow keys while open; Escape closes only this popup, retaining the point selection.
        if (ContextMenu?.IsOpen == true)
            return key == Key.Escape && TryCloseOperationMenu();
        if (modifiers.HasFlag(ModifierKeys.Alt) && key is Key.Left or Key.Right or Key.Up or Key.Down)
        {
            var step = modifiers.HasFlag(ModifierKeys.Shift) ? 100 : 40;
            PanBy(key switch { Key.Left => new Vector(-step, 0), Key.Right => new Vector(step, 0), Key.Up => new Vector(0, -step), _ => new Vector(0, step) });
            return true;
        }
        if (key is Key.Left or Key.Right or Key.Up or Key.Down)
        { SelectDirectionalPoint(key, modifiers.HasFlag(ModifierKeys.Control), modifiers.HasFlag(ModifierKeys.Shift)); return true; }
        if (key == Key.Space || key == Key.Apps || key == Key.F10 && modifiers.HasFlag(ModifierKeys.Shift))
        { if (!isRepeat) ShowOperationMenu(); return true; }
        if (key == Key.Escape && _gesture) { CancelGesture(true); return true; }
        return false;
    }

    private bool TryCloseOperationMenu()
    {
        if (ContextMenu?.IsOpen != true) return false;
        ContextMenu.IsOpen = false;
        Focus();
        return true;
    }

    private void SelectDirectionalPoint(Key direction, bool toEnd, bool extend)
    {
        if (_gesture) CancelGesture(false);
        InvalidateClickSelection(); _tip.IsOpen = false;
        BuildLayout();
        var disabledCells = _snapshot.CellLayouts.Where(cell => !cell.Enabled).Select(cell => cell.CellNo).ToHashSet();
        // Slot geometry is deliberately cached across status refreshes. Consult the latest
        // point object for Masking/eligibility rather than the object retained by that slot.
        var eligible = _slots.Where(slot => _visibleKeys.Contains(slot.Point.Key)
            && _pointByKey.TryGetValue(slot.Point.Key, out var point)
            && !point.IsMasked && !disabledCells.Contains(point.CellNo)).ToArray();
        if (eligible.Length == 0) return;
        static Point Centre(Slot slot) => new(slot.Bounds.Left + slot.Bounds.Width / 2, slot.Bounds.Top + slot.Bounds.Height / 2);
        var current = eligible.FirstOrDefault(slot => slot.Point.Key == _focusKey);
        Slot? next;
        if (current is null)
            next = eligible.OrderBy(slot => Centre(slot).Y).ThenBy(slot => Centre(slot).X)
                .ThenBy(slot => slot.Point.Key, StringComparer.Ordinal).First();
        else
        {
            var origin = Centre(current);
            var candidates = eligible.Where(slot => slot.Point.Key != current.Point.Key).Select(slot =>
            {
                var delta = Centre(slot) - origin;
                var forward = direction switch { Key.Left => -delta.X, Key.Right => delta.X, Key.Up => -delta.Y, _ => delta.Y };
                var cross = Math.Abs(direction is Key.Left or Key.Right ? delta.Y : delta.X);
                return (Slot: slot, Forward: forward, Cross: cross);
            }).Where(candidate => candidate.Forward > 1e-7).ToArray();
            // Ctrl follows this displayed row/column to its last available point. Hidden/Masking
            // positions are skipped consistently with single-step navigation, and no row wraps.
            var halfBand = (direction is Key.Left or Key.Right ? current.Bounds.Height : current.Bounds.Width) / 2;
            var line = candidates.Where(candidate => candidate.Cross < halfBand - 1e-7 || candidate.Cross < 1e-7).ToArray();
            if (toEnd)
                next = line.OrderByDescending(candidate => candidate.Forward).ThenBy(candidate => candidate.Cross)
                    .ThenBy(candidate => candidate.Slot.Point.Key, StringComparer.Ordinal).Select(candidate => candidate.Slot).FirstOrDefault();
            else next = (line.Length > 0 ? line : candidates.Where(candidate => candidate.Cross <= candidate.Forward))
                .OrderBy(candidate => Math.Sqrt(candidate.Forward * candidate.Forward + candidate.Cross * candidate.Cross)
                    * (1 + 2 * candidate.Cross / candidate.Forward))
                .ThenBy(candidate => candidate.Slot.Point.Key, StringComparer.Ordinal).Select(candidate => candidate.Slot).FirstOrDefault();
        }
        next ??= current;
        if (next is null) return;
        var anchor = extend ? eligible.FirstOrDefault(slot => slot.Point.Key == _keyboardAnchorKey) ?? current ?? next : next;
        _keyboardAnchorKey = anchor.Point.Key;
        var range = new Rect(Centre(anchor), Centre(next));
        range.Inflate(1e-7, 1e-7);
        var keys = extend ? eligible.Where(slot => range.Contains(Centre(slot))).Select(slot => slot.Point.Key).ToArray() : [next.Point.Key];
        if (!_selected.SetEquals(keys) || _focusKey != next.Point.Key)
        {
            _publishingKeyboardSelection = true;
            try { SelectionRequested?.Invoke(this, new(keys, next.Point.Key)); }
            finally { _publishingKeyboardSelection = false; }
        }
        RevealPoint(next.Point.Key);
    }

    private void RevealPoint(string key)
    {
        BuildLayout();
        var slot = _slots.FirstOrDefault(item => item.Point.Key == key);
        if (slot is null || ActualWidth <= 0 || ActualHeight <= 0) return;
        var rect = Screen(slot.Bounds);
        const double margin = 12;
        var dx = rect.Width > ActualWidth - margin * 2 ? ActualWidth / 2 - (rect.Left + rect.Width / 2)
            : rect.Left < margin ? margin - rect.Left : rect.Right > ActualWidth - margin ? ActualWidth - margin - rect.Right : 0;
        var dy = rect.Height > ActualHeight - margin * 2 ? ActualHeight / 2 - (rect.Top + rect.Height / 2)
            : rect.Top < margin ? margin - rect.Top : rect.Bottom > ActualHeight - margin ? ActualHeight - margin - rect.Bottom : 0;
        if (dx == 0 && dy == 0) return;
        PanBy(new(dx, dy));
        ViewChanged?.Invoke(this, EventArgs.Empty);
    }

    private void CancelGesture(bool restorePan)
    {
        InvalidateClickSelection();
        var panChanged = restorePan && _gesture && _panning && _pan != _startPan;
        if (panChanged) _pan = _startPan;
        _gesture = false;
        _panning = false; _moved = false;_overviewClickCell=null;
        if (IsMouseCaptured) ReleaseMouseCapture();
        Cursor = IsPanTool ? Cursors.ScrollAll : Cursors.Cross;
        if (panChanged) InvalidateVisual();
        RedrawPointerOverlay();
    }
}

internal static class CManualInspectionDrawing
{
    private static readonly Dictionary<string, Brush> BrushesByColor = new(StringComparer.Ordinal);
    // Scope these templates to Manual Inspection's flat command menus. The system MenuItem
    // icon gutter otherwise remains white under our dark theme; no global theme is replaced.
    private static readonly ResourceDictionary FlatMenuStyles = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse("""
        <ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
          <Style TargetType="ContextMenu">
            <Setter Property="OverridesDefaultStyle" Value="True" />
            <Setter Property="Background" Value="{DynamicResource PanelBackgroundBrush}" />
            <Setter Property="Foreground" Value="{DynamicResource TextPrimaryBrush}" />
            <Setter Property="BorderBrush" Value="{DynamicResource PanelBorderBrush}" />
            <Setter Property="BorderThickness" Value="1" />
            <Setter Property="Padding" Value="4" />
            <Setter Property="MinWidth" Value="220" />
            <Setter Property="MaxWidth" Value="580" />
            <Setter Property="FontFamily" Value="Segoe UI" />
            <Setter Property="FontSize" Value="12" />
            <Setter Property="ItemsPanel"><Setter.Value><ItemsPanelTemplate><StackPanel IsItemsHost="True" /></ItemsPanelTemplate></Setter.Value></Setter>
            <Setter Property="Template"><Setter.Value>
              <ControlTemplate TargetType="ContextMenu">
                <Border Background="{TemplateBinding Background}" BorderBrush="{TemplateBinding BorderBrush}"
                        BorderThickness="{TemplateBinding BorderThickness}" Padding="{TemplateBinding Padding}" CornerRadius="5" SnapsToDevicePixels="True">
                  <ScrollViewer Focusable="False" CanContentScroll="True" HorizontalScrollBarVisibility="Disabled" VerticalScrollBarVisibility="Auto">
                    <ItemsPresenter KeyboardNavigation.DirectionalNavigation="Cycle" SnapsToDevicePixels="True" />
                  </ScrollViewer>
                </Border>
              </ControlTemplate>
            </Setter.Value></Setter>
          </Style>
          <Style TargetType="MenuItem">
            <Setter Property="OverridesDefaultStyle" Value="True" />
            <Setter Property="Foreground" Value="{DynamicResource TextPrimaryBrush}" />
            <Setter Property="Padding" Value="11,7" />
            <Setter Property="HorizontalContentAlignment" Value="Stretch" />
            <Setter Property="Template"><Setter.Value>
              <ControlTemplate TargetType="MenuItem">
                <Border x:Name="ItemSurface" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                        Background="Transparent" BorderBrush="Transparent" BorderThickness="1" CornerRadius="3" Padding="{TemplateBinding Padding}" Margin="1">
                  <ContentPresenter x:Name="HeaderHost" ContentSource="Header" RecognizesAccessKey="True"
                                    VerticalAlignment="Center" TextElement.Foreground="{TemplateBinding Foreground}" />
                </Border>
                <ControlTemplate.Triggers>
                  <Trigger Property="IsHighlighted" Value="True">
                    <Setter TargetName="ItemSurface" Property="Background" Value="{DynamicResource MenuItemSelectedBackgroundBrush}" />
                    <Setter TargetName="ItemSurface" Property="BorderBrush" Value="{DynamicResource MenuItemSelectedBorderBrush}" />
                    <Setter TargetName="HeaderHost" Property="TextElement.Foreground" Value="{DynamicResource MenuItemSelectedTextBrush}" />
                  </Trigger>
                  <Trigger Property="IsKeyboardFocused" Value="True">
                    <Setter TargetName="ItemSurface" Property="Background" Value="{DynamicResource MenuItemSelectedBackgroundBrush}" />
                    <Setter TargetName="ItemSurface" Property="BorderBrush" Value="{DynamicResource AccentBrush}" />
                  </Trigger>
                  <Trigger Property="IsEnabled" Value="False"><Setter Property="Opacity" Value="0.48" /></Trigger>
                </ControlTemplate.Triggers>
              </ControlTemplate>
            </Setter.Value></Setter>
          </Style>
          <Style TargetType="Separator">
            <Setter Property="Focusable" Value="False" />
            <Setter Property="Template"><Setter.Value><ControlTemplate TargetType="Separator">
              <Border Height="1" Margin="5,4" Background="{DynamicResource PanelBorderBrush}" SnapsToDevicePixels="True" />
            </ControlTemplate></Setter.Value></Setter>
          </Style>
        </ResourceDictionary>
        """);

    internal static ContextMenu CreateContextMenu(UIElement owner)
    {
        var menu = new ContextMenu { PlacementTarget = owner };
        foreach (var key in FlatMenuStyles.Keys) menu.Resources[key] = FlatMenuStyles[key];
        menu.Style = (Style)FlatMenuStyles[typeof(ContextMenu)];
        return menu;
    }
    internal static readonly string[] HeadColors = ["#2B7AA7", "#5A9A76", "#A36A9D", "#B38649", "#697DB5", "#B66575", "#5A9BA2", "#8C9454"];
    internal static Brush Color(string value)
    {
        if (BrushesByColor.TryGetValue(value, out var existing)) return existing;
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(value)!; brush.Freeze();
        BrushesByColor[value] = brush; return brush;
    }
    internal static Brush Resource(FrameworkElement owner, string key, Brush fallback) => owner.TryFindResource(key) as Brush ?? fallback;
    internal static int Level(CManualInspectionUiPoint point, CManualInspectionUiSnapshot snapshot)
    {
        if (point.IsMeasurementOffsetInitialized || !point.HasMeasurementHistory) return -1;
        return CManualInspectionLevels.Evaluate(point.MeasurementXUm, point.MeasurementYUm, snapshot.LevelMetric, snapshot.LevelBoundsUm) ?? -1;
    }
    internal static int AppliedLevel(CManualInspectionUiPoint point, CManualInspectionUiSnapshot snapshot) => point.IsMasked || point.IsMeasurementOffsetInitialized || !point.HasAppliedOffset ? -1
        : CManualInspectionLevels.Evaluate(point.BaseXUm, point.BaseYUm, snapshot.LevelMetric, snapshot.LevelBoundsUm) ?? -1;
    internal static Brush PointBrush(FrameworkElement owner, CManualInspectionUiPoint point, string mode, CManualInspectionUiSnapshot snapshot)
    {
        if (mode == "offsetplain") return Color("#DBE4EA");
        if (point.IsMasked) return Resource(owner, "ReviewMaskBackgroundBrush", Color("#EFF2F5"));
        if (mode == "applied") return LevelBrush(AppliedLevel(point, snapshot), snapshot);
        // A failed measurement must never look successful merely because its numeric error is small.
        if (point.WorkingJudge == "NG") return Color("#D16776");
        if (point.WorkingJudge == "ERROR") return Color("#D39A45");
        if (point.IsMeasurementOffsetInitialized) return Color("#DBE4EA");
        if (mode == "offsetdiff")
        {
            var dx=Math.Abs(point.CandidateDeltaXUm ?? 0);var dy=Math.Abs(point.CandidateDeltaYUm ?? 0);
            var change=Math.Max(dx,dy);var total=Math.Max(Math.Abs(point.CandidateXUm ?? point.BaseXUm),Math.Abs(point.CandidateYUm ?? point.BaseYUm));
            if(change>snapshot.DeltaLimitUm+1e-9||total>snapshot.TotalLimitUm+1e-9)return Color("#D16776");
            return change>5e-4?Color("#4A8FD8"):Color("#AAB7C4");
        }
        if (mode == "head") return Color(HeadColors[Math.Max(0, point.HeadNo - 1) % HeadColors.Length]);
        if (mode is "level" or "offsetpreview") return LevelBrush(Level(point, snapshot), snapshot);
        if (mode == "source") return point.Source switch { "MEASURED" => Color("#3B9870"), "IMPORTED" => Color("#7899A8"), "INTERPOLATED" => Color("#77A6CD"), "MANUAL" => Color("#A482BE"), _ => Color("#DBE4EA") };
        return point.UsesAppliedMeasurement ? Color("#638CA8")
            : point.WorkingJudge switch { "OK" => Color("#3B9870"), "NG" => Color("#D16776"), "ERROR" => Color("#D39A45"), _ => Color("#DBE4EA") };
    }
    internal static string MeasurementOrigin(CManualInspectionUiPoint point) => point.IsMasked ? "사용 제외"
        : point.IsMeasurementOffsetInitialized ? "측정 보정 초기화 · 새 측정 전"
        : point.IsProxy ? "대표값 복사 · " + point.ReferenceKey
        : point.UsesAppliedMeasurement ? "기존 측정 보정 기반"
        : point.Source == "IMPORTED" ? "불러온 측정 결과"
        : point.Source == "MEASURED" ? "실측"
        : "측정 전";
    private static Brush LevelBrush(int level, CManualInspectionUiSnapshot snapshot)
        => level >= 0 && level < snapshot.LevelColors.Count
            ? Color(snapshot.LevelColors[level])
            : Color("#DBE4EA");
    internal static void Marker(DrawingContext dc, Point at, double radius, Brush color, string shape, bool hollow)
    {
        var pen = hollow ? new Pen(color, 1.5) : null;
        var fill = hollow ? null : color;
        if (shape == "square") dc.DrawRectangle(fill, pen, new Rect(at.X - radius, at.Y - radius, radius * 2, radius * 2));
        else if (shape == "diamond")
        {
            var geometry = new StreamGeometry();
            using (var drawing = geometry.Open())
            {
                drawing.BeginFigure(new Point(at.X, at.Y - radius), !hollow, true);
                drawing.LineTo(new Point(at.X + radius, at.Y), true, false);
                drawing.LineTo(new Point(at.X, at.Y + radius), true, false);
                drawing.LineTo(new Point(at.X - radius, at.Y), true, false);
            }
            geometry.Freeze(); dc.DrawGeometry(fill, pen, geometry);
        }
        else dc.DrawEllipse(fill, pen, at, radius, radius);
    }
    internal static void Text(DrawingContext drawing, FrameworkElement owner, string text, Point origin,
        double size, Brush? color, bool bold = false, double maxWidth = double.PositiveInfinity, bool singleLine = false)
    {
        var ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, bold ? FontWeights.SemiBold : FontWeights.Normal, FontStretches.Normal),
            size, color ?? Brushes.Gray, VisualTreeHelper.GetDpi(owner).PixelsPerDip);
        if (double.IsFinite(maxWidth)) { ft.MaxTextWidth = Math.Max(1, maxWidth); ft.Trimming = TextTrimming.CharacterEllipsis; }
        if (singleLine) ft.MaxLineCount = 1;
        drawing.DrawText(ft, origin);
    }
}

/// <summary>One accessible surface peer, without allocating a WPF/UIA object per measured point.</summary>
internal sealed class CManualInspectionSurfacePeer(FrameworkElement owner) : FrameworkElementAutomationPeer(owner)
{
    protected override string GetClassNameCore() => Owner.GetType().Name;
    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Custom;
}
