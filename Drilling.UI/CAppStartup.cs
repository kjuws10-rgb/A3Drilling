using Drilling.Common.Log;
using System.IO;
using System.Text;
using System.Diagnostics;
using Drilling.Common.Interface;
using Drilling.Common.Managers;
using Drilling.File.JHMI;
using Drilling.File.Product;
using Drilling.File.ReviewResult;
using Drilling.File.ReviewOffset;
using Drilling.File.Script;

namespace Drilling.UI;
public static class CAppStartup
{
    private const string EnvironmentRootVariable = "A3_LD_ENV_ROOT";

    internal static CRootView CreateMainViewModel(string configRoot)
        => CreateRoot(configRoot, null);

    internal static CRootView CreateRoot(string configRoot, CStartupProgress? startup)
    {
        startup?.Begin(EN_STARTUP_STAGE.Managers, "설정과 장비 정보를 읽고 있습니다.");
        var settingFile = new CSettingFile(configRoot);
        var configFiles = new CConfigStructureFile(configRoot);
        var automationScriptFile = new CAutomation1ScriptFile(GetScriptDirectory(configRoot, settingFile));
        var manager = new CManager(
            configRoot, 
            new CJhmiRecipeFile(configRoot), 
            settingFile, 
            new CManualScanFile(configRoot), 
            new CInterfaceFile(configRoot), 
            new CBETFile(configRoot), 
            new CMotorFile(configRoot), 
            new CMelsecMapFile(configRoot), 
            new CProductFile(configRoot), 
            new CReviewResultFile(configRoot), 
            new CReviewOffsetFile(configRoot), 
            new CLogManager(configRoot), 
            automationScriptFile, 
            configStructureFile: configFiles,
            alarmListFile: new CAlarmListFile(configRoot)
        );
        CUiLogService.Configure(manager.Log());
        var lastLoggedStartupOrder = WriteManagerStartupStatus(manager, "MANAGER_STARTUP_SEQUENCE", 0);
        // @검증 [시작] 필수 설정 검증 및 로드 실패는 장비의 연결 상태와 별개로 처리한다.
        var invalid = configFiles.LastValidation.Where(file => file.Required && !file.IsValid).ToArray();
        if (invalid.Length > 0)
            throw new InvalidDataException($"필수 설정을 확인해 주세요.\n{configRoot}\n\n" +
                string.Join("\n", invalid.Select(file => !file.Exists
                    ? $"• {Path.GetFileName(file.Path)} — 파일을 찾을 수 없습니다."
                    : $"• {Path.GetFileName(file.Path)} — 형식 또는 읽기 오류\n  {file.Message}")));
        var failures = manager.StartupSteps.Where(s => s.Result == EN_MANAGER_STARTUP_RESULT.Failed).ToArray();
        if (failures.Length > 0)
            throw new InvalidDataException("필수 설정 또는 초기 데이터를 불러오지 못했습니다.\n" +
                string.Join("\n", failures.Select(s => $"• {s.StepName}  {s.Message}")));
        string StartupIssues(int afterOrder) => string.Join(", ", manager.StartupSteps
            .Where(s => s.Order > afterOrder && s.Result != EN_MANAGER_STARTUP_RESULT.Ready)
            .Select(s => s.StepName).Distinct());
        var managerIssues = StartupIssues(0);
        startup?.Complete(EN_STARTUP_STAGE.Managers, managerIssues, managerIssues.Length > 0);
        startup?.Begin(EN_STARTUP_STAGE.Devices, "백그라운드에서 장비 초기화를 시작합니다.");
        async Task InitializeDevices()
        {
            var timer = Stopwatch.StartNew();
            string result = "FAILED";
            try
            {
                await manager.Initialize();
                var issues = StartupIssues(lastLoggedStartupOrder);
                // @통신 [시작] Listen 중인 서버의 접속 대기와 자동 연결 대상의 실제 OFFLINE을 구분한다.
                var offline = manager.Interface().GetInterfaceCommunicationList()
                    .Where(x => x.AutoConnection && !x.IsSimulation && x.ConnectionState == EN_COMM_STATE.Offline)
                    .ToArray();
                foreach (var device in offline)
                    CProgramOpenLog.Write("STARTUP_OFFLINE", $"{device.NickName} {device.InstanceKey} {device.LastError}");
                result = issues.Length > 0 ? $"WARNING Steps={issues}" : offline.Length > 0 ? "OFFLINE" : "OK";
            }
            catch (Exception exception)
            {
                CProgramOpenLog.Write("MANAGER_INITIALIZE_FAILED", exception);
            }
            finally
            {
                CProgramOpenLog.Write("BACKGROUND_DEVICE_INIT", $"Result={result} DurationMs={timer.ElapsedMilliseconds} Blocking=False");
                WriteManagerStartupStatus(manager, "MANAGER_INITIALIZE_SEQUENCE", lastLoggedStartupOrder);
            }
        }

        // @통신 [시작] Main 진입은 연결 성공 여부와 무관하다. 실제 통신 소요 시간은 별도 기록한다.
        _ = Task.Run(InitializeDevices);
        startup?.Complete(EN_STARTUP_STAGE.Devices, "장비 초기화를 백그라운드에서 시작했습니다.");
        startup?.Begin(EN_STARTUP_STAGE.Menus, "메뉴와 화면 조작 항목을 생성하고 있습니다.");
        var rootView = new CRootView(
            manager, 
            manager.Station(), 
            manager.Interface(), 
            manager.Motion(), 
            manager.Alarm(), 
            manager.InterLock(), 
            manager.ManualScanFile(), 
            manager.Recipe(), 
            manager.Setting(), 
            manager.Product(), 
            manager.Review(), 
            automationScriptFile,
            startup
        );
        manager.StartBackgroundMonitoring();
        return rootView;
    }

