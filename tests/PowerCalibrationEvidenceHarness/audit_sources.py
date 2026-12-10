"""Read-only current input SHA checks against this run's compiler PDB evidence."""
from pathlib import Path
import hashlib,json,subprocess,sys
HERE=Path(__file__).resolve().parent
ROOT=HERE.parent.parent
VALIDATION=ROOT.parent/'validation'
report_path=Path(sys.argv[1]) if len(sys.argv)>1 else VALIDATION/'harness-final.json'
report=json.loads(report_path.read_text(encoding='utf-8'));assert report['workVersion']=='12.11.0' and report['passed']
paths={'CPowerMeasureService.cs':'Drilling.Common/Interface/CPowerMeasureService.cs','CPowerMeasureEvidence.cs':'Drilling.Common/Interface/CPowerMeasureEvidence.cs','CPowerMeasureReport.cs':'Drilling.Common/Interface/CPowerMeasureReport.cs','CPowerTableFile.cs':'Drilling.File/PowerTable/CPowerTableFile.cs','CPowerUnifiedLogFile.cs':'Drilling.File/PowerTable/CPowerUnifiedLogFile.cs','CCsvParser.cs':'Drilling.File/Parser/CCsvParser.cs','CMenuMonitor.PowerLogging.cs':'Drilling.UI/Menu/Menus/CMenuMonitor.PowerLogging.cs','LegacyPowerCorrection.g.cs':'tests/PowerCalibrationEvidenceHarness/LegacyPowerCorrection.g.cs','MonitorPureProjection.g.cs':'tests/PowerCalibrationEvidenceHarness/MonitorPureProjection.g.cs','LegacyVerboseWriter.g.cs':'tests/PowerCalibrationEvidenceHarness/LegacyVerboseWriter.g.cs'}
checks=[]
assert {item['name'] for item in report['compiledSources']}==set(paths)
for item in report['compiledSources']:
    relative=paths[item['name']];current=hashlib.sha256((ROOT/relative).read_bytes()).hexdigest();checks.append({'path':relative,'compiledSha256':item['sha256'],'currentSha256':current,'passed':current==item['sha256']})
monitor=json.loads((HERE/'monitor-projection.json').read_text(encoding='utf-8'))
for item in monitor['sourceFiles']:
    current=hashlib.sha256((ROOT/item['path']).read_bytes()).hexdigest();checks.append({'path':item['path'],'projectionSourceSha256':item['sha256'],'currentSha256':current,'passed':current==item['sha256']})
baseline=json.loads((HERE/'verbose-baseline-projection.json').read_text(encoding='utf-8'))
for item in baseline['sourceFiles']:
    raw=subprocess.check_output(['git','--no-optional-locks','-C',str(ROOT),'show',baseline['baselineCommit']+':'+item['path']])
    current=hashlib.sha256(raw).hexdigest();checks.append({'baselineCommit':baseline['baselineCommit'],'path':item['path'],'provenanceSha256':item['sha256'],'gitBlobSha256':current,'passed':current==item['sha256']})
current=hashlib.sha256((HERE/'LegacyVerboseWriter.g.cs').read_bytes()).hexdigest()
checks.append({'path':'tests/PowerCalibrationEvidenceHarness/LegacyVerboseWriter.g.cs','provenanceSha256':baseline['projectionSha256'],'currentSha256':current,'passed':current==baseline['projectionSha256']})
result={'workVersion':'12.11.0','passed':all(item['passed'] for item in checks),'checks':checks,'scope':'Current byte SHA versus compiler PDB and exact normalized Monitor projection inputs; previous writer provenance versus pinned Git blobs. No source write or rebuild.'}
VALIDATION.mkdir(exist_ok=True)
(VALIDATION/'post-run-source-unchanged.json').write_text(json.dumps(result,ensure_ascii=False,indent=2)+'\n',encoding='utf-8',newline='\n')
files=[p for p in HERE.iterdir() if p.is_file()];issues=[]
for p in files:
    if p.suffix in {'.cs','.csproj','.py','.md','.json','.config'} or p.name=='.gitignore':
        for line_no,line in enumerate(p.read_bytes().decode('utf-8-sig').splitlines(),1):
            if line.rstrip(' \t')!=line:issues.append({'file':p.name,'line':line_no,'issue':'trailing-whitespace'})
audit={'passed':not issues,'workVersion':'12.11.0','scope':'Task-owned top-level harness sources only.','files':[{'path':p.name,'sha256':hashlib.sha256(p.read_bytes()).hexdigest(),'bytes':p.stat().st_size} for p in sorted(files)],'issues':issues}
(VALIDATION/'harness-source-audit.json').write_text(json.dumps(audit,ensure_ascii=False,indent=2)+'\n',encoding='utf-8',newline='\n')
print(json.dumps({'compiledInputsUnchanged':result['passed'],'inputChecks':len(checks),'sourceFiles':len(files),'formatPassed':audit['passed'],'issues':issues,'finalReportSha256':hashlib.sha256(report_path.read_bytes()).hexdigest()},ensure_ascii=True))
raise SystemExit(0 if result['passed'] and audit['passed'] else 1)
