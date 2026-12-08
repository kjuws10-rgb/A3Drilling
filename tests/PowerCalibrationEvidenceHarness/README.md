# Power calibration evidence harness · 12.7.1

This standalone .NET 10 console links the actual `CPowerMeasureService.cs`,
`CPowerMeasureEvidence.cs`, `CPowerTableFile.cs`, and `CCsvParser.cs`. The equipment Run factory dependencies
are managed contracts whose constructor throws if called. No project reference,
vendor assembly, hardware transport, original equipment Config, or operational CSV
is used. `NuGet.config` clears remote package sources.

From this directory:

```powershell
python project_legacy.py
dotnet run --project PowerCalibrationEvidenceHarness.csproj -c Release -- --report artifacts/harness-evidence-final.json
python export_examples.py
python audit_sources.py
```

`project_legacy.py` extracts the exact pure `NextAngle` method from source commit
`c8fadf0b395fc32771f0c8a3aaabb8d9d972baf9`. Only its access modifier changes for
side-by-side tests; `legacy-projection.json` records the source, method and
generated-byte hashes. Production source is never rewritten.

The final frozen-input run passed **41/41 tests, 3,844 assertions**, with zero native-load
attempts. `artifacts/harness-evidence-final.json` records the linked-source and
legacy-projection SHA256 checked against compiler PDB checksums. The output contains
21 synthetic fixture runs and 207 detailed evidence rows. The legacy summary keeps
20 columns; the final detailed schema has 39 columns and is compared against the
production formatter's complete header order.

The initial service/table layer passed 26 tests before evidence-log integration;
its log is retained in `artifacts/harness-baseline.log`. An earlier harness-only
syntax error is retained in `artifacts/compile-initial.log`. The first integrated
run passed 32/33: the sole failure was its fixed 37-column expectation while the
production API grew to 39 columns. That report remains in
`artifacts/harness-evidence-initial.json`; the final run uses the current schema.
An intermediate 34-test result predates the bounded writer and CLR shim; its files
are preserved as `harness-evidence-34.*`. The detected input change is retained in
`post-run-source-initial-drift.json`. The current `post-run-source-unchanged.json`
passes against the final compiler-PDB-validated bytes.

The fixtures cover increasing and decreasing signed W/degree, measured secant and
bracket estimates, the first 10-degree probe, flat response, zero and 360-degree
boundaries, requested versus actual readback angle, sensor-read averaging,
measurement/cancellation/cleanup/save failures, and independent Heads/sensors.
Real power-table methods handle interpolation, ambiguity, replacement backups,
cancelled writes, and separate Simulation output. The actual demonstration session
also creates a labelled synthetic measurement report and isolated simulation table.

The exact c8 correction function and new decisions agree across 131 synthetic
histories, including random histories, equal-angle/different-power brackets,
visited clamped estimates falling back to a probe, and an exhausted probe set.
Raw sensor-read averages, signed errors and W/degree, both reference points,
raw/clamped next angles, requested deltas, and actual readback positions are
recomputed independently. Flat zero slope remains `OBSERVATION_ONLY`; it is not
presented as an angle-estimation coefficient.

Callback and snapshot event identities are checked per Run/Head/sensor. A throwing
live-log sink cannot change control success or cleanup. `LastReadCompletedUtc` is
checked before an 80 ms cooling delay and matches the CSV field; this is the host's
read-completion time, not a timestamp generated inside a physical sensor. The
shared station formatter is checked against CSV data; an actual Station UI or
device run is not executed here.

The actual bounded evidence writer is linked from `CPowerMeasureEvidence.cs`.
Controlled gates prove a blocked live sink cannot hold the pure service's Finish
or table-success path. Additional tests check exact capacity-overflow and
after-completion drop counts, sink/state-sink exception counters, a 30 ms bounded
drain timeout followed by successful release/drain, and mixed trace/state FIFO
order. The original five-argument `Start` CLR signature is reflected and invoked.

All generated fixture tables and reports are under `artifacts/synthetic-fixtures/`.
The real-table bytes in those fixtures are synthetic seed values; their SHA is
checked before and after simulated measurements. These files never refer to or
replace machine calibration data. `synthetic-measurements.json` identifies every
fixture as synthetic.

`artifacts/artifact-index.json` links short, stable copies under `artifacts/examples/`:
negative slope, upper clamp, flat response, the actual demonstration session, and
its simulated Head01 table. Every copy has a SHA and a synthetic-only label in the
index. On Windows, `export_examples.py` uses extended paths when reading the deep
GUID-based fixture output; it does not move or delete fixture files.

The harness checks source-byte SHA against compiler PDB checksums and guards any
native-library import. It proves the linked pure code's synthetic behavior and
evidence consistency. Sensor accuracy, transport readback, laser-off confirmation,
machine limits, real timing, and equipment acceptance remain outside this harness.

The real `CPowerMeasureRun` report/Recipe/release transaction is outside this
harness because the equipment factory is deliberately blocked. Its static review
and production build are separately owned by the parent task. The summary and
evidence CSVs are individually written files; the pair is not jointly atomic.
