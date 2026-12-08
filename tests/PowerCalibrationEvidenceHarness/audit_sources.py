"""Read-only final SHA/format audit of this harness and its compiled pure inputs."""
from pathlib import Path
import hashlib,json

HERE=Path(__file__).resolve().parent
ROOT=HERE.parent.parent
ARTIFACTS=HERE/'artifacts'
report=json.loads((ARTIFACTS/'harness-evidence-final.json').read_text(encoding='utf-8'))
paths={'CPowerMeasureService.cs':'Drilling.Common/Interface/CPowerMeasureService.cs','CPowerMeasureEvidence.cs':'Drilling.Common/Interface/CPowerMeasureEvidence.cs','CPowerTableFile.cs':'Drilling.File/PowerTable/CPowerTableFile.cs','CCsvParser.cs':'Drilling.File/Parser/CCsvParser.cs','LegacyPowerCorrection.g.cs':'tests/PowerCalibrationEvidenceHarness/LegacyPowerCorrection.g.cs'}
checks=[]
for item in report['compiledSources']:
    relative=paths[item['name']];sha=hashlib.sha256((ROOT/relative).read_bytes()).hexdigest()
    checks.append({'path':relative,'compiledSha256':item['sha256'],'currentSha256':sha,'passed':sha==item['sha256']})
result={'workVersion':'12.7.1','passed':all(item['passed'] for item in checks),'checks':checks,'scope':'Read-only current-byte SHA comparison to final compiler-PDB-validated inputs. No production source edits or rebuild.'}
(ARTIFACTS/'post-run-source-unchanged.json').write_text(json.dumps(result,ensure_ascii=False,indent=2)+'\n',encoding='utf-8',newline='\n')
files=[p for p in HERE.iterdir() if p.is_file()]
issues=[]
for p in files:
    if p.suffix in {'.cs','.csproj','.py','.md','.json','.config'} or p.name=='.gitignore':
        for line_no,line in enumerate(p.read_bytes().decode('utf-8-sig').splitlines(),1):
            if line.rstrip(' \t')!=line:issues.append({'file':p.name,'line':line_no,'issue':'trailing-whitespace'})
audit={'passed':not issues,'workVersion':'12.7.1','scope':'Top-level task-owned harness source files only; no product edits or staging operations.','files':[{'path':p.name,'sha256':hashlib.sha256(p.read_bytes()).hexdigest(),'bytes':p.stat().st_size} for p in sorted(files)],'issues':issues}
(ARTIFACTS/'harness-source-audit.json').write_text(json.dumps(audit,ensure_ascii=False,indent=2)+'\n',encoding='utf-8',newline='\n')
print(json.dumps({'compiledInputsUnchanged':result['passed'],'compiledSources':checks,'harnessSourceFiles':len(files),'formatPassed':audit['passed'],'finalReportSha256':hashlib.sha256((ARTIFACTS/'harness-evidence-final.json').read_bytes()).hexdigest()},ensure_ascii=True))
raise SystemExit(0 if result['passed'] and audit['passed'] else 1)
