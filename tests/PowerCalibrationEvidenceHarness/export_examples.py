"""Copy labelled synthetic fixture outputs into short, stable example names."""
from pathlib import Path
import csv,hashlib,json,os,shutil

HERE=Path(__file__).resolve().parent
ARTIFACTS=HERE/'artifacts'
def physical(path):
    return Path('\\\\?\\'+str(path)) if os.name=='nt' else path
report=json.loads((ARTIFACTS/'harness-evidence-final.json').read_text(encoding='utf-8'))
evidence=json.loads((ARTIFACTS/'synthetic-measurements.json').read_text(encoding='utf-8'))
outputs=next(x['outputs'] for x in evidence if x['caseName']=='all-evidence-csv-outputs')
examples=ARTIFACTS/'examples';examples.mkdir(exist_ok=True)
items=[]
for name in ['decreasing-secant','upper-clamp','flat','actual-demonstration-session']:
    entry=next(x for x in outputs if x['caseName']==name)
    for key,suffix in [('summaryCsv','summary'),('evidenceCsv','evidence')]:
        source=Path(entry[key]);assert source.is_relative_to((ARTIFACTS/'synthetic-fixtures').resolve())
        target=examples/(name+'_'+suffix+'.csv');shutil.copyfile(physical(source),physical(target))
        with physical(target).open(encoding='utf-8-sig',newline='') as stream:rows=list(csv.reader(stream))
        items.append({'caseName':name,'kind':suffix,'path':target.relative_to(HERE).as_posix(),'columns':len(rows[0]),'dataRows':len(rows)-1,'sha256':hashlib.sha256(physical(target).read_bytes()).hexdigest(),'syntheticOnly':True})
simulation=next(x for x in evidence if x['caseName']=='actual-demonstration-output')
source=Path(simulation['simulationTable']);assert source.is_relative_to((ARTIFACTS/'synthetic-fixtures').resolve())
target=examples/'actual-demonstration-session_HEAD01.csv';shutil.copyfile(physical(source),physical(target))
items.append({'caseName':'actual-demonstration-session','kind':'simulation_table','path':target.relative_to(HERE).as_posix(),'sha256':hashlib.sha256(physical(target).read_bytes()).hexdigest(),'realFixtureTableSha256Unchanged':simulation['realSha256Unchanged'],'syntheticOnly':True})
index={'workVersion':'12.7.1','passed':report['passed'],'testsRun':report['testsRun'],'assertions':report['assertions'],'vendorLoadAttempts':report['vendorLoadAttempts'],'evidenceCsvColumns':report['evidenceCsvColumns'],'summaryCsvColumns':20,'allFixtureRuns':len(outputs),'evidenceRows':sum(x['evidenceRows'] for x in outputs),'artifacts':items,'limitations':['Synthetic sessions/fixture CSV only; not machine records or real calibration approval.','Equipment Run transaction factory is blocked; report/Recipe/release lifecycle is covered by separate parent production review.','Summary CSV and detailed evidence CSV are separate writes, not a jointly atomic file pair.']}
(ARTIFACTS/'artifact-index.json').write_text(json.dumps(index,ensure_ascii=False,indent=2)+'\n',encoding='utf-8',newline='\n')
print(json.dumps({key:index[key] for key in ['passed','testsRun','assertions','evidenceCsvColumns','allFixtureRuns','evidenceRows','vendorLoadAttempts']},ensure_ascii=True))