    private static int WriteManagerStartupStatus(CManager manager, string title, int afterOrder)
    {
        var status = manager.ConfigStatus();
        bool ShouldIncludeItem(global::Drilling.Common.Managers.ST_MANAGER_STARTUP_STEP step)
        {
            return step.Order > afterOrder;
        }

        int SelectOrder(global::Drilling.Common.Managers.ST_MANAGER_STARTUP_STEP step)
        {
            return step.Order;
        }

        var steps = status.StartupSteps.Where(ShouldIncludeItem).OrderBy(SelectOrder).ToArray();
        var builder = new StringBuilder();
        builder.AppendLine($"ConfigRoot={status.ConfigRoot}");
        builder.AppendLine($"InterfaceCount={status.InterfaceCount}");
        builder.AppendLine($"MotorCount={status.MotorCount}");
        builder.AppendLine($"MelsecMapCount={status.MelsecMapCount}");
        builder.AppendLine($"ActiveProductLoaded={status.ActiveProductLoaded}");
        if (steps.Length == 0)
        {
            builder.AppendLine("No additional manager startup step.");
        }
        else
        {
            foreach (var step in steps)
            {
                builder.AppendLine($"{step.Order:00} | {step.Result} | {step.StepName} | {step.Message}");
            }
        }

        if (status.StartupMessages.Count > 0)
        {
            builder.AppendLine("StartupMessages:");
            foreach (var message in status.StartupMessages)
            {
                builder.AppendLine($"- {message}");
            }
        }

        CProgramOpenLog.Write(title, builder.ToString().TrimEnd());
        int SelectOrder2(global::Drilling.Common.Managers.ST_MANAGER_STARTUP_STEP step)
        {
            return step.Order;
        }

        return status.StartupSteps.Count == 0 ? afterOrder : status.StartupSteps.Max(SelectOrder2);
    }

    internal static string GetConfigRoot()
    {
        var configuredRoot = Environment.GetEnvironmentVariable(EnvironmentRootVariable)?.Trim();
        if (!string.IsNullOrEmpty(configuredRoot))
        {
            if (!Path.IsPathFullyQualified(configuredRoot))
            {
                throw new InvalidOperationException($"{EnvironmentRootVariable} must be an absolute path: {configuredRoot}");
            }

            var configRoot = Path.Combine(Path.GetFullPath(configuredRoot), "Config");
            CProgramOpenLog.UseConfigRoot(configRoot);
            var settingFile = Path.Combine(configRoot, "JHMI_SETTING.csv");
            if (!System.IO.File.Exists(settingFile))
            {
                throw new FileNotFoundException($"필수 설정 파일을 찾을 수 없습니다.\n{settingFile}", settingFile);
            }

            return configRoot;
        }

        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (System.IO.File.Exists(Path.Combine(directory.FullName, "Drilling.sln")))
            {
                return Path.Combine(directory.FullName, "Config");
            }

            directory = directory.Parent;
        }

        return Path.Combine(Environment.CurrentDirectory, "Config");
    }

    private static string GetScriptDirectory(string configRoot, CSettingFile settingFile)
    {
        var projectRoot = Directory.GetParent(configRoot)?.FullName ?? configRoot;
        bool MatchesItem(global::Drilling.Common.Managers.ST_SYSTEM_PARAMETER parameter)
        {
            return parameter.Key.Equals("LocalScriptPath", StringComparison.OrdinalIgnoreCase) || parameter.Name.Equals("LocalScriptPath", StringComparison.OrdinalIgnoreCase);
        }

        var scriptPath = settingFile.Load(EN_SETTING_TAB.Option).FirstOrDefault(MatchesItem)?.Value;
        if (string.IsNullOrWhiteSpace(scriptPath))
        {
            scriptPath = Path.Combine("Data", "Script");
        }

        return Path.IsPathRooted(scriptPath) ? Path.GetFullPath(scriptPath) : Path.GetFullPath(Path.Combine(projectRoot, scriptPath));
    }
}
