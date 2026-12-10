"""Project only exact pure Monitor math and DTOs; normalize BOM/EOL, never UI code."""
from pathlib import Path
import hashlib,json,subprocess

HERE=Path(__file__).resolve().parent
ROOT=HERE.parent.parent
BASE='9864b096b93ac57652014d5b64393d6f3bd50097'
UI='Drilling.UI/Menu/Menus/CMenuMonitor.cs'
normalize=lambda text:'\n'.join(line.rstrip(' \t') for line in text.replace('\r\n','\n').replace('\r','\n').split('\n'))
sha=lambda raw:hashlib.sha256(raw).hexdigest()
def block(text,start,end):
    a=text.index(start);b=text.index(end,a);return text[a:b]
raw=(ROOT/UI).read_bytes();text=raw.decode('utf-8-sig')
baseline=subprocess.check_output(['git','--no-optional-locks','-C',str(ROOT),'show',BASE+':'+UI]).decode('utf-8-sig')
math=block(text,'        private static double SelectNextPowerMeterTuneAtt(','        private static IReadOnlyList<ST_POWER_METER_TUNE_PROFILE_ROW> CreatePowerMeterTuneProfileRows(')
old=block(baseline,'        private static double SelectNextPowerMeterTuneAtt(','        private static IReadOnlyList<ST_POWER_METER_TUNE_PROFILE_ROW> CreatePowerMeterTuneProfileRows(')
assert normalize(math)==normalize(old),'Monitor calculation changed from baseline; review before using this projection'
settings=block(text,'        private sealed record ST_POWER_METER_TUNE_SETTINGS(','        private sealed record ST_POWER_METER_GRAPH_DATA(')
sample=next(line for line in text.splitlines() if line.strip().startswith('public sealed record ST_POWER_METER_TUNE_SAMPLE('))+'\n'
interface_path='Drilling.Common/Interface/CInterfaceManager.cs';interface_raw=(ROOT/interface_path).read_bytes();interface=interface_raw.decode('utf-8-sig')
snapshot=block(interface,'    public sealed record ST_ATTENUATOR_STATUS_SNAPSHOT(','    /// <summary>Owns the shared ATT pollers.')
status_path='Drilling.Common/Interface/Serial/CConex_AGP.cs';status_raw=(ROOT/status_path).read_bytes();status_text=status_raw.decode('utf-8-sig')
start=status_text.index('public enum EN_CONEX_AGP_ERROR');end=status_text.index(');',status_text.index('public sealed record ST_ATTENUATOR_STATUS(',start))+2
status=status_text[start:end]+'\n'
generated=normalize('// Exact pure calculation/DTO projection from production; BOM/EOL normalization only.\n#nullable enable\nusing System.Diagnostics;\nusing System.Globalization;\nusing Drilling.Common.Interface;\nnamespace Drilling.Common.Interface\n{\n'+status+snapshot+'}\nnamespace Drilling.UI.Menu.Menus\n{\npublic sealed partial class CMenuMonitor\n{\n'+settings+math+'}\n'+sample+'}\n')
(HERE/'MonitorPureProjection.g.cs').write_text(generated,encoding='utf-8',newline='\n')
report={'baselineCommit':BASE,'sourceFiles':[{'path':UI,'sha256':sha(raw)},{'path':interface_path,'sha256':sha(interface_raw)},{'path':status_path,'sha256':sha(status_raw)}],
    'calculationNormalizedSha256':sha(normalize(math).encode()),'baselineCalculationNormalizedSha256':sha(normalize(old).encode()),'calculationIdenticalToBaseline':True,
    'projectionSha256':sha(generated.encode()),'normalization':'UTF8 BOM removed; physical CRLF/CR -> LF; trailing SP/Tab trimmed. No member tokens/visibility changed.',
    'scope':'Exact existing Monitor selection/bracket/direction/visited/normalization functions and settings/read-result/sample/ATT snapshot DTOs only. No WPF, interface transport, device query or control operation method projected.'}
(HERE/'monitor-projection.json').write_text(json.dumps(report,ensure_ascii=False,indent=2)+'\n',encoding='utf-8',newline='\n')
print(json.dumps(report,ensure_ascii=True))
