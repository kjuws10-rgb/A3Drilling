"""Export one current synthetic TextLog/1 and the separate calibration-data CSV."""
from pathlib import Path
import collections,hashlib,json,os,re,shutil,sys
HERE=Path(__file__).resolve().parent
ARTIFACTS=HERE/'artifacts'
VALIDATION=HERE.parent.parent.parent/'validation'
report_path=Path(sys.argv[1]) if len(sys.argv)>1 else VALIDATION/'harness-final.json'
def physical(path):return Path('\\\\?\\'+str(path)) if os.name=='nt' else path
report=json.loads(report_path.read_text(encoding='utf-8'))
assert report['passed'] and report['workVersion']=='12.9.2' and report['format']=='TextLog/1'
evidence=json.loads((ARTIFACTS/'synthetic-measurements.json').read_text(encoding='utf-8'))
shared=next(x for x in evidence if x['caseName']=='all-unified-text-outputs')
monitor=next(x for x in evidence if x['caseName']=='actual-monitor-shared-output')
source=Path(shared['unifiedLog']);assert str(source)==monitor['unifiedLog']
assert source.is_relative_to((ARTIFACTS/'synthetic-fixtures').resolve())
examples=ARTIFACTS/'examples';examples.mkdir(exist_ok=True)
target=examples/'SyntheticPowerCorrection.log';shutil.copyfile(physical(source),physical(target))
raw=physical(target).read_bytes();text=raw.decode('utf-8');assert text.endswith('\r\n')
assert '\n' not in text.replace('\r\n','') and '\r' not in text.replace('\r\n','')
lines=text.split('\r\n')[:-1];assert lines[0]==report['textFormatHeader'] and lines.count(lines[0])==1
names=report['fieldNames'];assert len(names)==report['unifiedLogFields']
decoder=json.JSONDecoder();rows=[]
for line in lines[1:]:
    prefix,body=line.split(' | ',1);assert prefix.startswith('[') and not any(ord(c)<32 for c in prefix)
    values={};offset=0;previous=-1
    while offset<len(body):
        key_match=re.match(r'([A-Za-z_][A-Za-z_0-9]*)=',body[offset:]);assert key_match
        key=key_match[1];offset+=len(key_match[0]);assert body[offset]=='"'
        value,end=decoder.raw_decode(body,offset);assert isinstance(value,str) and value and key in names and key not in values
        position=names.index(key);assert position>previous;previous=position;values[key]=value;offset=end
        if offset<len(body):assert body[offset]==' ' and offset+1<len(body);offset+=1
    assert values.get('RunId') and values.get('RecordKind') and values.get('Event')
    rows.append(values)
assert {'POWER_MEASURE_RUN','MONITOR_POWER_TUNE'}<=set(row['Source'] for row in rows)
assert set(row['RecordKind'] for row in rows)=={'EVIDENCE','RESULT','LIFECYCLE'}
items=[{'kind':'single_synthetic_power_text_log','path':target.relative_to(HERE).as_posix(),'format':'TextLog/1','valueFields':len(names),'dataLines':len(rows),'sha256':hashlib.sha256(raw).hexdigest(),'syntheticOnly':True}]
simulation=next(x for x in evidence if x['caseName']=='actual-demonstration-output')
table=Path(simulation['simulationTable']);assert table.is_relative_to((ARTIFACTS/'synthetic-fixtures').resolve())
target=examples/'Simulation_HEAD01.csv';shutil.copyfile(physical(table),physical(target))
items.append({'kind':'calibration_data_csv_not_a_log','path':target.relative_to(HERE).as_posix(),'sha256':hashlib.sha256(physical(target).read_bytes()).hexdigest(),'realFixtureTableSha256Unchanged':simulation['realSha256Unchanged'],'syntheticOnly':True})
index={'workVersion':'12.9.2','passed':True,'testsRun':report['testsRun'],'assertions':report['assertions'],'vendorLoadAttempts':report['vendorLoadAttempts'],'format':'TextLog/1','valueFields':len(names),'singleApplicationLogRelativePath':'Log/PowerMeasure/PowerCorrection.log','exampleDataLines':len(rows),'exampleRunIds':len(set(row['RunId'] for row in rows)),'recordKinds':dict(collections.Counter(row['RecordKind'] for row in rows)),'sources':dict(collections.Counter(row['Source'] for row in rows)),'artifacts':items,'limitations':['Synthetic data/cached ATT objects only; no hardware control.','Actual Monitor observer uses exact pure-source projections, not a WPF operation.','Equipment Run transaction is verified by separate parent RunHarness.','Mid-write disk failure rollback has static review only; malformed header/tail and sharing-lock failures are injected here.']}
VALIDATION.mkdir(exist_ok=True)
(VALIDATION/'text-artifact-index.json').write_text(json.dumps(index,ensure_ascii=False,indent=2)+'\n',encoding='utf-8',newline='\n')
print(json.dumps({key:index[key] for key in ['passed','testsRun','assertions','valueFields','exampleDataLines','exampleRunIds','recordKinds','sources']},ensure_ascii=True))
