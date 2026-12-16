"""Copy exact managed declarations and Review calculation methods; no hardware class is compiled."""
from pathlib import Path
import hashlib, json, re

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
OUT = HERE / "obj"
OUT.mkdir(exist_ok=True)
records = []

def declaration(path, marker):
    data = (ROOT / path).read_bytes()
    source = data.decode("utf-8-sig")
    start = source.index(marker)
    tokens = re.compile(r'@"(?:""|[^"])*"|"(?:\\.|[^"\\])*"|\'(?:\\.|[^\'\\])*\'|//[^\r\n]*|/\*[\s\S]*?\*/|[{};]')
    depth = 0
    opened = False
    for token in tokens.finditer(source, start):
        value = token.group()
        if value == "{":
            depth += 1
            opened = True
        elif value == "}":
            depth -= 1
            if opened and depth == 0:
                end = token.end()
                break
        elif value == ";" and not opened:
            end = token.end()
            break
    else:
        raise ValueError(f"Unclosed declaration: {path}: {marker}")
    block = source[start:end]
    records.append({"path": path, "marker": marker, "sourceSha256": hashlib.sha256(data).hexdigest(),
        "startLine": source.count("\n", 0, start) + 1, "endLine": source.count("\n", 0, end) + 1,
        "declarationSha256": hashlib.sha256(block.encode("utf-8")).hexdigest()})
    return block + "\n"

groups = {
    "Drilling.Common.Managers": {
        "Drilling.Common/Managers/CSettingManager.cs": ["public enum EN_SETTING_TAB", "public sealed record ST_SYSTEM_PARAMETER("],
        "Drilling.Common/Managers/CManager.cs": ["public enum EN_SYSTEM_MODE"],
        "Drilling.Common/Managers/CRecipeManager.cs": ["public enum EN_RECIPE_DATA_TYPE", "public sealed record ST_RECIPE_PARAMETER(", "public sealed record ST_RECIPE_HISTORY(", "public sealed record ST_RECIPE_DEFINITION("]},
    "Drilling.Common.Correction": {
        "Drilling.Common/Correction/CAlignInterpolation.cs": ["public sealed class CAlignInterpolation", "public sealed record ST_ALIGN_INTERPOLATION_KEY(", "public sealed record ST_ALIGN_INTERPOLATION_ROW(", "public readonly record struct ST_ALIGN_CORRECTION("]},
    "Drilling.Common.Station": {
        "Drilling.Common/Station/CStationManager.cs": ["public sealed record ST_HEAD_PROCESS_PLAN(", "public sealed record ST_PROCESS_MODEL(", "public sealed record ST_SCRIPT_BUILD_RESULT(", "public sealed record ST_HEAD_SCRIPT_RESULT(", "public enum EN_AEROTECH_PSO_MODE", "public enum EN_AEROTECH_MODE", "public enum EN_STATION_STATE", "public enum EN_STATION_SEQUENCE", "public abstract class CAutomation1ScriptBase", "public abstract class CAutomationScriptFileBase"],
        "Drilling.Common/Station/CStationProcess.cs": ["public sealed record ST_MANUAL_MOF_COMPLETION("]},
    "Drilling.Common.Automation": {
        "Drilling.Common/Automation/CAutomationManager.cs": ["public static class CMofReadiness"]},
    "Drilling.Common.Review": {
        "Drilling.Common/Review/CReviewManager.cs": ["public enum EN_VISION_FLIP_TYPE", "public readonly record struct ST_REVIEW_COORDINATE_OFFSET(", "internal interface IReviewPointListInfo", "internal readonly record struct ST_REVIEW_CELL_POINT_RANGE(", "internal interface IReviewCellPointSource", "public enum EN_REVIEW_POINT_STATE", "public sealed record ST_REVIEW_PLAN_POINT(", "public static class CReviewShotNameFormatter", "public sealed record ST_REVIEW_PLAN(", "public sealed record ST_REVIEW_CORRECTION_PLAN(", "public sealed record ST_REVIEW_OFFSET_ROW(", "public sealed record ST_REVIEW_OFFSET_FILE_DATA(", "internal sealed class CReviewRuntimePoints"],
        "Drilling.Common/Review/CReviewRulePlanBuilder.cs": ["public enum EN_REVIEW_CORRECTION_RULE", "public enum EN_REVIEW_CORRECTION_SCOPE", "public enum EN_REVIEW_REFERENCE_LINE"]}
}
text = ["// Exact production spans with namespace/import envelope only.\n#nullable enable\nusing System.Globalization;\nusing System.Runtime.CompilerServices;\nusing System.Collections;\nusing System.Collections.Immutable;\nusing System.Text.Json;\nusing Drilling.Common.Recipe;\nusing Drilling.Common.Managers;\nusing Drilling.Common.Station;\n"]
for namespace, files in groups.items():
    text.append("namespace " + namespace + " {\n")
    for path, markers in files.items():
        for marker in markers:
            text.append(declaration(path, marker))
    if namespace == "Drilling.Common.Review":
        text.append("public static class CReviewManager {\n")
        for marker in ["public static ST_REVIEW_PLAN ApplyShiftOffset(", "private static void ValidateShiftOffset(", "private static ST_REVIEW_COORDINATE_OFFSET CalculateReviewTarget(", "private static ST_REVIEW_COORDINATE_OFFSET RotateLocalOffset("]:
            text.append(declaration("Drilling.Common/Review/CReviewManager.cs", marker))
        text.append("}\n")
    text.append("}\n")
