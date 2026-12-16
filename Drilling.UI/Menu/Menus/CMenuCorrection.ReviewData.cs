namespace Drilling.UI.Menu.Menus
{
    using System.ComponentModel;
    using System.Globalization;
    using System.IO;
    using System.Windows.Media;
    using Drilling.Common.Managers;
    using Drilling.Common.Recipe;
    using Drilling.Common.Review;
    using Drilling.UI.Menu;

    public sealed partial class CMenuCorrection
    {
        public sealed partial class CReviewDataPanel : INotifyPropertyChanged
        {
            private readonly CReviewResultFileBase _reviewResultFile;
            private readonly CReviewOffsetFileBase _reviewOffsetFile;
            private readonly CReviewManager _reviewManager;
            private readonly CRecipeManager _recipeManager;
            private readonly CSettingManager _settingManager;
            private readonly Func<string> _selectedRecipeIdProvider;
            private readonly Action<string> _statusReporter;
            private readonly Func<Task> _rollbackReviewOffset;
            private readonly Func<string, IReadOnlyList<ST_REVIEW_OFFSET_ROW>, string, Task<ST_REVIEW_OFFSET_FILE_DATA?>> _saveReviewOffsetFromResult;
            private readonly Func<string, IReadOnlyList<ST_REVIEW_OFFSET_ROW>, string, ST_REVIEW_OFFSET_FILE_DATA, Task<ST_REVIEW_OFFSET_FILE_DATA?>> _saveReviewOffsetIfUnchanged;
            private readonly bool _inspectionResultsOnly;
            private readonly Func<string>? _inspectionResultTypeProvider;
            private bool _isBusy;
            private bool _isResultEditMode;
            private int _skipNextVisibleReload;
            private int _inspectionRefreshVersion;
            private int _recipeVersion;
            private string? _catalogRecipeId;
            private string? _catalogResultType;
            private ST_REVIEW_RESULT_TREE_NODE? _selectedNode;

            public CReviewDataPanel(
                CReviewResultFileBase reviewResultFile,
                CReviewOffsetFileBase reviewOffsetFile,
                CReviewManager reviewManager,
                CRecipeManager recipeManager,
                CSettingManager settingManager,
                Func<string> selectedRecipeIdProvider,
                Action<string> statusReporter,
                Func<Task> rollbackReviewOffset,
                Func<string, IReadOnlyList<ST_REVIEW_OFFSET_ROW>, string, Task<ST_REVIEW_OFFSET_FILE_DATA?>> saveReviewOffsetFromResult,
                bool inspectionResultsOnly = false,
                Func<string>? inspectionResultTypeProvider = null,
                Func<string,IReadOnlyList<ST_REVIEW_OFFSET_ROW>,string,ST_REVIEW_OFFSET_FILE_DATA,Task<ST_REVIEW_OFFSET_FILE_DATA?>>? saveReviewOffsetIfUnchanged = null)
            {
                _reviewResultFile = reviewResultFile;
                _reviewOffsetFile = reviewOffsetFile;
                _reviewManager = reviewManager;
                _recipeManager = recipeManager;
                _settingManager = settingManager;
                _selectedRecipeIdProvider = selectedRecipeIdProvider;
                _statusReporter = statusReporter;
                _rollbackReviewOffset = rollbackReviewOffset;
                _saveReviewOffsetFromResult = saveReviewOffsetFromResult;
                _saveReviewOffsetIfUnchanged = saveReviewOffsetIfUnchanged ?? ((_,_,_,_) =>
                    throw new NotSupportedException("Review Offset 기준 확인 저장이 연결되지 않았습니다."));
                _inspectionResultsOnly = inspectionResultsOnly;
                _inspectionResultTypeProvider = inspectionResultTypeProvider;
                RefreshCommand = new CButtonCommand(RefreshRequested, _ => !IsBusy);
                LoadDataCommand = new CButtonCommand(LoadDataRequested, _ => CanLoadData);
                SelectCellCommand = new CButtonCommand(SelectCell);
                ApplyScatterPlotScaleCommand = new CButtonCommand(ApplyScatterPlotScale);
                ToggleResultEditModeCommand = new CButtonCommand(ToggleResultEditMode, _ => CanToggleResultEditMode);
                InitializeResultEditCommands();
                OffsetApplyCommand = new CButtonCommand(OffsetApplyRequested, _ => CanApplyOffset);
                OffsetRollbackCommand = new CButtonCommand(OffsetRollbackRequested, _ => CanEditOffsets);
                OffsetInitCommand = new CButtonCommand(OffsetInitRequested, _ => CanEditOffsets);
                OffsetViewCommand = new CButtonCommand(OffsetViewRequested, _ => CanEditOffsets);
                InitializeReinspectionCommands();
                Nodes = BuildTree([]);
            }

            public event PropertyChangedEventHandler? PropertyChanged;

            public CButtonCommand RefreshCommand { get; }
            public CButtonCommand LoadDataCommand { get; }
            public CButtonCommand SelectCellCommand { get; }
            public CButtonCommand ApplyScatterPlotScaleCommand { get; }
            public CButtonCommand ToggleResultEditModeCommand { get; }
            public CButtonCommand OffsetApplyCommand { get; }
            public CButtonCommand OffsetRollbackCommand { get; }
            public CButtonCommand OffsetInitCommand { get; }
            public CButtonCommand OffsetViewCommand { get; }
            public IReadOnlyList<ST_REVIEW_RESULT_TREE_NODE> Nodes { get; private set; }
            public IReadOnlyList<ST_REVIEW_DATA_DETAIL_ITEM> SelectedDetails { get; private set; } = [];
            public string ResultListTitle { get; private set; } = "REVIEW RESULTS";
            public string StatusText { get; private set; } = "0 RESULTS";
            public string SelectedTitle { get; private set; } = "NO RESULT SELECTED";
            public string SelectedStatus { get; private set; } = "WAIT";
            public string SelectedPath { get; private set; } = "";
            public Brush SelectedStatusBrush => StatusBrush(SelectedStatus);
            public bool IsInspectionOffsetRestricted => _inspectionResultsOnly
                && !IsInspectionOffsetResultType(_inspectionResultTypeProvider?.Invoke());
            public string InspectionOffsetRestrictionText => "BEAM INSPECTION 결과는 Beam 상태 확인용이므로 Offset을 적용할 수 없습니다.";
            public bool IsResultEditMode => _isResultEditMode;
            public bool CanToggleResultEditMode => _isResultEditMode
                || (_hasLoadedData
                    && !_isDataLoading
                    && !IsBusy
                    && !IsReinspectionMode);

            public bool IsBusy
            {
                get => _isBusy;
                private set
                {
                    if (_isBusy == value)
                    {
                        return;
                    }

                    _isBusy = value;
                    Notify(nameof(IsBusy));
                    RefreshCommand.NotifyCanExecuteChanged();
                    NotifyLoadCommandState();
                }
            }

            public Task Reload(CancellationToken cancellationToken = default)
            {
                return Refresh(cancellationToken);
            }

            internal void ResetForAppliedRecipeChange()
            {
                Interlocked.Increment(ref _recipeVersion);
                Interlocked.Increment(ref _inspectionRefreshVersion);
                Interlocked.Exchange(ref _skipNextVisibleReload, 0);
                _catalogRecipeId = null;
                _catalogResultType = null;
                Nodes = BuildTree([]);
                StatusText = "0 RESULTS";
                ClearSelection();
                IsBusy = false;
                Notify(nameof(Nodes));
                Notify(nameof(StatusText));
            }

            internal Task EnsureCurrentRecipeAsync(CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var recipeId = (_selectedRecipeIdProvider() ?? "").Trim();
                var resultType = NormalizeInspectionResultType(_inspectionResultTypeProvider?.Invoke());
                if (recipeId.Equals(_catalogRecipeId, StringComparison.OrdinalIgnoreCase)
                    && resultType == _catalogResultType)
                    return Task.CompletedTask;

                return ReloadForInspectionModeChange(cancellationToken);
            }

            public async Task ReloadForInspectionModeChange(CancellationToken cancellationToken = default)
            {
                if (!_inspectionResultsOnly)
                {
                    await Reload(cancellationToken);
                    return;
                }

                var version = Interlocked.Increment(ref _inspectionRefreshVersion);
                var resultType = NormalizeInspectionResultType(_inspectionResultTypeProvider?.Invoke());
                var displayType = InspectionResultDisplayName(resultType);
                Notify(nameof(IsInspectionOffsetRestricted));
                Notify(nameof(InspectionOffsetRestrictionText));
                NotifyLoadCommandState();
                var recipeId = (_selectedRecipeIdProvider() ?? "").Trim();
                Nodes = BuildInspectionTree([], resultType, recipeId);
                ResultListTitle = "REVIEW RESULTS";
                StatusText = $"{displayType} / LOADING...";
                Notify(nameof(Nodes));
                Notify(nameof(ResultListTitle));
                Notify(nameof(StatusText));
                ClearSelection();
                SetLoadProgress(5.0, $"{displayType} 결과 목록을 불러오는 중...");
                SetDataLoadHint("선택한 검사 모드의 결과 목록을 불러오는 중입니다.", "WAIT");
                SetDataLoading(true);

                try
                {
                    while (IsBusy)
                    {
                        await Task.Delay(20, cancellationToken);
                        if (version != Volatile.Read(ref _inspectionRefreshVersion))
                        {
                            return;
                        }
                    }

                    if (version != Volatile.Read(ref _inspectionRefreshVersion))
                    {
                        return;
                    }

                    await Refresh(cancellationToken);
                    if (version == Volatile.Read(ref _inspectionRefreshVersion))
                    {
                        SetLoadProgress(100.0, $"{resultType.Replace('_', ' ')} 결과 목록 로드 완료");
                    }
                }
                finally
                {
                    if (version == Volatile.Read(ref _inspectionRefreshVersion))
                    {
                        SetDataLoading(false);
                    }
                }
            }

            public Task ReloadWhenVisible(CancellationToken cancellationToken = default)
            {
                if (Interlocked.Exchange(ref _skipNextVisibleReload, 0) != 0)
                {
                    return Task.CompletedTask;
                }

                return Refresh(cancellationToken);
            }

            public async Task OpenResult(string resultPath, CancellationToken cancellationToken = default)
            {
                if (string.IsNullOrWhiteSpace(resultPath))
                    throw new ArgumentException("검사 결과 경로가 없습니다.", nameof(resultPath));
                if (!File.Exists(resultPath))
                    throw new FileNotFoundException("방금 저장한 검사 결과 파일을 찾을 수 없습니다.", resultPath);

                var recipeVersion = Volatile.Read(ref _recipeVersion);
                Interlocked.Exchange(ref _skipNextVisibleReload, 1);
                await Refresh(cancellationToken, resultPath);
                cancellationToken.ThrowIfCancellationRequested();
                if (recipeVersion != Volatile.Read(ref _recipeVersion))
                    return;

                var selectedResult = _selectedNode?.Result;
                if (selectedResult is null || !selectedResult.FilePath.Equals(resultPath, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("방금 저장한 검사 결과를 REVIEW DATA 목록에서 찾을 수 없습니다.");
                if (IsBlockedStatus(selectedResult.ResultStatus))
                    throw new InvalidOperationException($"검사 결과를 불러올 수 없습니다. 상태: {selectedResult.ResultStatus}");

                await LoadSelectedData();
            }

            public void Select(ST_REVIEW_RESULT_TREE_NODE node)
            {
                var preserveLoadedData = node.Result is { } selectedResult
                    && _hasLoadedData
                    && _loadedCatalog?.FilePath.Equals(selectedResult.FilePath, StringComparison.OrdinalIgnoreCase) == true;
                SetSelectedTreeNode(node);
                _selectedNode = node;
                SelectedTitle = node.Name;
                SelectedStatus = node.Result?.ResultStatus ?? node.Kind;
                SelectedPath = node.Result?.FilePath ?? "";
                SelectedDetails = CreateDetails(node);
                Notify(nameof(SelectedTitle));
                Notify(nameof(SelectedStatus));
                Notify(nameof(SelectedStatusBrush));
                Notify(nameof(SelectedPath));
                Notify(nameof(SelectedDetails));
                if (!preserveLoadedData)
                {
                    PrepareSelectedResult(node.Result);
                }
                if (node.Result is not null)
                {
                    _statusReporter($"Review Result selected: {node.Result.FileName}.");
                }
            }

            private void ToggleResultEditMode(object? parameter)
            {
                if (!CanToggleResultEditMode)
                {
                    return;
                }

                _isResultEditMode = !_isResultEditMode;
                Notify(nameof(IsResultEditMode));
                Notify(nameof(CanToggleResultEditMode));
                ToggleResultEditModeCommand.NotifyCanExecuteChanged();
                if (!_isResultEditMode)
                {
                    ClearResultEditSelection();
                }

                NotifyResultEditState();
                NotifyReinspectionCommandState();
                _statusReporter(_isResultEditMode
                    ? "RESULT EDIT MODE opened."
                    : "RESULT EDIT MODE closed.");
            }

            private async void RefreshRequested(object? parameter)
            {
                await Refresh();
            }

            private async Task Refresh(
                CancellationToken cancellationToken = default,
                string? preferredResultPath = null)
            {
                if (IsBusy)
                {
                    return;
                }

                var recipeVersion = Volatile.Read(ref _recipeVersion);
                var refreshVersion = Volatile.Read(ref _inspectionRefreshVersion);
                var recipeId = (_selectedRecipeIdProvider() ?? "").Trim();
                var inspectionResultType = NormalizeInspectionResultType(_inspectionResultTypeProvider?.Invoke());
                bool IsCurrent() => refreshVersion == Volatile.Read(ref _inspectionRefreshVersion)
                    && recipeId.Equals((_selectedRecipeIdProvider() ?? "").Trim(), StringComparison.OrdinalIgnoreCase);

                // OpenResult switches to the RESULT tab while its catalog read is still in flight.
                // Keep that request and its preferred path when the tab is built.
                _catalogRecipeId = preferredResultPath is null ? null : recipeId;
                _catalogResultType = inspectionResultType;
                IsBusy = true;
                try
                {
                    var selectedPath = string.IsNullOrWhiteSpace(preferredResultPath)
                        ? _selectedNode?.Result?.FilePath
                        : preferredResultPath;
                    var selectedRecipeId = NormalizeRecipeId(recipeId);
                    var allResults = await _reviewResultFile.ListCorrectionResults(cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!IsCurrent())
                        return;
                    var recipeResults = string.IsNullOrWhiteSpace(selectedRecipeId)
                        ? Array.Empty<ST_REVIEW_RESULT_CATALOG_ITEM>()
                        : allResults
                            .Where(result => NormalizeRecipeId(result.RecipeId).Equals(selectedRecipeId, StringComparison.OrdinalIgnoreCase))
                            .ToArray();
                    var results = _inspectionResultsOnly
                        ? recipeResults
                            .Where(result => IsInspectionResultMatch(result, inspectionResultType))
                            .ToArray()
                        : recipeResults;
                    ResultListTitle = "REVIEW RESULTS";
                    var inspectionRecipeId = results.FirstOrDefault()?.RecipeId
                        ?? recipeResults.FirstOrDefault()?.RecipeId
                        ?? (_selectedRecipeIdProvider() ?? "").Trim();
                    Nodes = _inspectionResultsOnly
                        ? BuildInspectionTree(results, inspectionResultType, inspectionRecipeId)
                        : BuildTree(results);
                    if (!string.IsNullOrWhiteSpace(selectedPath))
                    {
                        Nodes = ExpandResultPath(Nodes, selectedPath);
                    }
                    StatusText = _inspectionResultsOnly
                        ? $"{InspectionResultDisplayName(inspectionResultType)} / {results.Length:N0} RESULTS"
                        : $"{results.Length:N0} RESULTS";
                    _catalogRecipeId = recipeId;
                    Notify(nameof(Nodes));
                    Notify(nameof(ResultListTitle));
                    Notify(nameof(StatusText));

                    if (!string.IsNullOrWhiteSpace(selectedPath))
                    {
                        var selected = Flatten(Nodes)
                            .FirstOrDefault(node => node.Result?.FilePath.Equals(selectedPath, StringComparison.OrdinalIgnoreCase) == true);
                        if (selected is not null)
                        {
                            Select(selected);
                            return;
                        }
                    }

                    ClearSelection();
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    if (IsCurrent())
                        _catalogRecipeId = null;
                    throw;
                }
                catch (Exception exception)
                {
                    if (!IsCurrent())
                        return;
                    _catalogRecipeId = null;
                    StatusText = "LOAD FAILED";
                    Notify(nameof(StatusText));
                    _statusReporter($"Review Result list load failed: {exception.Message}");
                }
                finally
                {
                    if (recipeVersion == Volatile.Read(ref _recipeVersion))
                        IsBusy = false;
                }
            }

            private void ClearSelection()
            {
                SetSelectedTreeNode(null);
                _selectedNode = null;
                SelectedTitle = "NO RESULT SELECTED";
                SelectedStatus = "WAIT";
                SelectedPath = "";
                SelectedDetails = [];
                PrepareSelectedResult(null);
                Notify(nameof(SelectedTitle));
                Notify(nameof(SelectedStatus));
                Notify(nameof(SelectedStatusBrush));
                Notify(nameof(SelectedPath));
                Notify(nameof(SelectedDetails));
            }

            private static IReadOnlyList<ST_REVIEW_RESULT_TREE_NODE> BuildTree(
                IReadOnlyList<ST_REVIEW_RESULT_CATALOG_ITEM> results)
            {
                var manualResults = results.Where(result => result.Source.Equals("MANUAL", StringComparison.OrdinalIgnoreCase)).ToArray();
                var manualRecipes = manualResults
                    .GroupBy(result => result.RecipeId, StringComparer.OrdinalIgnoreCase)
                    .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(recipe => new ST_REVIEW_RESULT_TREE_NODE(
                        recipe.Key,
                        "RECIPE",
                        $"{recipe.Count():N0}",
                        CReviewResultCategory.ManualTypes
                            .Select(type =>
                            {
                                var typeResults = recipe.Where(result => CReviewResultCategory.Manual(result.ResultType) == type)
                                    .OrderByDescending(result => result.SavedAt).ToArray();
                                return new ST_REVIEW_RESULT_TREE_NODE(type.Replace('_', ' '), "TYPE", $"{typeResults.Length:N0}", typeResults.Select(CreateResultNode).ToArray(), null, false);
                            })
                            .ToArray(),
                        null,
                        false))
                    .ToArray();

                var autoResults = results.Where(result => result.Source.Equals("AUTO", StringComparison.OrdinalIgnoreCase)).ToArray();
                var autoRecipes = autoResults
                    .GroupBy(result => result.RecipeId, StringComparer.OrdinalIgnoreCase)
                    .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(recipe => new ST_REVIEW_RESULT_TREE_NODE(recipe.Key, "RECIPE", $"{recipe.Count():N0}", recipe.OrderByDescending(result => result.SavedAt).Select(CreateResultNode).ToArray(), null, false))
                    .ToArray();

                var zeroResults = results.Where(result => result.Source.Equals("ZERO_DEFENCE", StringComparison.OrdinalIgnoreCase)).ToArray();
                var zeroRecipes = zeroResults
                    .GroupBy(result => result.RecipeId, StringComparer.OrdinalIgnoreCase)
                    .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(recipe => new ST_REVIEW_RESULT_TREE_NODE(
                        recipe.Key,
                        "RECIPE",
                        $"{recipe.Count():N0}",
                        recipe.GroupBy(result => result.GlassId, StringComparer.OrdinalIgnoreCase)
                            .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
                            .Select(glass => new ST_REVIEW_RESULT_TREE_NODE(glass.Key, "GLASS", $"{glass.Count():N0}", glass.OrderByDescending(result => result.SavedAt).Select(CreateResultNode).ToArray(), null, false))
                            .ToArray(),
                        null,
                        false))
                    .ToArray();

                var sourceNodes = new[]
                {
                    new ST_REVIEW_RESULT_TREE_NODE("MANUAL", "SOURCE", $"{manualResults.Length:N0}", manualRecipes, null, true),
                    new ST_REVIEW_RESULT_TREE_NODE("AUTO", "SOURCE", $"{autoResults.Length:N0}", autoRecipes, null, true),
                    new ST_REVIEW_RESULT_TREE_NODE("ZERO DEFENCE", "SOURCE", $"{zeroResults.Length:N0}", zeroRecipes, null, true)
                };

                return
                [
                    new ST_REVIEW_RESULT_TREE_NODE(
                        "REVIEW RESULTS",
                        "ROOT",
                        $"{results.Count:N0}",
                        sourceNodes,
                        null,
                        true)
                ];
            }

            private static IReadOnlyList<ST_REVIEW_RESULT_TREE_NODE> BuildInspectionTree(
                IReadOnlyList<ST_REVIEW_RESULT_CATALOG_ITEM> results,
                string resultType,
                string recipeId)
            {
                var manualResults = results
                    .Where(result => result.Source.Equals("MANUAL", StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(result => result.SavedAt)
                    .ToArray();
                var manualResultNodes = manualResults.Select(CreateResultNode).ToArray();
                var manualTypeNode = new ST_REVIEW_RESULT_TREE_NODE(
                    resultType.Replace('_', ' '),
                    "TYPE",
                    $"{manualResultNodes.Length:N0}",
                    manualResultNodes,
                    null,
                    false);
                var manualRecipeNode = new ST_REVIEW_RESULT_TREE_NODE(
                    string.IsNullOrWhiteSpace(recipeId) ? "NO RECIPE" : recipeId,
                    "RECIPE",
                    $"{manualResultNodes.Length:N0}",
                    [manualTypeNode],
                    null,
                    false);
                var manualNode = new ST_REVIEW_RESULT_TREE_NODE(
                    "MANUAL",
                    "SOURCE",
                    $"{manualResultNodes.Length:N0}",
                    [manualRecipeNode],
                    null,
                    true);

                var sourceNodes = new List<ST_REVIEW_RESULT_TREE_NODE> { manualNode };
                if (resultType.Equals("FINE", StringComparison.OrdinalIgnoreCase))
                {
                    var autoResults = results
                        .Where(result => result.Source.Equals("AUTO", StringComparison.OrdinalIgnoreCase))
                        .OrderByDescending(result => result.SavedAt)
                        .ToArray();
                    var autoResultNodes = autoResults.Select(CreateResultNode).ToArray();
                    var autoRecipeNode = new ST_REVIEW_RESULT_TREE_NODE(
                        string.IsNullOrWhiteSpace(recipeId) ? "NO RECIPE" : recipeId,
                        "RECIPE",
                        $"{autoResultNodes.Length:N0}",
                        autoResultNodes,
                        null,
                        false);
                    sourceNodes.Add(new ST_REVIEW_RESULT_TREE_NODE(
                        "AUTO",
                        "SOURCE",
                        $"{autoResultNodes.Length:N0}",
                        [autoRecipeNode],
                        null,
                        true));
                }

                return
                [
                    new ST_REVIEW_RESULT_TREE_NODE(
                        "REVIEW RESULTS",
                        "ROOT",
                        $"{results.Count:N0}",
                        sourceNodes,
                        null,
                        true)
                ];
            }

            private static bool IsInspectionResultMatch(ST_REVIEW_RESULT_CATALOG_ITEM result, string inspectionResultType)
            {
                if (inspectionResultType.Equals("FINE", StringComparison.OrdinalIgnoreCase))
                {
                    return result.Source.Equals("MANUAL", StringComparison.OrdinalIgnoreCase)
                            && result.ResultType.Equals("FINE", StringComparison.OrdinalIgnoreCase)
                        || result.Source.Equals("AUTO", StringComparison.OrdinalIgnoreCase)
                            && result.ResultType.Equals("AUTO", StringComparison.OrdinalIgnoreCase);
                }

                return result.Source.Equals("MANUAL", StringComparison.OrdinalIgnoreCase)
                    && CReviewResultCategory.Manual(result.ResultType) == inspectionResultType;
            }

            private static string InspectionResultDisplayName(string resultType)
            {
                return resultType.Equals("FINE", StringComparison.OrdinalIgnoreCase)
                    ? "FINE + AUTO REVIEW"
                    : resultType.Replace('_', ' ');
            }

            private static string NormalizeInspectionResultType(string? resultType)
            {
                return CReviewResultCategory.Manual(resultType) ?? "ALL_SHOT";
            }

            private static bool IsInspectionOffsetResultType(string? resultType)
            {
                return NormalizeInspectionResultType(resultType) is "ALL_SHOT" or "SELECT" or "ROUGH" or "FINE";
            }

            private static ST_REVIEW_RESULT_TREE_NODE CreateResultNode(ST_REVIEW_RESULT_CATALOG_ITEM result)
            {
                return new ST_REVIEW_RESULT_TREE_NODE(result.FileName, "RESULT", "", [], result, false);
            }

            private static IReadOnlyList<ST_REVIEW_DATA_DETAIL_ITEM> CreateDetails(ST_REVIEW_RESULT_TREE_NODE node)
            {
                if (node.Result is not { } result)
                {
                    return [new("Result Count", CountResults(node).ToString("N0", CultureInfo.CurrentCulture))];
                }

                var details = new List<ST_REVIEW_DATA_DETAIL_ITEM>
                {
                    new("Source", result.Source),
                    new("Type", result.ResultType),
                    new("Recipe", result.RecipeId),
                    new("Saved At", result.SavedAt.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)),
                    new("Glass", result.GlassId),
                    new("Run Type", result.RunType),
                    new("Method", result.Method),
                    new("Total Count", result.TotalCount?.ToString("N0", CultureInfo.CurrentCulture) ?? "-")
                };
                if (!string.IsNullOrWhiteSpace(result.ResultMessage))
                {
                    details.Add(new("Message", result.ResultMessage));
                }

                return details;
            }

            private static IEnumerable<ST_REVIEW_RESULT_TREE_NODE> Flatten(
                IEnumerable<ST_REVIEW_RESULT_TREE_NODE> nodes)
            {
                foreach (var node in nodes)
                {
                    yield return node;
                    foreach (var child in Flatten(node.Children))
                    {
                        yield return child;
                    }
                }
            }

            private static IReadOnlyList<ST_REVIEW_RESULT_TREE_NODE> ExpandResultPath(
                IEnumerable<ST_REVIEW_RESULT_TREE_NODE> nodes,
                string resultPath)
            {
                return nodes.Select(node =>
                {
                    var children = ExpandResultPath(node.Children, resultPath);
                    var containsResult = node.Result?.FilePath.Equals(resultPath, StringComparison.OrdinalIgnoreCase) == true
                        || children.Any(ContainsExpandedResult);
                    return node with
                    {
                        Children = children,
                        IsExpanded = node.IsExpanded || containsResult
                    };
                }).ToArray();

                bool ContainsExpandedResult(ST_REVIEW_RESULT_TREE_NODE node)
                {
                    return node.Result?.FilePath.Equals(resultPath, StringComparison.OrdinalIgnoreCase) == true
                        || node.Children.Any(ContainsExpandedResult);
                }
            }

            private void SetSelectedTreeNode(ST_REVIEW_RESULT_TREE_NODE? selectedNode)
            {
                foreach (var node in Flatten(Nodes))
                {
                    node.IsSelected = ReferenceEquals(node, selectedNode);
                }
            }

            private static int CountResults(ST_REVIEW_RESULT_TREE_NODE node)
            {
                return node.Result is null ? node.Children.Sum(CountResults) : 1;
            }

            internal static Brush StatusBrush(string status)
            {
                var displayState = status.ToUpperInvariant() switch
                {
                    "COMPLETED" or "DONE" => "OK",
                    "FAILED" or "INVALID" => "ERROR",
                    "STOPPED" or "NG_PAUSED" => "WARN",
                    _ => status
                };
                return CStatusBrush.ForDisplayState(displayState);
            }

            private void Notify(string propertyName)
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
            }
        }

        public sealed record ST_REVIEW_RESULT_TREE_NODE(
            string Name,
            string Kind,
            string Detail,
            IReadOnlyList<ST_REVIEW_RESULT_TREE_NODE> Children,
            ST_REVIEW_RESULT_CATALOG_ITEM? Result,
            bool IsExpanded)
        {
            private bool _isSelected;

            public event PropertyChangedEventHandler? PropertyChanged;
            public Brush DetailBrush => CReviewDataPanel.StatusBrush(Result?.ResultStatus ?? Kind);
            public bool IsDirectory => Result is null;
            public bool IsSelected
            {
                get => _isSelected;
                set
                {
                    if (_isSelected == value)
                    {
                        return;
                    }

                    _isSelected = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
                }
            }
        }

        public sealed record ST_REVIEW_DATA_DETAIL_ITEM(string Name, string Value);
    }
}
