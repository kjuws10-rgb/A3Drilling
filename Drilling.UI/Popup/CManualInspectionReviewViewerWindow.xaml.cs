namespace Drilling.UI.Popup;

using Drilling.UI.Menu.Menus;
using Drilling.UI.Views;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

public partial class CManualInspectionReviewViewerWindow : Window, INotifyPropertyChanged
{
    private readonly ISampleInspectionPreviewProvider _provider;
    private readonly DispatcherTimer _cameraTimer = new(DispatcherPriority.Background)
    {
        Interval = TimeSpan.FromMilliseconds(200)
    };
    private CSampleInspectionPreviewRequest _request;
    private CSampleResultMotionProgress? _lastMotion;
    private int _selectedCellNo;
    private ImageSource? _glassImage;
    private ImageSource? _overlayImage;
    private IReadOnlyList<CSampleCellPreviewLabel> _cellLabels = [];
    private IReadOnlyList<ST_REVIEW_RUN_SHOT_MATRIX_ROW> _shotRows = [];
    private string _summary = "";
    private string _shotViewTitle = "SHOT VIEW";
    private bool _hasShotRows;

    public CManualInspectionReviewViewerWindow(
        ISampleInspectionPreviewProvider provider,
        CSampleInspectionPreviewRequest request,
        int selectedCellNo)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _request = request ?? throw new ArgumentNullException(nameof(request));
        _selectedCellNo = selectedCellNo;
        InitializeComponent();
        DataContext = this;
        _cameraTimer.Tick += (_, _) =>
        {
            if (_request.Mode == "RESULT EDIT" && !ReferenceEquals(_lastMotion, _provider.SampleResultMotion))
                RefreshSnapshot(followActiveShot: true);
            RefreshCamera();
        };
        Loaded += (_, _) =>
        {
            RefreshSnapshot(followActiveShot: true);
            RefreshCamera();
            _cameraTimer.Start();
        };
        Closed += (_, _) => _cameraTimer.Stop();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public object ReviewViewerCamera => _provider.ReviewViewerCamera;
    public ImageSource? GlassImage { get => _glassImage; private set => Set(ref _glassImage, value); }
    public ImageSource? OverlayImage { get => _overlayImage; private set => Set(ref _overlayImage, value); }
    public IReadOnlyList<CSampleCellPreviewLabel> CellLabels { get => _cellLabels; private set => Set(ref _cellLabels, value); }
    public IReadOnlyList<ST_REVIEW_RUN_SHOT_MATRIX_ROW> ShotRows { get => _shotRows; private set => Set(ref _shotRows, value); }
    public string Summary { get => _summary; private set => Set(ref _summary, value); }
    public string ShotViewTitle { get => _shotViewTitle; private set => Set(ref _shotViewTitle, value); }
    public bool HasShotRows { get => _hasShotRows; private set => Set(ref _hasShotRows, value); }

    public void UpdateRequest(CSampleInspectionPreviewRequest request, int selectedCellNo)
    {
        _request = request ?? throw new ArgumentNullException(nameof(request));
        _selectedCellNo = selectedCellNo;
        RefreshSnapshot(followActiveShot: true);
        RefreshCamera();
    }

    private void RefreshSnapshot(bool followActiveShot = false)
    {
        var motion = _request.Mode == "RESULT EDIT" ? _provider.SampleResultMotion : null;
        if (followActiveShot && motion?.ActiveShot is { } shot && shot != _lastMotion?.ActiveShot)
            _selectedCellNo = shot.CellNo;
        _lastMotion = motion;
        var snapshot = _provider.BuildSampleReviewViewer(_request, _selectedCellNo);
        _selectedCellNo = snapshot.SelectedCellNo;
        GlassImage = snapshot.GlassImage;
        OverlayImage = snapshot.OverlayImage;
        CellLabels = snapshot.CellLabels;
        ShotRows = snapshot.ShotRows as IReadOnlyList<ST_REVIEW_RUN_SHOT_MATRIX_ROW> ?? [];
        Summary = snapshot.Summary;
        ShotViewTitle = snapshot.ShotViewTitle;
        HasShotRows = snapshot.HasShotRows;
    }

    private void CellButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: int cellNo } || cellNo <= 0 || cellNo == _selectedCellNo) return;
        _selectedCellNo = cellNo;
        RefreshSnapshot();
        RefreshCamera();
    }

    private void GlassPreviewViewport_SizeChanged(object sender, SizeChangedEventArgs e) => RefreshCamera();

    private void RefreshCamera()
    {
        if (!IsLoaded) return;
        _provider.RefreshSampleReviewViewerCamera(
            GlassPreviewViewport.ActualWidth,
            GlassPreviewViewport.ActualHeight);
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void Set<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
