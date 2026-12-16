"""Project the real previous writer+formatter for an identical-report size comparison."""
from pathlib import Path
import hashlib,json,subprocess
HERE=Path(__file__).resolve().parent;ROOT=HERE.parent.parent
BASE='0ff52cb6beab94db37831cbcda63920f88eb81ee'
paths=['Drilling.File/PowerTable/CPowerUnifiedLogFile.cs','Drilling.Common/Interface/CPowerMeasureEvidence.cs']
raws=[subprocess.check_output(['git','--no-optional-locks','-C',str(ROOT),'show',BASE+':'+path]) for path in paths]
writer=raws[0].decode('utf-8-sig');writer=writer[writer.index('public static class CPowerUnifiedLogFile'):]
evidence=raws[1].decode('utf-8-sig');start=evidence.index('public static class CPowerMeasureEvidence')
end=evidence.index('/// <summary>\n/// Best-effort live delivery.',start) if '/// <summary>\n/// Best-effort live delivery.' in evidence[start:] else evidence.index('public sealed class CPowerMeasureEvidenceWriter',start)
evidence=evidence[start:end]
# The known marker can be preceded by XML docs; trim any trailing doc before the class.
if evidence.rstrip().endswith('/// </summary>'):evidence=evidence[:evidence.rfind('/// <summary>')]
writer=writer.replace('CPowerUnifiedLogFile','LegacyVerbosePowerLog').replace('CPowerMeasureEvidence','LegacyVerboseEvidence')
evidence=evidence.replace('public static class CPowerMeasureEvidence','internal static class LegacyVerboseEvidence',1)
text='// Real 12.9.2 writer/formatter projection for synthetic comparison only.\n#nullable enable\nusing System.Diagnostics;\nusing System.Globalization;\nusing System.Security.Cryptography;\nusing System.Text;\nusing System.Text.Json;\nusing System.Text.Encodings.Web;\nusing Drilling.Common.Interface;\nnamespace Drilling.File.PowerTable;\n'+evidence+'\n'+writer
text='\n'.join(line.rstrip(' \t') for line in text.replace('\r\n','\n').replace('\r','\n').split('\n'))
(HERE/'LegacyVerboseWriter.g.cs').write_text(text,encoding='utf-8',newline='\n')
sha=lambda raw:hashlib.sha256(raw).hexdigest()
report={'baselineCommit':BASE,'sourceFiles':[{'path':p,'sha256':sha(raw)} for p,raw in zip(paths,raws)],'projectionSha256':sha(text.encode()),'scope':'Exact old writer+memory formatter class bodies; names changed to coexist, UTF8 BOM/EOL/trailing whitespace normalized. Old SchemaVersion preserved. Report DTOs shared; no equipment code loaded.'}
(HERE/'verbose-baseline-projection.json').write_text(json.dumps(report,ensure_ascii=False,indent=2)+'\n',encoding='utf-8',newline='\n')
print(json.dumps(report,ensure_ascii=True))
