"""Compile the exact transaction class with managed hardware/recipe stand-ins, never the device session."""
import hashlib
import json
from pathlib import Path

root = Path(__file__).resolve().parent
source = root.parent.parent / 'Drilling.Common/Interface/CPowerMeasureRun.cs'
text = source.read_text(encoding='utf-8-sig')
projection = text.split('internal sealed class CPowerMeasureDeviceSession', 1)[0]
assert projection.count('public sealed class CPowerMeasureRun(') == 1
(root / 'RunProjection.g.cs').write_text('#nullable enable\n' + projection, encoding='utf-8', newline='\n')
(root / 'artifacts').mkdir(exist_ok=True)
(root / 'artifacts/projection.json').write_text(json.dumps({
    'source': str(source), 'source_sha256': hashlib.sha256(source.read_bytes()).hexdigest(),
    'projected_class_sha256': hashlib.sha256(projection.encode()).hexdigest(),
    'scope': 'exact CPowerMeasureRun transaction source; device session/manager/recipe are managed stubs'
}, indent=2), encoding='utf-8')
print('Exact Run transaction projection generated; hardware class excluded.')
