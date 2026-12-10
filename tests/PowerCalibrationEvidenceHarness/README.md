# Power correction text-log harness · 12.9.2

The current frozen-input run passes **64/64 tests, 4,559 assertions** with zero
vendor-library load attempts. It runs synthetic sessions, managed append child
processes and fixture files only. No equipment program, real communication or WPF
operation is executed.

## Reproduce

From this directory with Python and .NET 10:

```powershell
python project_legacy.py
python project_monitor.py
dotnet run --project PowerCalibrationEvidenceHarness.csproj -c Release -- --report ../../../validation/harness-final.json
python export_examples.py ../../../validation/harness-final.json
python audit_sources.py ../../../validation/harness-final.json
```

The projection scripts use read-only Git object queries; they never change refs,
index or production source. NuGet.config clears remote package sources. Execution
reports/logs live in `../../../validation/`, outside the repository; artifacts,
bin and obj are ignored.

## Actual text format

The application's only new power-log file is:

`<Config parent>/Log/PowerMeasure/PowerCorrection.log`

It is UTF-8 text, not a delimited table with a renamed extension. Its first line is
exactly `# A3 Power Correction Log | TextLog/1`. Each record is one physical CRLF
line: UTC, execution mode, safe Recipe label, Head/RUN and a Korean event category,
then a readable explanation, then ` | ` and ordered `Name="JSON string"` values.
All 53 possible value names are preserved; empty values are omitted. The structured
values preserve the original Recipe/detail, including quote, comma, bar and control
characters. Display text normalizes controls/bars/brackets so it cannot inject a new
record or the NVP delimiter. Existing historical CSV logs are neither converted nor
deleted. Head calibration tables remain CSV calibration data.

The independent C# decoder checks UTF-8, CRLF, the single text header, readable
prefix, strict name/order/duplicate rules, JSON-string decoding and omitted empty
fields. The separate Python exporter also decodes the final example independently.
Tests inject fake event lines, fake RunId/Event pairs, quotes, CR/LF/tab, backslashes,
Unicode and pipes. They reject malformed NVP/JSON, malformed header and interrupted
non-newline tail without silently repairing the file.

RecordKind is EVIDENCE, RESULT or LIFECYCLE. IncludeHeadResults=false appends only
lifecycle records, with no repeated Head evidence/results and no invented simulation
flag. BatchCapturedUtc is a batch capture time, not equipment completion. Missing
actual angle stays missing; a requested position never fills it. Mode/Source/Recipe/
Trigger and actual/requested angle metadata survive exact NVP decoding.

The writer is also tested for one header/path across recipes, dates, manual/AUTO and
simulation labels, exclusive file-lock timeout with old bytes unchanged, recovery
after unlock, 24 concurrent thread batches and two separate managed processes with
six batches each. A test-created legacy CSV sentinel remains byte-for-byte intact;
the writer creates no new CSV log.

## Actual code, math and observer scope

The project links the actual service, common evidence/report contracts, text writer,
power table/parser and Monitor PowerLogging observer. Compiler PDB SHA256 checks cover
seven production files and two pure projections. Only equipment Run factory dependencies
are blocked managed contracts; invoking that factory throws. The actual Run transaction
is separately tested by the parent's PowerCalibrationRunHarness.

The exact c8 NextAngle projection agrees with current decisions on 131 synthetic
histories. Increasing/decreasing signed W/degree, bracket/secant, first 10-degree
probe, flat response, zero/360 boundaries, actual readback versus request, raw-read
averages, cancellation/error/NG, cleanup/store failure, separate Heads/sensors,
demonstration-session output and Simulation calibration-table isolation remain tested.
Raw values, signed errors, references, slope roles, candidate/delta and UTC timing
are recomputed independently. Readable correction summaries expose the two-point
basis, 1-degree change, current/reference angle and selected next angle before NVP;
Probe text explicitly says its angle was not calculated from the observed slope.

The actual bounded evidence writer is checked for blocked sinks, capacity drops,
exception counters, bounded drain timeout/recovery and trace/state FIFO. The original
five-argument Start CLR method is reflected and called.

Monitor selection/guard/bracket/direction/visited/normalization methods and their
settings/read-result/sample/ATT snapshot DTOs are exact pure source projections.
BOM/EOL and trailing SP/Tab normalization changes no member tokens or visibility.
The normalized calculation block matches baseline9864; 128 observed candidate
histories agree. No view model, poller, transport or UI operation method is projected.
The actual Monitor helper executes initial/boundary/guarded-bracket, signed requested
reference, raw W, cached-valid/stale/not-arrived, cancel/NG/error and Head/sensor cases.
REQUESTED_SETPOINT is distinguished from ACTUAL_READBACK. A cached in-position
observation is not asserted to be a commanded-move arrival fence.

## Current artifacts and limits

`../../../validation/harness-final.json` is the current result.
`post-run-source-unchanged.json` checks PDB/projection input bytes;
`harness-source-audit.json` checks the task-owned source files.
`text-artifact-index.json` links a single ignored `artifacts/examples/SyntheticPowerCorrection.log`
and a separate Simulation_HEAD01.csv calibration-data example, each with a SHA.
The text example combines actual synthetic service and actual Monitor observer output:
**29 RunIds / 278 data lines** (225 EVIDENCE, 31 RESULT, 22 LIFECYCLE), including
increasing/decreasing/Probe and Monitor boundary/guarded intermediate decisions.
The actual Monitor 45°/.4 W, 90°/.5 W, 225°/.2 W history also verifies raw
midpoint225° versus visited-candidate fallback157.5°; the readable summary explicitly
mentions normalization and replacement of visited candidates.
All values and cached objects are synthetic; simulated results do not alter the
synthetic real-table seed SHA.

The initial 62/63 report is preserved separately. Its sole failure was a copied
legacy projection's physical EOL differing from its original generated SHA; read-only
c8 re-extraction restored the audited bytes before the final passing run. Prior
12.9.1 results and table-format logging are not current validation evidence. The
intermediate63 result before the fallback-summary refinement is also preserved
separately; the current64 result includes that actual observer/summary regression.

Hardware accuracy, physical OFF/arrival, sensor-internal clocks and equipment
acceptance remain outside this harness. Mid-write disk-failure rollback is reviewed
statically; malformed header/tail and sharing-lock failures are injected here.
Full replay of IncludeHeadResults=true is not claimed idempotent; incremental callers
must use the documented flag.
