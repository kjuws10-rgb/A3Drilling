# Power unified log harness · 12.9.1

The current harness passes **59/59 tests, 8,154 assertions**. It creates synthetic
sessions/files and managed child append processes only. No WPF window, equipment
program, device communication or vendor library is executed.

## Reproduce

Run from this directory with Python and an installed .NET 10 SDK:

```powershell
python project_legacy.py
python project_monitor.py
dotnet run --project PowerCalibrationEvidenceHarness.csproj -c Release -- --report ../../../validation/harness-final.json
python export_examples.py ../../../validation/harness-final.json
python audit_sources.py ../../../validation/harness-final.json
```

NuGet.config clears remote package sources. Reports and execution logs are under
`../../../validation/`, outside the repository. `artifacts/`, `bin/` and `obj/` are
ignored. The harness never rewrites production files or original machine Config.

## Actual code and controlled seams

The project links the actual service, evidence formatter/writer, common report
contract, unified CSV writer, power table/parser, and Monitor PowerLogging helper.
Compiler PDB SHA256 checks cover those seven production files and the two pure
projections. The old duplicate report stub is removed. Only the equipment Run
factory dependencies remain blocked managed contracts; invoking that factory throws.

`project_legacy.py` preserves the exact c8 pure NextAngle function, changing only
its access modifier for testing. Its original and generated hashes are recorded in
`legacy-projection.json`. Actual correction decisions match it on 131 histories.

`project_monitor.py` extracts the existing pure Monitor selection, guarded bracket,
direction, visited-position and normalization methods plus their settings/read-result/
sample/ATT snapshot DTOs. Normalization removes BOM, converts physical EOL to LF and
trims trailing SP/Tab; it changes no member tokens or visibility. The calculation
block equals baseline `9864b096b93ac57652014d5b64393d6f3bd50097` under that policy.
`monitor-projection.json` contains relative source paths and raw/normalized hashes.
The actual Monitor observer executes against this pure shell and synthetic cached
ATT objects. No poller, transport, view model or UI operation method is projected.

## Current single-file contract

All batches for one Config root append to **Log/PowerMeasure/PowerCorrection.csv**
under Config's parent. Recipe, date, MANUAL/AUTO, sequence trigger and simulation
labels do not select different log files. There are no per-run summary/evidence CSVs.
The present schema is Evidence40 + 13 metadata columns = **53 columns**; tests compare
the actual public header order rather than a historical fixed column count.

RecordKind is EVIDENCE, RESULT or LIFECYCLE. IncludeHeadResults=false appends only
lifecycle rows, even when prior heads/traces are present. Lifecycle simulation stays
blank. Source/ExecutionMode/Trigger are caller evidence, not writer guesses.
BatchCapturedUtc is a batch capture time, not proof of completed equipment cleanup.
RESULT actual angle retains null; it never falls back to a requested position.

Tests cover manual/AUTO across recipes/dates/simulation labels; incremental lifecycle
without repeated head results; comma/quote/real CRLF/Unicode escaping; empty RunId;
malformed header and OS sharing-lock errors with preceding bytes unchanged;
24 simultaneous thread batches and two independent processes with six batches each.

## Numerical and lifecycle checks

Increasing/decreasing signed W/degree, bracket/secant, 10-degree probe, flat response,
zero/360 boundaries, requested versus actual readback, averaging, failure/cancellation,
cleanup/store failure, independent Heads/sensors, actual demonstration-session output,
and real-versus-Simulation calibration-table isolation remain tested.

Raw readings, means, signed errors, two references, slope roles, raw/selected angles,
deltas, Run/Head/sensor identity, UTC read-completion time and CSV values are recomputed.
The actual bounded evidence writer is exercised for blocked sinks, capacity drops,
exception counters, bounded drain timeout/recovery and trace/state FIFO. The original
five-argument Start CLR signature remains reflected and called.

The actual Monitor observer additionally covers initial position,
MONITOR_BOUNDARY_BISECTION, MONITOR_GUARDED_BRACKET, signed requested-angle direction,
128 synthetic history/candidate comparisons, raw W, missing/stale/not-arrived actual
position, cancellation/NG/error, different Head/sensor and common-file append.
ReferenceAngleBasis=REQUESTED_SETPOINT distinguishes Monitor correction references
from the service's ACTUAL_READBACK basis. A cached fresh in-position observation is
labelled as an observation; it is not a commanded-move arrival fence.

## Artifacts and limits

`../../../validation/harness-final.json` is the current execution result.
`post-run-source-unchanged.json` compares current bytes to PDB/projection inputs;
`harness-source-audit.json` covers the task-owned source files. Initial 48/50 results
are preserved separately: their two failures were fixture exception-type expectations
(InvalidDataException for blank RunId; TimeoutException for a locked file), corrected
before the passing run. Prior 12.7.1 counts and the removed 20/39-column reports are
not current validation results.

`export_examples.py` creates `../../../validation/unified-artifact-index.json` and
short ignored examples: one PowerCorrection.csv combining actual synthetic service
and actual Monitor observer reports, plus a Simulation Head01 calibration table.
The current example has **25 RunIds / 266 rows**: 217 EVIDENCE, 27 RESULT and 22 LIFECYCLE.
Every copy is labelled synthetic and has a SHA. Fixture real-table seed SHA remains
unchanged by simulated measurement; these are not machine calibration records.

Hardware accuracy, real sensor clocks, physical arrival/OFF confirmation and machine
acceptance are outside this harness. The actual Run transaction is separately tested
by the parent's PowerCalibrationRunHarness. Mid-write disk-failure rollback is reviewed
statically; this harness injects malformed-header and sharing-lock failures, not a
partial disk write. Complete replay of the same IncludeHeadResults=true batch is not
claimed to be idempotent; incremental callers must use the documented flag.
