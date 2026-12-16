"""Export a rounded compact summary and an independent same-report size comparison."""
from pathlib import Path
import collections,hashlib,json,os,re,shutil,sys
HERE=Path(__file__).resolve().parent;ARTIFACTS=HERE/'artifacts';VALIDATION=HERE.parent.parent.parent/'validation'
report_path=Path(sys.argv[1]) if len(sys.argv)>1 else VALIDATION/'harness-final.json'
def physical(path):return Path('\\\\?\\'+str(path)) if os.name=='nt' else path
report=json.loads(report_path.read_text(encoding='utf-8'));assert report['passed'] and report['workVersion']=='12.11.0'
evidence=json.loads((ARTIFACTS/'synthetic-measurements.json').read_text(encoding='utf-8'))
shared=next(x for x in evidence if x['caseName']=='all-compact-outputs');source=Path(shared['compactLog'])
assert source.is_relative_to((ARTIFACTS/'synthetic-fixtures').resolve())
examples=ARTIFACTS/'examples';examples.mkdir(exist_ok=True);target=examples/'PowerCorrection.summary.log'
shutil.copyfile(physical(source),physical(target));raw=physical(target).read_bytes();text=raw.decode('utf-8')
assert text.endswith('\r\n') and '\n' not in text.replace('\r\n','') and '\r' not in text.replace('\r\n','')
lines=text.split('\r\n')[:-1];assert lines[0]==report['textFormatHeader'] and lines.count(lines[0])==1
pattern=re.compile(r'^(?P<time>\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3}) \[(?P<mode>수동|자동|모니터|실행)\]\[#(?P<tag>[0-9a-f]{16})\]\[(?P<head>H\d{2}|RUN)\] \[(?P<label>[^\]]+)\] (?P<body>.*)$')
def unescape(value):
    result=[];offset=0
    while offset<len(value):
        char=value[offset];offset+=1
        if char!='\\':result.append(char);continue
        assert offset<len(value);code=value[offset];offset+=1
        if code=='u':result.append(chr(int(value[offset:offset+4],16)));offset+=4
        else:result.append({'\\':'\\','r':'\r','n':'\n','t':'\t'}[code])
    return ''.join(result)
rows=[];offset=1
while offset<len(lines):
    line=lines[offset];assert len(line.encode('utf-16-le'))//2<=160 and not any(ord(c)<32 for c in line)
    match=pattern.fullmatch(line);assert match;data=match.groupdict();label=data['label'];body=data['body'];offset+=1
    parts=re.fullmatch(r'(.+) (\d+)/(\d+)',label)
    if parts:
        assert int(parts[2])==1;label=parts[1]
        for part in range(2,int(parts[3])+1):
            more=pattern.fullmatch(lines[offset]);assert more and len(lines[offset].encode('utf-16-le'))//2<=160
            assert all(more[k]==data[k] for k in ['time','mode','tag','head']) and more['label']==f'{label} {part}/{parts[3]}'
            body+=more['body'];offset+=1
    rows.append({**data,'label':label,'body':unescape(body)})
ids=[row for row in rows if row['label']=='ID'];assert ids
assert all(hashlib.sha256(row['body'].encode()).hexdigest()[:16]==row['tag'] for row in ids)
comparison=next(x for x in evidence if x['caseName']=='same-report-size-comparison')
items=[{'kind':'compact_rounded_summary','path':target.relative_to(HERE).as_posix(),'format':'CompactLog/1','physicalDataLines':len(lines)-1,'logicalMessages':len(rows),'sha256':hashlib.sha256(raw).hexdigest(),'syntheticOnly':True}]
simulation=next(x for x in evidence if x['caseName']=='actual-demonstration-output');table=Path(simulation['simulationTable'])
assert table.is_relative_to((ARTIFACTS/'synthetic-fixtures').resolve());target=examples/'Simulation_HEAD01.csv';shutil.copyfile(physical(table),physical(target))
items.append({'kind':'calibration_data_not_a_log','path':target.relative_to(HERE).as_posix(),'sha256':hashlib.sha256(physical(target).read_bytes()).hexdigest(),'realFixtureTableSha256Unchanged':simulation['realSha256Unchanged'],'syntheticOnly':True})
metrics={k:v for k,v in comparison.items() if k not in {'caseName','synthetic','compactLog','previousLog'}}
index={'workVersion':'12.11.0','passed':True,'testsRun':report['testsRun'],'assertions':report['assertions'],'vendorLoadAttempts':report['vendorLoadAttempts'],'format':'CompactLog/1','maxNewPhysicalLineUtf16':160,'singleApplicationLogRelativePath':'Log/PowerMeasure/PowerCorrection.log','examplePhysicalDataLines':len(lines)-1,'exampleLogicalMessages':len(rows),'exampleRunContexts':len(ids),'exampleMaxUtf16':max(len(line.encode('utf-16-le'))//2 for line in lines),'labels':dict(collections.Counter(row['label'] for row in rows)),'modes':dict(collections.Counter(row['mode'] for row in rows)),'identicalReportComparison':metrics,'artifacts':items,'limitations':['Rounded summaries intentionally do not reconstruct full trace/raw readings.','SHA16 is a display correlation tag, not a global uniqueness guarantee; use full-ID context.','No equipment/UI control; actual Run transaction belongs to parent harness.','Mid-write disk failure rollback is statically reviewed, not disk-fault injected here.']}
VALIDATION.mkdir(exist_ok=True);(VALIDATION/'compact-artifact-index.json').write_text(json.dumps(index,ensure_ascii=False,indent=2)+'\n',encoding='utf-8',newline='\n')
print(json.dumps({k:index[k] for k in ['passed','testsRun','assertions','examplePhysicalDataLines','exampleRunContexts','exampleMaxUtf16','identicalReportComparison']},ensure_ascii=True))
