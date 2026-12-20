using Drilling.Common.Alarm;
using Drilling.File.Parser;

namespace Drilling.File.JHMI;

public sealed class CAlarmListFile(string configRoot) : CAlarmListFileBase
{
    public string FilePath { get; } = Path.Combine(configRoot, "JHMI_ALARMLIST.csv");

    public override IReadOnlyList<ST_ALARM_DEFINITION> Load()
    {
        const string table = "JHMI_ALARMLIST";
        string[] headers = ["CODE", "GROUP", "ID", "LEVEL", "CAUSE", "SOLUTION", "CIM_ADRESS"];
        CCsvParser.ValidateRequiredHeaders(FilePath, table, headers.Select(header => new[] { header }));
        var codes = new HashSet<int>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<ST_ALARM_DEFINITION>();
        foreach (var (row, index) in CCsvParser.Read(FilePath).Select((row, index) => (row, index)))
        {
            var line = index + 2;
            var code = CCsvParser.ReadRequiredInt(CCsvParser.Get(row, "CODE"), table, line, "CODE");
            var id = CCsvParser.RequireText(row, table, line, "ID");
            var level = CCsvParser.RequireText(row, table, line, "LEVEL").ToUpperInvariant();
            if (!codes.Add(code)) throw new InvalidDataException($"{table}: {line}행 CODE {code}가 중복되었습니다.");
            if (!ids.Add(id)) throw new InvalidDataException($"{table}: {line}행 ID {id}가 중복되었습니다.");
            if (level is not ("HEAVY" or "LIGHT"))
                throw new InvalidDataException($"{table}: {line}행 LEVEL은 HEAVY 또는 LIGHT여야 합니다.");
            result.Add(new(code, CCsvParser.Get(row, "GROUP"), id, level,
                CCsvParser.Get(row, "CAUSE"), CCsvParser.Get(row, "SOLUTION"), CCsvParser.Get(row, "CIM_ADRESS")));
        }
        // @파일 [OPTIC] 기존 알람 목록에서 미사용 번호만 보완한다. 현장 정의를 덮어쓰지 않는다.
        if (result.Count > 0 && !codes.Contains(1319) && !ids.Contains("OPTIC_ALIVE_TIMEOUT"))
            result.Add(new(1319, "OPTIC", "OPTIC_ALIVE_TIMEOUT", "LIGHT",
                "OPTIC ALIVE ALARM - W4000 동일값 10초 이상 수신",
                "Optic PC 통신과 W4000의 1초 ON/OFF 전환을 확인한 후 ALARM RESET 하십시오.", ""));
        if (result.Count > 0 && !codes.Contains(1320) && !ids.Contains("OPTIC_EQ_RUN_UNABLE"))
            result.Add(new(1320, "OPTIC", "OPTIC_EQ_RUN_UNABLE", "LIGHT",
                "OPTIC EQ RUN ABLE - AUTO 운전 허가 신호(W400A) 이상",
                "Optic PC의 W4000 ALIVE와 W400A 원시값 101을 확인한 후 ALARM RESET 및 AUTO 전환을 하십시오.", ""));
        return result.OrderBy(row => row.Code).ToArray();
    }
}
