# Power correction compact-log harness · 12.11.0

The frozen-input run passes **69/69 tests, 19,121 assertions**, with zero native
library load attempts. It executes synthetic managed sessions, append child
processes and fixture files. No equipment program, communication or WPF operation
is executed. The production writer SHA256 is
`0379af4c6c01f8c5916090bdc48e4baf7d6fdc088f880ad06d9bdbf4438550ad`.

## Reproduce

From this directory with Python and .NET 10:

```powershell
python project_legacy.py
python project_monitor.py
python project_verbose_baseline.py
dotnet run --project PowerCalibrationEvidenceHarness.csproj -c Release -- --report ../../../validation/harness-final.json
python export_examples.py ../../../validation/harness-final.json
python audit_sources.py ../../../validation/harness-final.json
```

Projection scripts use read-only Git object queries and do not change refs, index
or production source. NuGet.config clears remote package sources. Reports and logs
live in `../../../validation/`, outside the repository. `artifacts/`, `bin/` and
`obj/` are ignored. A new run regenerates synthetic fixtures; its times and RunIds
will differ from the recorded run.

## Compact output contract

The application writes one UTF-8, CRLF log:

`<Config parent>/Log/PowerMeasure/PowerCorrection.log`

A new file begins with `# A3 Power Correction Log | CompactLog/1`. New physical
lines are limited to **160 UTF-16 code units**. Each line carries PC-local month,
day and time, mode, a SHA256-based 16-hex display tag, Head/RUN and a Korean label.
Context includes the year/time-zone offset, full RunId, Recipe and source/trigger.
Context is emitted when IncludeHeadResults is true or lifecycle sequence 1 is
present; later lifecycle-only batches omit Head/context output. Replaying a full
Head batch is not claimed idempotent. Tags distinguish the tested full IDs sharing
a GUID prefix; they do not guarantee global uniqueness. Full-ID context is the
authoritative mapping.

Long Recipe and error text uses numbered continuation lines. Independent C# and
Python decoders concatenate and unescape them. Backslashes, CR/LF/tab, other
controls and Unicode line separators are escaped; surrogate pairs are not split.
Tests inject fake event lines and long Korean/emoji/control text. Existing
TextLog/1 files retain their original bytes and accept new compact lines. Old CSV
logs are not converted or deleted. Head calibration tables remain CSV data.

The file is intentionally a rounded summary: G7 power/slope values and up to four
angle decimals. It contains no long NVP field block or raw sample arrays and cannot
reconstruct full memory evidence. Summary tests check target/mean/error and
LOW/HIGH/OK, signed W/degree, selected method and next angle, Probe slope-unused
explanation, and Monitor requested-angle/direction/fallback explanations.

State distinctions are tested explicitly:

- An intermediate LOW is distinct from final Head NG; Head OK, Run failure,
  Recipe skipped/failed/cancelled and RELEASED remain separate facts.
- Requested and observed angles stay distinct, including missing observation.
  After a later failed read at 20°, the last 0.2 W result remains paired with its
  measured 10° angle; the latest confirmed 20° position is shown separately.
- Sensor-read failure and later Finish failure both remain in memory and the
  compact log; a later error cannot hide the earlier cause.
- Head Table UPDATED/ERROR is distinct from subsequent Recipe outcome.

Malformed headers/interrupted tails, blank RunIds, invalid UTF-16 and file-lock
timeout fail without corrupting old bytes. Lock recovery, 24 concurrent thread
batches and two independent managed processes with six batches each are tested.
The writer creates no new CSV log. A pre-existing CSV sentinel remains unchanged.

## Actual code and numerical scope

Seven production files are linked directly: service, evidence/report contracts,
compact writer, power table/parser and Monitor logging observer. Compiler PDB SHA256
checks cover those seven files plus three pure projections. Equipment Run factory
dependencies are blocked managed contracts; calling that factory throws. The actual
Run transaction is separately tested by the parent's PowerCalibrationRunHarness.

The exact c8 NextAngle projection agrees with current decisions on 131 synthetic
histories. Increasing/decreasing signed W/degree, bracket/secant, first 10° Probe,
flat response, zero/360° boundaries, actual readback, raw-read averages,
cancellation/error/NG, cleanup/store failure, separate Heads/sensors and Simulation
table isolation remain tested. Full raw values, signed errors, references, slope
roles, candidates/deltas and UTC timing are independently recomputed **in memory**.
The bounded evidence writer's blocked/throwing sinks, drops/counters, drain timeout
and recovery, FIFO and original five-argument Start entry remain covered.

Monitor calculation methods and their settings/read-result/sample/ATT snapshot
DTOs are exact pure source projections; BOM/EOL/trailing whitespace normalization
changes no calculation tokens. The calculation block matches baseline 9864, and 128
observed histories agree. No view model, poller, transport or UI operation method is
projected. The actual Monitor observer executes initial/boundary/guarded-bracket,
signed requested reference, raw W, valid/stale/not-arrived cached status,
cancel/NG/error and distinct Head/sensor cases. The raw 225° visited midpoint is
replaced by 157.5°, and the compact summary retains the postprocessing explanation.
A cached in-position observation is not asserted to be a move-arrival fence.

## Measured comparison and artifacts

The same 34 synthetic report objects, including actual Service and Monitor observer
output, were written by the current writer and the actual baseline 0ff52 TextLog/1
writer/formatter projection. That projection only renames the two classes and
normalizes BOM/EOL/trailing whitespace to coexist; provenance is recorded in
`verbose-baseline-projection.json`. Shared report DTOs and old schema values are
retained. This compares these fixtures, not every possible production workload.

| Measure | Previous TextLog/1 | CompactLog/1 |
| --- | ---: | ---: |
| UTF-8 bytes, including header | 291,530 | 35,996 |
| Physical data lines | 279 | 314 |
| Mean physical data line, UTF-16 units | 962.51 | 90.04 |
| Longest physical data line, UTF-16 units | 1,475 | 160 |

Bytes decrease 87.7%; mean line length decreases 90.6%. Context and continuation
lines increase the physical line count. The exported compact example contains 34
Run contexts and 314 physical data lines. Its application output is solely the
rounded summary; the separate ignored memory-evidence JSON remains a test artifact.

Current evidence lives outside the repository:

- `../../../validation/harness-final.json`: current 69-test result and compiled SHA.
- `../../../validation/post-run-source-unchanged.json`: current source bytes versus
  PDB and projection provenance; no rebuild.
- `../../../validation/harness-source-audit.json`: owned source inventory/format.
- `../../../validation/compact-artifact-index.json`: independent Python decode,
  comparison statistics and example SHA values.

Ignored examples are `artifacts/examples/PowerCorrection.summary.log` and
`artifacts/examples/Simulation_HEAD01.csv` (calibration data). The successful
initial 67-test run is separately preserved and is not counted as additional final
tests. Earlier 12.9.x results describe old formats and are not current evidence.

Hardware accuracy, physical OFF/arrival, sensor-internal clocks and equipment
acceptance are outside this harness. Mid-write disk-failure rollback is reviewed
statically, not fault-injected; malformed-file and sharing-lock failures are
injected here.