text.append("""
namespace ManualShiftOffset.Tests {
public static class CRecipeConfirmDialog {
    public static Func<string,string,bool> Confirm { get; set; } = (_,_) => true;
    public static Action<string,string>? Warning { get; set; }
    public static bool ShowConfirmation(string title, string message) => Confirm(title,message);
    public static void ShowWarning(string title, string message) => Warning?.Invoke(title,message);
}
public sealed class RootFinishProjection {
    private readonly Drilling.Common.Recipe.CManualShiftOffsetState _manualShiftOffsets;
    private readonly ProofPort _stationManager = new();
    public sealed class ProofPort {
        public Drilling.Common.Station.ST_MANUAL_MOF_COMPLETION? LastCompletedManualMof { get; set; }
        public Action<CancellationToken>? OnStart { get; set; }
        public int Starts { get; private set; }
        public void Start(CancellationToken token) { Starts++; OnStart?.Invoke(token); }
    }
    private sealed class RecipePort {
        public IReadOnlyList<ST_RECIPE_DEFINITION> Recipes { get; set; } = [new("A","A",[],[])];
        public Task<IReadOnlyList<ST_RECIPE_DEFINITION>> LoadRecipes() => Task.FromResult(Recipes);
    }
    private readonly RecipePort _recipeManager = new();
    private string _selectedRecipeId = "A";
    private bool _isShiftOffsetRelative;
    private bool _isAutoSequenceInitializing = false;
    private EN_SYSTEM_MODE _operationMode = EN_SYSTEM_MODE.Manual;
    private EN_AUTO_CYCLE_STATE _autoCycleState = EN_AUTO_CYCLE_STATE.Ready;
    private CancellationTokenSource? _autoCycleCts;
    private TaskCompletionSource<bool>? _autoCycleCompletion;
    public RootFinishProjection(Drilling.Common.Recipe.CManualShiftOffsetState state) {
        _manualShiftOffsets = state; CRecipeConfirmDialog.Confirm = (_,_) => true; CRecipeConfirmDialog.Warning = (_,m) => Warnings.Add(m);
    }
    public Drilling.Common.Station.ST_MANUAL_MOF_COMPLETION? Proof { get => _stationManager.LastCompletedManualMof; set => _stationManager.LastCompletedManualMof = value; }
    public Action? Notify { get; set; }
    private void NotifyManualShiftOffset() => Notify?.Invoke();
    public void Finish(Drilling.Common.Recipe.ST_MANUAL_SHIFT_OFFSET_RUN run, bool completed) => FinishManualShiftOffset(run, completed);
    public Task Start() => StartCycle();
    public string ShiftOffsetX { get; set; } = "0";
    public string ShiftOffsetY { get; set; } = "0";
    public bool Relative { get => _isShiftOffsetRelative; set => _isShiftOffsetRelative = value; }
    public bool Manual { get => _operationMode == EN_SYSTEM_MODE.Manual; set => _operationMode = value ? EN_SYSTEM_MODE.Manual : EN_SYSTEM_MODE.Auto; }
    public string SelectedRecipe { get => _selectedRecipeId; set { _selectedRecipeId=value; _recipeManager.Recipes=[new(value,value,[],[])]; } }
    public string StatusMessage { get; set; } = "";
    public List<string> Warnings { get; } = [];
    public Func<string,string,bool> Confirm { set => CRecipeConfirmDialog.Confirm=value; }
    public Func<bool> HeavyAllowed { get; set; } = () => true;
    public Func<bool> OwnerAllowed { get; set; } = () => true;
    public Func<Task>? InitialHook { get; set; }
    public Func<ST_MANUAL_SHIFT_OFFSET_RUN,Task>? PrepareHook { get; set; }
    public Func<Task>? RefreshHook { get; set; }
    public Action<CancellationToken>? OnStart { set => _stationManager.OnStart=value; }
    public int Starts => _stationManager.Starts;
    public ST_MANUAL_SHIFT_OFFSET_RUN? PreparedRun { get; private set; }
    public sealed record FinalStatus(EN_STATION_STATE State, EN_STATION_SEQUENCE SequenceState, string LastMessage = "");
    public FinalStatus Final { get; set; } = new(EN_STATION_STATE.Complete,EN_STATION_SEQUENCE.Complete);
    public Action? BeforeFinal { get; set; }
    public string? ValidationIssue { get; set; }
    public void StopToken() => _autoCycleCts?.Cancel();
    private bool CheckHeavyAlarmForOperation(string action) => HeavyAllowed();
    private bool CheckStageMotionOwnership(Action<string,string> warn,string action) => OwnerAllowed();
    private Task WaitForInitialProcessModelPreparation(CancellationToken token) { token.ThrowIfCancellationRequested(); return InitialHook?.Invoke() ?? Task.CompletedTask; }
    private ST_RECIPE_DEFINITION? FindSelectedRecipe(IReadOnlyList<ST_RECIPE_DEFINITION> recipes) => recipes.FirstOrDefault(r=>r.Id.Equals(_selectedRecipeId,StringComparison.OrdinalIgnoreCase));
    private string GetSelectedRecipeFileText() => _selectedRecipeId+".csv";
    private void SetAutoCycleState(EN_AUTO_CYCLE_STATE state) => _autoCycleState=state;
    private Task PrepareInitialProcess(bool applyShiftOffset=false,CancellationToken cancellationToken=default,ST_MANUAL_SHIFT_OFFSET_RUN? shiftRun=null) {
        cancellationToken.ThrowIfCancellationRequested(); PreparedRun=shiftRun;
        return PrepareHook?.Invoke(shiftRun ?? throw new InvalidOperationException("Expected frozen request")) ?? Task.CompletedTask;
    }
    private Task<FinalStatus> WaitForStationCycleFinished(CancellationToken token) { BeforeFinal?.Invoke(); return Task.FromResult(Final); }
    private bool IsSimulationEnvironment => true;
    private Task RefreshCurrentScreen() => RefreshHook?.Invoke() ?? Task.CompletedTask;
    private IReadOnlyDictionary<string,string> CreateShiftOffsetPreviewParameters(ST_RECIPE_DEFINITION recipe) => new Dictionary<string,string>();
    private string? ValidateShiftOffsetApply(IReadOnlyDictionary<string,string> parameters,double x,double y) => ValidationIssue;
""")
for marker in ["private enum EN_AUTO_CYCLE_STATE", "private bool CanStartAutoCycle(", "private bool IsManualStartEligible(", "private static double ReadShiftOffsetValue(", "private ST_MANUAL_SHIFT_OFFSET_RUN BeginManualShiftOffset(", "private void FinishManualShiftOffset(", "private static string DescribeManualShiftOffset(", "private async Task StartCycle(", "private async Task RunConfirmedCycle("]:
    text.append(declaration("Drilling.UI/CRootView.cs", marker))
