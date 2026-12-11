# Manual JOG 클릭 상대이동 회귀 검사 · 12.11.3

이 도구는 새 클릭 이동과 기존 누름 JOG를 실제 Panel·View·키패드 코드로 검사한다. 설비 프로그램을 실행하거나 PLC·모터·벤더 SDK에 연결하지 않는다. WPF 전용 임시 창은 화면 밖에 만들며 검사 후 닫는다.

저장소 루트에서 실행한다. Windows, .NET Windows Desktop SDK/runtime 및 Python 3가 필요하다. 외부 테스트 패키지는 사용하지 않는다.

```powershell
dotnet run --project tests/ManualJogStep/ManualJogStepHarness.csproj --configuration Debug --no-launch-profile -p:UseSharedCompilation=false -p:NuGetAudit=false -p:PythonExe=python -- tests/ManualJogStep/artifacts/final
```

Python 실행 파일이 PATH에 없다면 `-p:PythonExe=C:\경로\python.exe`로 지정한다. `--panel-only`를 끝에 추가하면 WPF 화면 이벤트 검사를 제외한다. 최종 전량 결과와 부분 실행 결과는 분모가 다르므로 합산하지 않는다.

## 실제 코드와 대체한 경계

| 부분 | 검사 방식 |
| --- | --- |
| `CManualPowerStagePanel.cs` | 전체 파일을 프로젝트에 직접 Link한다. Panel·공통 이동 소유권·취소·정리 코드를 실행한다. |
| `CManualPowerStageView.xaml` / `.xaml.cs` | 실제 XAML과 code-behind를 WPF Page로 컴파일한다. 바인딩, EventSetter, Click, Space/Enter, capture·해제, 화면 수명·DataContext 및 크기 계산을 검사한다. |
| `CValueInputDialog.xaml` / `.xaml.cs` | 실제 키패드의 정상값 확인·취소·소유자 재확인을 실행한다. 잘못된 값은 같은 private 순수 `Validate`를 호출해 native MessageBox를 열지 않고 거부를 검사한다. |
| `CButtonCommand.cs` | 실제 전체 파일을 Link한다. |
| 관리형 시뮬레이터와 필요한 enum/record | `prepare_sources.py`가 기존 파일에서 이름으로 찾은 선언 원문 전체를 정확히 복사한다. namespace/import/nullable 문맥만 붙인다. 장비 Manager를 생성하지 않는다. |
| 실제 이동 송신 경계 | fake 비동기 delegate가 축·부호·거리·속도·relative·취소 token만 기록한다. 완료·오류·정리 지연을 통제한다. |
| 화면용 상태 브러시 | `StandIns.cs`의 세 색상만 대체한다. 동작·보정·인터록 구현을 대체하지 않는다. |
| Light/Dark 테마 | 원본 `ThemeLight.xaml`·`ThemeDark.xaml`을 독립 WPF 창에 직접 로드한다. 설비 App·ThemeManager는 시작하지 않는다. |

`obj/production-projection.json`에는 추출한 원본 경로·전체 파일 SHA256·선언 SHA256·줄 범위가 기록된다. `compiled-source-audit.json`은 portable PDB에 저장된 컴파일 입력 체크섬과 현재 파일 바이트를 대조한다. 따라서 옛 코드 사본으로 통과한 결과를 현재 소스 결과로 바꾸어 부르지 않는다.

## 검사 내용과 최종 실행

12.11.3 최종 전량은 **74/74 통과, 541 assertions, 장비 벤더 assembly load 0**, 검사 프로젝트 컴파일 경고·오류 0이다. 두 테마에서 기존 케이스의 표시·배치 확인을 확장했으며 이전 실행과 합산한 수치가 아니다. 결과물은 실행 시 생성되며 Git에 넣지 않는다.

- 네 방향의 공통 거리·속도, `StageY`/`ReviewX` 축 대응과 상대이동 부호.
- 거리·속도의 0·음수·NaN·Infinity·overflow·문자 입력 거부.
- 상태·활성 화면·측정·외부 소유권·호스트 가드와 동시 클릭 차단.
- STOP 후 정리 완료 전 새 요청 거부, 시작 상태 알림 중 STOP 재진입 시 delegate 호출 0, 두 번째 실행에서도 같은 보호 유지.
- accepted step을 MouseUp·LostCapture·키 해제·포커스 이탈·화면 숨김·Unloaded·DataContext 변경이 취소하지 않음. 명시 STOP·측정 시작·연결 모드 변경 취소는 유지.
- 실제 WPF ButtonAutomation Invoke와 주입한 routed key/mouse 이벤트, Space/Enter 반복, 기존 unchecked SIM hold의 capture·5 mm/sec·해제.
- 실제 공통 입력 키패드, 체크 해제 시 입력 숨김, 동작 중 편집 차단, 300/340/420 폭의 네 방향·두 입력 bbox 크기와 겹침 없음.
- 기존 ABS/REL 확인과 고정 SIM target 보존.

실행 출력 폴더의 `result.json`이 판정의 기준이다. `layout-light/dark-300/340/420.json`은 실제 WPF measure/arrange bbox다. `manual-jog-step-light/dark.png`와 `manual-jog-unchecked-light/dark.png`는 원본 테마 브러시와 가짜 축 상태를 사용한 독립 화면이다. ContextIdle까지 초기 레이아웃 계산을 진행한 뒤 캡처하며 기존 DataGrid 컬럼 폭도 진단으로 남긴다. 생산 App 전체의 리소스·그리드 스타일이나 실제 장비 상태를 검증하는 자료는 아니다.

## 판정의 한계

이 검사는 주입된 WPF 이벤트·ButtonAutomation 및 fake 송신 경계에 대한 회귀 검사다. 실제 작업자의 물리 마우스·키보드 입력 전체, PLC 주소·raw 단위 변환, 원점·소프트/하드 리미트, 실제 속도·거리·정지 시간과 장비 안전 합격을 뜻하지 않는다. 기본 MELSEC map의 정밀도·사용자별 map 및 물리 허용 범위는 별도 현장 확인이 필요하다. 양수 double을 전달했다는 사실만으로 아주 작은 수치가 실제 PLC 단위에서도 0이 아니라고 보장하지 않는다.

`bin/`, `obj/`, `artifacts/`, `__pycache__/`, `Generated/`는 자동 산출물로 제외한다. 생산 소스가 바뀌면 다시 컴파일·실행하고 최종 결과와 PDB/source 대조를 갱신한다.
