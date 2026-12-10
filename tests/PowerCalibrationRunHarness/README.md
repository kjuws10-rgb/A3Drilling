# Power transaction lifecycle harness · 12.11.0

`project_run.py` copies the exact `CPowerMeasureRun` transaction class from the current production source.
The production device session is excluded and replaced with managed stand-ins for Stage/ATT/sensor/Recipe.
The real measurement service, evidence schema, report contract, readable text log writer, table file and table CSV parser are linked.
Each successful journal callback uses the actual writer in an isolated synthetic fixture directory. This tests journal flushing,
cleanup ordering, retry boundaries and outcome labeling; it is not a hardware/PLC/Recipe-file acceptance test.
The end-to-end synthetic run creates one compact `PowerCorrection.log`, including distinct recipe-save and
cleanup outcomes, and verifies that it creates no result CSV. Raw values and 53-field/NVP output are no longer required.
The additional Stage-feedback scenario deliberately faults after actual service Head OK evidence, proving that
Head OK plus cleanup success is not mislabeled as a successfully saved run. The device/recipe stand-ins remain managed only.

```powershell
python -X utf8 tests/PowerCalibrationRunHarness/project_run.py
dotnet run --project tests/PowerCalibrationRunHarness/PowerCalibrationRunHarness.csproj
```

Projection SHA evidence is written under ignored `artifacts/`. No equipment application or native SDK is loaded.
