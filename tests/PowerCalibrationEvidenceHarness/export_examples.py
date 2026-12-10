"""Export the current unified synthetic log and calibration table only."""
from pathlib import Path
import collections,csv,hashlib,json,os,shutil,sys
HERE=Path(__file__).resolve().parent
ARTIFACTS=HERE/'artifacts'
VALIDATION=HERE.parent.parent.parent/'validation'
report_path=Path(sys.argv[1]) if len(sys.argv)>1 else VALIDATION/'harness-final.json'
def physical(path):return Path('\\\\?\\'+str(path)) if os.name=='nt' else path
report=json.loads(report_path.read_text(encoding='utf-8'))
assert report['passed'] and report['workVersion']=='12.9.1'
evidence=json.loads((ARTIFACTS/'synthetic-measurements.json').read_text(encoding='utf-8'))
shared=next(x for x in evidence if x['caseName']=='all-unified-csv-outputs')
monitor=next(x for x in evidence if x['caseName']=='actual-monitor-shared-output')
source=Path(shared['unifiedCsv']);assert str(source)==monitor['unifiedCsv']
assert source.is_relative_to((ARTIFACTS/'synthetic-fixtures').resolve())
examples=ARTIFACTS/'examples';examples.mkdir(exist_ok=True)
target=examples/'PowerCorrection.csv';shutil.copyfile(physical(source),physical(target))
with physical(target).open(encoding='utf-8-sig',newline='') as stream:
    reader=csv.DictReader(stream);headers=reader.fieldnames;rows=list(reader)
assert len(headers)==report['unifiedCsvColumns'] and all(None not in row and row['RunId'] for row in rows)
assert {'POWER_MEASURE_RUN','MONITOR_POWER_TUNE'}<=set(row['Source'] for row in rows)
assert set(row['RecordKind'] for row in rows)=={'EVIDENCE','RESULT','LIFECYCLE'}
items=[{'kind':'single_unified_power_log','path':target.relative_to(HERE).as_posix(),'columns':len(headers),'dataRows':len(rows),'sha256':hashlib.sha256(physical(target).read_bytes()).hexdigest(),'syntheticOnly':True}]
simulation=next(x for x in evidence if x['caseName']=='actual-demonstration-output')
table=Path(simulation['simulationTable']);assert table.is_relative_to((ARTIFACTS/'synthetic-fixtures').resolve())
target=examples/'Simulation_HEAD01.csv';shutil.copyfile(physical(table),physical(target))
items.append({'kind':'calibration_table_not_a_log','path':target.relative_to(HERE).as_posix(),'sha256':hashlib.sha256(physical(target).read_bytes()).hexdigest(),'realFixtureTableSha256Unchanged':simulation['realSha256Unchanged'],'syntheticOnly':True})
index={'workVersion':'12.9.1','passed':True,'testsRun':report['testsRun'],'assertions':report['assertions'],'vendorLoadAttempts':report['vendorLoadAttempts'],'evidenceCsvColumns':report['evidenceCsvColumns'],'unifiedCsvColumns':len(headers),'singleApplicationLogRelativePath':'Log/PowerMeasure/PowerCorrection.csv','exampleDataRows':len(rows),'exampleRunIds':len(set(row['RunId'] for row in rows)),'recordKinds':dict(collections.Counter(row['RecordKind'] for row in rows)),'sources':dict(collections.Counter(row['Source'] for row in rows)),'artifacts':items,'limitations':['Synthetic data and cached ATT objects only; no machine records or device control.','Monitor pure math/DTOs are exact normalized source projections; no WPF operation execution.','The equipment Run transaction is verified by separate parent RunHarness, not this blocked factory.','Mid-write disk failure rollback has static review only; this harness injects malformed-header and OS sharing-lock failures.']}
VALIDATION.mkdir(exist_ok=True)
(VALIDATION/'unified-artifact-index.json').write_text(json.dumps(index,ensure_ascii=False,indent=2)+'\n',encoding='utf-8',newline='\n')
print(json.dumps({key:index[key] for key in ['passed','testsRun','assertions','unifiedCsvColumns','exampleDataRows','exampleRunIds','recordKinds','sources']},ensure_ascii=True))
