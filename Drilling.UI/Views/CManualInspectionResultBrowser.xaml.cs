namespace Drilling.UI.Views;

using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

public sealed class CManualInspectionResultBrowserNode
{
    public required string Name { get; init; }
    public string Detail { get; init; } = "";
    public string Path { get; init; } = "";
    public string ToolTip => string.IsNullOrWhiteSpace(Path) ? Name : Path;
    public IReadOnlyList<CManualInspectionResultBrowserNode> Children { get; init; } = [];
    public bool IsDirectory => Children.Count > 0 || string.IsNullOrWhiteSpace(Path);
    public bool IsExpanded { get; set; }
    public bool IsSelected { get; set; }
}

public sealed record CManualInspectionResultBrowserChoice(string? Path, bool ReturnToCurrent, bool Browse);

/// <summary>Review Data와 같은 SOURCE/RECIPE/TYPE 계층으로 검사 결과를 선택합니다.</summary>
public partial class CManualInspectionResultBrowser : Window
{
    private CManualInspectionResultBrowserNode? _selected;
    private CManualInspectionResultBrowserChoice? _choice;

    private CManualInspectionResultBrowser(
        IReadOnlyList<CManualInspectionUiResultFile> results,
        string recipeId,
        string selectedPath,
        bool canReturnToCurrent)
    {
        InitializeComponent();
        ResultTree.ItemsSource = BuildTree(results, recipeId, selectedPath);
        ResultCountText.Text = $"{results.Count:N0}개";
        CurrentResultButton.IsEnabled = canReturnToCurrent;
    }

    public static CManualInspectionResultBrowserChoice? Show(
        Window? owner,
        IReadOnlyList<CManualInspectionUiResultFile> results,
        string recipeId,
        string selectedPath,
        bool canReturnToCurrent)
    {
        var dialog = new CManualInspectionResultBrowser(results, recipeId, selectedPath, canReturnToCurrent);
        if (owner is not null)
            dialog.Owner = owner;
        return dialog.ShowDialog() == true ? dialog._choice : null;
    }

    public static IReadOnlyList<CManualInspectionResultBrowserNode> BuildTree(
        IReadOnlyList<CManualInspectionUiResultFile> results,
        string recipeId,
        string selectedPath)
    {
        var recipeName = string.IsNullOrWhiteSpace(recipeId) ? "NO RECIPE" : recipeId.Trim();
        var sources = results
            .GroupBy(result => Origin(result).Source, StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => SourceOrder(group.Key))
            .ThenBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
            .Select(source =>
            {
                var types = source
                    .GroupBy(result => Origin(result).Type, StringComparer.OrdinalIgnoreCase)
                    .OrderBy(group => TypeOrder(group.Key))
                    .ThenBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(type =>
                    {
                        var files = type
                            .OrderByDescending(result => result.SavedAt)
                            .ThenBy(result => result.Path, StringComparer.OrdinalIgnoreCase)
                            .Select(result => new CManualInspectionResultBrowserNode
                            {
                                Name = FileName(result),
                                Detail = $"{result.SavedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss} · {Fallback(result.GlassId, "NO GLASS")}",
                                Path = result.Path,
                                IsSelected = string.Equals(result.Path, selectedPath, StringComparison.OrdinalIgnoreCase)
                            })
                            .ToArray();
                        return new CManualInspectionResultBrowserNode
                        {
                            Name = DisplayName(type.Key),
                            Detail = $"{files.Length:N0}",
                            Children = files,
                            IsExpanded = files.Any(file => file.IsSelected)
                        };
                    })
                    .ToArray();
                var recipe = new CManualInspectionResultBrowserNode
                {
                    Name = recipeName,
                    Detail = $"{source.Count():N0}",
                    Children = types,
                    IsExpanded = true
                };
                return new CManualInspectionResultBrowserNode
                {
                    Name = DisplayName(source.Key),
                    Detail = $"{source.Count():N0}",
                    Children = [recipe],
                    IsExpanded = true
                };
            })
            .ToArray();

        return
        [
            new CManualInspectionResultBrowserNode
            {
                Name = "REVIEW RESULTS",
                Detail = $"{results.Count:N0}",
                Children = sources,
                IsExpanded = true
            }
        ];
    }

    private static (string Source, string Type) Origin(CManualInspectionUiResultFile result)
    {
        var parts = (result.Origin ?? "").Split('/', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return (Fallback(parts.ElementAtOrDefault(0), "OTHER"), Fallback(parts.ElementAtOrDefault(1), InferType(result.Path)));
    }

    private static string InferType(string path)
    {
        var directory = Path.GetDirectoryName(path);
        while (!string.IsNullOrWhiteSpace(directory))
        {
            var name = Path.GetFileName(directory);
            if (TypeOrder(name) < int.MaxValue)
                return name;
            directory = Path.GetDirectoryName(directory);
        }
        return "RESULT";
    }

    private static int SourceOrder(string source) => source.Trim().Replace(' ', '_').ToUpperInvariant() switch
    {
        "MANUAL" => 0,
        "AUTO" => 1,
        "ZERO_DEFENCE" => 2,
        _ => int.MaxValue
    };

    private static int TypeOrder(string type) => type.Trim().Replace(' ', '_').ToUpperInvariant() switch
    {
        "ALL_SHOT" => 0,
        "ONE_SHOT" => 1,
        "ONE_LINE" => 2,
        "BEAM_INSPECTION" => 3,
        "ROUGH" => 4,
        "FINE" => 5,
        "AUTO" => 6,
        _ => int.MaxValue
    };

    private static string DisplayName(string value) => value.Trim().Replace('_', ' ').ToUpperInvariant();
    private static string Fallback(string? value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
    private static string FileName(CManualInspectionUiResultFile result)
        => Fallback(Path.GetFileName(result.Path), result.DisplayText);

    private void ResultTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        _selected = e.NewValue as CManualInspectionResultBrowserNode;
        OpenButton.IsEnabled = !string.IsNullOrWhiteSpace(_selected?.Path);
        SelectedPathText.Text = !string.IsNullOrWhiteSpace(_selected?.Path)
            ? _selected.Path
            : _selected?.Name ?? "검사 결과 파일을 선택하세요.";
    }

    private void ResultTree_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (OpenButton.IsEnabled)
            Complete(new CManualInspectionResultBrowserChoice(_selected!.Path, false, false));
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_selected?.Path))
            Complete(new CManualInspectionResultBrowserChoice(_selected.Path, false, false));
    }

    private void CurrentResult_Click(object sender, RoutedEventArgs e)
        => Complete(new CManualInspectionResultBrowserChoice(null, true, false));

    private void Browse_Click(object sender, RoutedEventArgs e)
        => Complete(new CManualInspectionResultBrowserChoice(null, false, true));

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    private void Complete(CManualInspectionResultBrowserChoice choice)
    {
        _choice = choice;
        DialogResult = true;
    }
}
