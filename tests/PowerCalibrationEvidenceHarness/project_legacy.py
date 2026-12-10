"""Create a pure, exact c8 legacy-function projection for behavior parity tests."""
from pathlib import Path
import hashlib,json,subprocess

HERE=Path(__file__).resolve().parent
ROOT=HERE.parent.parent
COMMIT='c8fadf0b395fc32771f0c8a3aaabb8d9d972baf9'
SOURCE='Drilling.Common/Interface/CPowerMeasureService.cs'
raw=subprocess.check_output(['git','--no-optional-locks','-C',str(ROOT),'show',COMMIT+':'+SOURCE])
text=raw.decode('utf-8-sig')
start=text.index('        private static double NextAngle(')
end=text.index('        private void Update(',start)
method=text[start:end]
assert method.count('private static double NextAngle(')==1 and 'Math.Clamp' in method
projected='// Exact c8 pure correction function; visibility alone changed to public for parity tests.\n#nullable enable\nnamespace Drilling.Common.Interface;\ninternal static class LegacyPowerCorrection\n{\n'+method.replace('private static double NextAngle(', 'public static double NextAngle(',1)+'}\n'
(HERE/'LegacyPowerCorrection.g.cs').write_text(projected,encoding='utf-8',newline='\n')
sha=lambda value:hashlib.sha256(value).hexdigest()
audit={'sourceCommit':COMMIT,'sourcePath':SOURCE,'sourceSha256':sha(raw),'sourceStartLine':text[:start].count('\n')+1,'originalMethodSha256':sha(method.encode()),'projectionSha256':sha(projected.encode()),'scope':'Exact pure NextAngle function; only private-to-public visibility changed. No equipment session or vendor code projected.'}
(HERE/'legacy-projection.json').write_text(json.dumps(audit,ensure_ascii=False,indent=2)+'\n',encoding='utf-8',newline='\n')
print(json.dumps(audit,ensure_ascii=True))
