# Manual Shift ABS / REL 회귀 검사 · 12.13.0

Windows에서 저장소 루트를 기준으로 실행한다. .NET Windows Desktop SDK/runtime와 Python 3가 필요하며 외부 테스트 패키지는 사용하지 않는다.

```powershell
dotnet run --project tests/ManualShiftOffset/ManualShiftOffsetHarness.csproj --configuration Debug --no-launch-profile -p:UseSharedCompilation=false -p:PythonExe=python -- tests/ManualShiftOffset/artifacts/final
```

Python이 PATH에 없으면 `-p:PythonExe=C:\경로\python.exe`로 지정한다. `--pure-only`를 마지막에 추가하면 두 팝업의 WPF 실행을 제외한다. 이 옵션에서도 관리형 파일 저장과 fake service를 통한 거래 경계 검사는 실행하므로 수학 함수만 검사하는 모드는 아니다.

## 어떤 코드를 실행하는가

| 대상 | 방식과 경계 |
| --- | --- |
| `CManualShiftOffsetState` | 실제 파일 전체 Link. ABS 반복, REL 성공 적산, 예약·취소·정확히 한 번 Commit, 레시피별 메모리, 재시작 0, 입력/total 정밀도와 동시 진입을 검사한다. |
| 좌표 계산·스크립트 | 실제 `CShotCoordinatePlanBuilder`, `CCellPatternCalculator`, `CAlignKeyMarginSettings`, `CAutomation1ScriptFile`, `CCsvParser` 전체 Link. 합성 Recipe로 좌표와 script/CSV 텍스트를 생성하고 읽는다. script를 업로드·실행하지 않는다. |
| Review 계산 | 기존 소스의 `ApplyShiftOffset`, `CalculateReviewTarget`와 직접 필요한 타입·보조 메서드를 원문 그대로 추출한다. Head flip과 Stage 방향, Review 목표와 측정 오차의 분리를 검사한다. |
| Main 거래 본문 | 기존 `CRootView`의 `StartCycle`, `RunConfirmedCycle`, Begin/Finish/Describe 및 직접 필요한 가드 본문만 정확 추출한다. 확인창·레시피 조회·준비·장치 START·종료 상태·화면 갱신은 명시된 fake port이다. 실제 Root 전체를 생성하지 않는다. |
| Station 저장 경계 | 기존 `BuildRuntimeParameters`, 완료 기록 생성/중복 방지/저장/읽기 본문만 정확 추출한다. Option/Motor는 fake 목록이며 Review merge는 fake callback이다. 완료 JSON 저장과 고의 I/O 실패는 합성 경로에서 실제 관리형 파일 IO로 검사한다. 실제 Station·Task·Stage를 생성하지 않는다. |
| Native Review 이력 선택 | 실제 `CManualInspectionBackend.ResolveCompletion` 원문만 추출해 알려진 다른 Recipe 차단, Product 없는 경우, 기존 legacy·시각 정책을 검사한다. 실제 Backend·Manager는 생성하지 않는다. |
| Shift / Review Shift 팝업 | 실제 XAML과 code-behind Link, 원본 Light/Dark 리소스 dictionary 사용. ABS/REL, 원입력 대 예정 total, Apply/Cancel/Escape, Recipe 불일치 handler 가드와 화면을 검사한다. |

`prepare_sources.py`는 선언·메서드 본문을 수정하지 않고 namespace/import와 fake host의 필드·포트만 제공한다. 원본 전체 파일 SHA256·추출 줄 범위·추출 본문 SHA256을 `production-projection.json`에 남긴다. 최종 portable PDB 체크섬은 현재 컴파일 입력 바이트와 다시 대조한다. Popup의 invalid Apply는 기존 native MessageBox를 띄우므로 실제 invalid Apply를 호출하지 않고 같은 입력/total helper와 Apply 비활성 상태를 검사한다.

## 확인하는 정책

- ABS는 입력값을 원점 기준 total로 계속 사용한다. REL은 해당 Recipe의 마지막 성공 total에 이번 입력을 한 번 더한다. Preview·Apply 설정·확인 취소·실패·STOP은 적산하지 않는다.
- 성공은 UI의 성공 문자열이나 bool이 아니라 이번 RunId·Recipe·total이 일치하는 Station 완료 기록으로 확인한다. 이 기록 이후의 늦은 STOP·화면 갱신 실패·이력 파일 저장 경고가 성공 적산을 취소하지 않는 경계를 검사한다.
- Main 확인창에 표시한 immutable snapshot이 준비로 전달된다. 확인창 중 입력 변경, 뒤늦은 Heavy·소유권·AUTO 변경, 동시 START와 준비 실패를 fake boundary에서 주입한다.
- Settings merge가 frozen SHIFT X/Y와 RunId를 덮지 못한다. 명시적 AUTO 0/marker 없음 계약이 이 merge 뒤에도 유지된다. 실제 AUTO worker 전체 실행은 독립 소스 추적 범위다.
- PROCESS.txt의 ShiftOffsetX/Y는 설계 total이고, PROCESS_COORDINATES.csv의 `ShiftOffset X/Y`는 Head flip·Stage 방향을 적용한 scanner 기여분이다. 둘을 같은 좌표계의 값으로 오해하지 않고 각 실제 변환 결과와 비교한다.
- 새 앱 메모리는 0부터 시작한다. Recipe A와 B의 누적은 별개이며 A로 돌아오면 이번 앱 세션의 A 성공 total을 사용한다. 옛 JSON에 새 identity 필드가 없으면 `Guid.Empty`/빈 문자열을 유지하고 현재 Run 성공으로 승격하지 않는다.

## 결과와 한계

실행 결과의 기준은 지정한 출력 폴더의 `result.json`이다. `compiled-source-audit.json`, `production-projection.json`, `popup-layout.json`, 두 테마의 Shift ABS/REL PNG와 Review Recipe 불일치 PNG가 함께 생성된다. 합성 script·CSV·완료 JSON은 검사 자료이며 실제 운전·측정 자료가 아니다.

2026-12-13 최종 전량은 **67/67 통과·1,237 assertions**, 기존 JOG의 별도 회귀는 **74/74 통과·541 assertions**다. 두 실행 모두 검사 프로젝트 컴파일 경고·오류 0, 장비 벤더 assembly load 0이다. 이 결과는 서로 다른 검사 범위이며 초기 fixture 교정 전 실행 결과와 합산하지 않는다. 최종 제품 솔루션 빌드는 통합 담당의 별도 기록을 따른다.

설비 앱·CManager·실제 Root/Station 전체·PLC·모터·벤더 SDK를 실행하지 않는다. fake 완료 신호와 실제 Task/레이저 완료는 다르다. 실제 통신, 부분 가공 후 물리 상태, Stage 정지 시간·제한·원점 및 가공 정밀도 합격을 뜻하지 않는다. 실제 완료 checkpoint의 위치, MOF/Review 호출자와 AUTO 차단은 별도 정적 검토 및 현장 검증과 함께 판단해야 한다.

`bin/`, `obj/`, `artifacts/`, `__pycache__/`는 Git에서 제외한다. 생성 로그·PNG·원본 코드 사본을 테스트 소스에 자동 포함하지 않는다.