text.append("}\n}\n")
text.append("""
namespace ManualShiftOffset.Tests {
public sealed class StationShiftProjection {
    private readonly SettingsPort _settingManager = new();
    private readonly object _sequenceLock = new();
    private ST_MANUAL_MOF_COMPLETION? _lastCompletedManualMof;
    private string? _manualMofCompletionPath;
    public sealed class SettingsPort {
        public IReadOnlyList<ST_SYSTEM_PARAMETER> Option { get; set; } = [];
        public IReadOnlyList<ST_SYSTEM_PARAMETER> Motor { get; set; } = [];
        public IReadOnlyList<ST_SYSTEM_PARAMETER> LoadSection(EN_SETTING_TAB section, CancellationToken token) {
            token.ThrowIfCancellationRequested(); return section == EN_SETTING_TAB.Option ? Option : Motor;
        }
    }
    public SettingsPort Settings => _settingManager;
    public Action<string, IDictionary<string,string>, CancellationToken>? MergeReview { get; set; }
    private void MergeLatestReviewOffsets(string recipe, IDictionary<string,string> values, CancellationToken token) => MergeReview?.Invoke(recipe, values, token);
    public IReadOnlyDictionary<string,string> Build(string recipe, IReadOnlyDictionary<string,string> values, CancellationToken token = default) => BuildRuntimeParameters(recipe, values, token);
    public string? HistoryPath { get => _manualMofCompletionPath; set => _manualMofCompletionPath = value; }
    public ST_MANUAL_MOF_COMPLETION? Proof => _lastCompletedManualMof;
    public Action<string>? Log { get; set; }
    private void AddProcessLog(string level, string source, string message) => Log?.Invoke(message);
    public void Record(ST_PROCESS_MODEL model) => RecordCompletedManualShift(model);
    public void Store(ST_MANUAL_MOF_COMPLETION proof) => StoreManualShiftCompletion(proof);
    public static ST_MANUAL_MOF_COMPLETION? Load(string path) => LoadManualMofCompletion(path);
""")
for marker in ["private IReadOnlyDictionary<string, string> BuildRuntimeParameters(", "private static double ReadManualMofShiftOffset(", "private static ST_MANUAL_MOF_COMPLETION CreateManualShiftCompletion(", "private void RecordCompletedManualShift(", "private void StoreManualShiftCompletion(", "private static ST_MANUAL_MOF_COMPLETION? LoadManualMofCompletion(", "private static void SaveManualMofCompletion("]:
    text.append(declaration("Drilling.Common/Station/CStationProcess.cs", marker))
text.append("}\n}\n")
text.append("namespace ManualShiftOffset.Tests { public static class ManualBackendProjection {\n")
text.append("public static (ST_MANUAL_MOF_COMPLETION? Completion, bool Ambiguous) Resolve(string selected, string? product, DateTimeOffset? created, ST_MANUAL_MOF_COMPLETION? completion) => ResolveCompletion(selected,product,created,completion);\n")
text.append(declaration("Drilling.UI/Menu/Menus/CManualInspectionBackend.cs", "private static (ST_MANUAL_MOF_COMPLETION? Completion, bool Ambiguous) ResolveCompletion("))
text.append("}\n}\n")
generated = "".join(text)
path = OUT / "ProductionProjections.g.cs"
if not path.exists() or path.read_bytes().decode("utf-8") != generated:
    path.write_text(generated, encoding="utf-8", newline="")
(OUT / "production-projection.json").write_text(json.dumps({"scope": "Exact production managed declarations and static Review calculation bodies; namespace/import wrapper only. No Root/Station/device manager is constructed.", "declarations": records,
    "generatedSha256": hashlib.sha256(path.read_bytes()).hexdigest()}, ensure_ascii=False, indent=2), encoding="utf-8")
