# Power transaction lifecycle harness · 12.9.1

`project_run.py` copies the exact `CPowerMeasureRun` transaction class from the current production source.
The production device session is excluded and replaced with managed stand-ins for Stage/ATT/sensor/Recipe.
The real measurement service, evidence schema, report contract, unified CSV writer, table file and CSV parser are linked.
Each successful journal callback uses the actual writer in an isolated synthetic fixture directory. This tests journal flushing,
cleanup ordering, retry boundaries and outcome labeling; it is not a hardware/PLC/Recipe-file acceptance test.

```powershell
python -X utf8 tests/PowerCalibrationRunHarness/project_run.py
dotnet run --project tests/PowerCalibrationRunHarness/PowerCalibrationRunHarness.csproj
```

Projection SHA evidence is written under ignored `artifacts/`. No equipment application or native SDK is loaded.
