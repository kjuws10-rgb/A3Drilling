# 사람이 읽는 파워 보정 통합 로그 · 12.9.2

파워 보정의 측정값과 계산 이유를 **하나의 UTF-8 텍스트 `.log` 파일**에 남긴다. 수동 측정, AUTO의 Stage TPM 시퀀스, Monitor 튜닝을 한곳에서 읽되, 서로 다른 보정 수식과 요청·관측 각도를 구분한다. CSV의 확장자만 바꾸는 방식이 아니다.

기준 소스는 12.9.1의 Commit `b706adbd8a3a132e62101ea1983b0af78eb68f41`이다. 이 문서의 GitHub 링크는 그 기준에 고정하며, 새 텍스트 기록 구현은 저장소 안 상대 링크로 연결한다. 12.9.1의 CSV 문서·과거 파일은 이력으로 보존한다. 장비 이동·출사·읽기 횟수·보정 수식을 변경하는 작업과 기록 형식 변경을 구분한다.

## 1. 파일 위치와 화면에서 여는 방법

```text
<Config의 상위 폴더>/Log/PowerMeasure/PowerCorrection.log

ConfigRoot = <환경루트>/Config인 경우
로그 경로 = <환경루트>/Log/PowerMeasure/PowerCorrection.log
```

날짜나 Recipe별로 새 파일을 만들지 않는다. 여러 날짜·모델·Head의 기록을 같은 파일에 추가하고, 내용 안의 시각·Recipe·RunId로 실행을 구분한다. 과거 CSV를 자동 삭제·이관하거나 이름만 `.log`로 바꾸지 않는다.

PowerTable과 Recipe는 보정에 사용하는 기능 데이터이므로 기존 저장 포맷을 유지한다. 이번에 텍스트 `.log`로 바꾸는 대상은 측정 결과·이유를 확인하는 진단 기록이다.

[실제 고정 경로·형식 표지](../../Drilling.File/PowerTable/CPowerUnifiedLogFile.cs#L12-L36), [기존 저장 호출과 새 writer의 연결](../../Drilling.File/PowerTable/CPowerTableFile.cs#L32-L39).

기존 Monitor 로그 뷰어는 `.log`와 UTF-8 텍스트를 지원한다. `Log → PowerMeasure → PowerCorrection.log`를 펼쳐 선택하면 된다. 새 폴더·파일이 보이지 않으면 `REFRESH`로 트리를 갱신한다. **이 뷰어는 자동 tail이 아니다.** 이미 연 파일에 새 기록이 추가됐을 때는 다른 항목을 선택한 뒤 해당 파일을 다시 선택해 읽는다. `REFRESH`는 폴더 트리 갱신이므로 현재 텍스트까지 실시간 갱신한다는 뜻이 아니다.

뷰어는 파일 전체를 한 번 읽고, 줄바꿈 없이 가로 스크롤로 표시한다. 그래서 각 행의 앞에는 사람이 먼저 확인할 한국어 요약을 두고, 긴 원시 읽기 배열과 상세 메타데이터는 뒤에 둔다. 파일이 계속 누적되면 전체 읽기·표시에 시간이 걸릴 수 있다. 이번 작업에서 파일을 날짜별로 나누거나 뷰어·알람 분석기의 동작을 바꾸지는 않는다. [파일 선택·전체 읽기](https://github.com/kjuws10-rgb/A3Drilling/blob/b706adbd8a3a132e62101ea1983b0af78eb68f41/Drilling.UI/Menu/Menus/CMonitorLogViewerPanel.cs#L118-L175), [확장자 지원](https://github.com/kjuws10-rgb/A3Drilling/blob/b706adbd8a3a132e62101ea1983b0af78eb68f41/Drilling.Common/Log/CLogManager.cs#L946-L974), [UTF-8 읽기](https://github.com/kjuws10-rgb/A3Drilling/blob/b706adbd8a3a132e62101ea1983b0af78eb68f41/Drilling.Common/Log/CLogManager.cs#L1403-L1452), [뷰어 표시](https://github.com/kjuws10-rgb/A3Drilling/blob/b706adbd8a3a132e62101ea1983b0af78eb68f41/Drilling.UI/Views/CMonitorLogViewerView.xaml#L61-L72).

## 2. 한 행을 어떤 순서로 읽는가

파일의 형식 표지는 다음과 같다. 쉼표로 나열한 열 이름 행이 아니다.

```text
# A3 Power Correction Log | TextLog/1
```

각 기록은 **한국어 요약 한 행 + 상세 이름·값 정보**로 구성한다. 요약에서는 실행 경로, Head 또는 실행 전체, 측정·계산·결과·상태를 먼저 읽는다. 뒤의 `key="값"` 정보는 정확한 숫자와 문맥을 찾아볼 때 사용한다. 값은 JSON 문자열 규칙으로 이스케이프하고 빈 값은 생략한다. 원래 값에 개행·탭·따옴표가 있어도 기록 하나가 여러 이벤트 행으로 쪼개지지 않도록 한다. 0 W·0도·false는 빈 값과 다르다.

아래는 **요약 앞부분의 설명용 합성 예시**다. 실제 측정 자료가 아니며, 길이를 줄이기 위해 뒤의 이름·값 부분은 생략했다.

```text
[시각] [수동] [Recipe=DEMO] [H01] [측정] 목표 1.1 W / 실측평균 1 W / 오차 -0.1 W / 판정 LOW; 요청각 30° / 관측각 30°
[시각] [수동] [Recipe=DEMO] [H01] [보정계산] 근거1 30°/1 W, 근거2 20°/0.8 W → 1°당 변화 +0.02 W/deg → 현재 실측각 30° → 목표 1.1 W의 선택각 35° (요구회전 +5°); 유효한 관측 두 점으로 목표 각도 추정
```

실제 행은 ` | ` 뒤에 `RunId="..." Recipe="..."` 등의 상세 필드가 이어진다. 한국어 요약은 개행·탭·구분 기호를 가시적인 문자로 바꿀 수 있으며, 원래 문자열은 뒤의 JSON 이스케이프 값에서 복원한다. [행 구성·빈 값 생략](../../Drilling.File/PowerTable/CPowerUnifiedLogFile.cs#L205-L236), [한국어 측정·계산 설명](../../Drilling.File/PowerTable/CPowerUnifiedLogFile.cs#L238-L297), [요약의 문자 처리](../../Drilling.File/PowerTable/CPowerUnifiedLogFile.cs#L303-L315).

| 먼저 볼 내용 | 읽는 방법 |
|---|---|
| 측정 | 목표 W, 실측 평균 W, signed 오차, 시도 판정과 요청·관측 각도를 확인 |
| 보정 계산 | 두 근거점, 1도당 관측 W 변화, 선택 방식, 다음 후보, 요구 회전량을 확인 |
| 결과 | Head의 마지막 측정 결과와 최종 상태를 확인 |
| 저장·종료 | Table 저장, Recipe 저장, Release가 어느 단계까지 성공했는지 확인 |
| 상세 이름·값 | Recipe·RunId·Trigger·숫자의 원문과 원시 읽기 배열을 확인 |

같은 Recipe를 두 번 실행해도 RunId는 다르다. 한 실행 안에서도 여러 Head가 병렬로 진행되므로 시각과 RunId·Head를 함께 읽는다. 파일 추가 순서가 모든 사건의 발생 순서는 아니다. `Sequence`도 측정 근거와 생명주기의 범위가 다르므로 숫자 하나만으로 전체 순서를 다시 정렬하지 않는다.

`TimestampUtc`는 해당 이벤트 또는 결과 행의 기록 시각이며, 결과 행은 배치를 만든 시각을 사용한다. 마지막 센서 읽기 시각은 `LastReadCompletedUtc`다. `BatchCapturedUtc` 역시 전체 보정·Recipe·Release가 끝났다는 시각이 아니다. 모든 근거 행에 붙는 `HeadState`는 배치를 만들 때의 최종 Snapshot 상태이며 이벤트 당시 상태를 소급해서 뜻하지 않는다.

## 3. 어떤 실행이 같은 로그에 들어가는가

| 실행 | Source | ExecutionMode | Trigger |
|---|---|---|---|
| Manual → Power Measure → START | `POWER_MEASURE_RUN` | `MANUAL` | `MANUAL_POWER_PANEL` |
| AUTO에서 Stage TPM ABLE 수신 | `POWER_MEASURE_RUN` | `AUTO` | `STAGE_TPM` |
| Monitor → Power Meter → START | `MONITOR_POWER_TUNE` | `MANUAL` | `MONITOR_START` |

```mermaid
flowchart LR
  MAN["Manual Power Measure START"] --> RUN["공통 PowerMeasure Run"]
  AUTO["AUTO / Stage TPM ABLE"] --> RUN
  MON["Monitor Power Meter START"] --> TUNE["기존 Monitor 튜닝"]
  RUN --> LOG["Log/PowerMeasure/PowerCorrection.log"]
  TUNE --> LOG
  LOG --> FRONT["앞부분: 사람이 읽는 한국어 요약"]
  LOG --> BACK["뒷부분: 정확한 이름·값 정보"]
  VIEW["Main TPM 카드 클릭"] --> READ["읽기 전용 현황 / 새 실행 없음"]
```

`ExecutionMode`의 MANUAL/AUTO와 `ToleranceMode`의 ROUGH/FINE/DETAIL은 다른 정보다. `Head`는 1부터, `Sensor`는 내부 PowerMeter 번호인 0부터 시작한다. Monitor는 ATT와 센서를 독립 선택하므로 둘의 번호가 항상 같다고 계산하면 안 된다.

공통 Run은 실행할 Recipe를 고정한다. Monitor의 Recipe는 시작 시 선택된 식별자 문맥이며, Recipe 파일을 보정·저장했다는 증명이 아니다. Simulation도 별도 문맥이다. 공통 서비스는 PowerMeter·ATT·Automation 설정이 관여하고, Monitor는 선택 센서·ATT의 가상 여부를 기록한다. 혼합 장치에서는 `Simulation=true`를 모든 실제 출력이 차단됐다는 뜻으로 읽지 않는다.

Monitor `GET POWER/READ POWER` 단발 진단, 배경 상태 표시, Main의 읽기 전용 TPM 창, Manual의 Stage 이동은 보정 실행으로 기록하지 않는다. 기존 예약 `RunPowerCheckStep`도 현재 캐시 값을 남기는 단계이며 목표 W를 맞추는 반복이 아니다. [Manual 실행 연결](https://github.com/kjuws10-rgb/A3Drilling/blob/b706adbd8a3a132e62101ea1983b0af78eb68f41/Drilling.UI/Menu/Menus/CMenuManual.cs#L6284-L6322), [AUTO TPM 연결](https://github.com/kjuws10-rgb/A3Drilling/blob/b706adbd8a3a132e62101ea1983b0af78eb68f41/Drilling.UI/CRootView.cs#L3151-L3162), [Monitor 명령 분기](https://github.com/kjuws10-rgb/A3Drilling/blob/b706adbd8a3a132e62101ea1983b0af78eb68f41/Drilling.UI/Menu/Menus/CMenuMonitor.cs#L5542-L5580).

## 4. 공통 서비스: 1도당 출력 변화와 다음 각도의 근거

Manual Power Measure와 AUTO TPM의 보정 서비스는 같다. Table에서 유일한 시작 각도를 얻으면 이동 후 위치를 확인한다. 시작값을 얻지 못하면 현재 ATT에서 첫 측정을 시작하며 첫 이동을 생략한다. 이후 출사 → 안정화 → 지정 횟수 읽기 → OFF → 냉각 → 평균·허용오차 판정 순서다.

```mermaid
flowchart TD
  START["Table 시작값 또는 현재 ATT"] --> MEASURE["기존 이동·위치 확인 / 안정화 / 읽기 / OFF·냉각"]
  MEASURE --> CHECK{"목표 허용오차 이내인가"}
  CHECK -->|예| FINISH["Finish 확인 / Head Table 저장 조건 검사"]
  CHECK -->|아니오| LIMIT{"최대 시도인가"}
  LIMIT -->|예| NG["NG / Table 미저장"]
  LIMIT -->|아니오| BR{"목표 양쪽의 관측점이 있는가"}
  BR -->|예| BI["Bracket 보간"]
  BR -->|아니오| SEC["가능하면 Secant 추정 / 제한 뒤 미방문 검사"]
  SEC --> VALID{"유효한 새 후보인가"}
  VALID -->|예| MEASURE
  VALID -->|아니오| PROBE["best 주변 ±10도부터 탐색 / 기울기 계산에 사용 안 함"]
  BI --> MEASURE
  PROBE --> MEASURE
```

```text
signed 오차 = 실측 평균 W − 목표 W
OK 조건 = abs(signed 오차) <= 허용오차 W

근거점 (θ1, P1), (θ2, P2)의 관측 기울기:
s = (P2 − P1) / (θ2 − θ1) [W/deg]

선형 추정 후보:
θnext = θ1 + (목표 W − P1) × (θ2 − θ1) / (P2 − P1)
```

예를 들어 설명용 합성 관측값이 20도에서 0.8 W, 30도에서 1.0 W라면 두 점 사이 기울기는 +0.02 W/deg다. 목표가 1.1 W인 선형 추정은 35도가 된다. 이것은 두 점으로 다음 후보를 정한 근거이며 **앞으로 1도를 움직일 때마다 반드시 0.02 W가 변한다는 장비 고정계수는 아니다.** 실제 다음 출력은 다시 측정한다.

- **Bracket:** 목표 W보다 낮은 점 중 가장 높은 W와, 높은 점 중 가장 낮은 W 사이를 보간한다. 0~360도로 제한하며 별도 미방문 검사가 없다.
- **Secant:** 절대오차가 가장 작은 점과 인접 유효점의 signed 기울기로 추정한다. 먼저 범위를 제한한 뒤 유한값·미방문 여부를 검사한다.
- **Probe:** 유효한 기울기 추정을 쓸 수 없으면 best 기준 +10, −10, +20, −20도 등의 후보를 찾는다. 참고 기울기가 기록돼도 그 값으로 나누어 Probe 각도를 만든 것은 아니다.
- **새 각도 없음:** 방문하지 않은 후보를 찾지 못하면 best를 유지할 수 있으며, 최대 시도 안의 수렴을 보장하지 않는다.

기울기는 감소 곡선에서 음수일 수 있다. 서로 다른 각도에서 같은 W이면 0 W/deg를 관측값으로 보존할 수 있지만, 같은 각도의 두 점은 기울기가 미정이다. 로그는 `SlopeRole`로 실제 추정과 관측 참고용을 구분한다. 계산 범위 0~360도 제한은 Setting의 별도 SW Limit을 통과했다는 표지가 아니다. [공통 후보 계산](https://github.com/kjuws10-rgb/A3Drilling/blob/b706adbd8a3a132e62101ea1983b0af78eb68f41/Drilling.Common/Interface/CPowerMeasureService.cs#L272-L317).

공통 서비스의 계산 근거각은 `ACTUAL_READBACK`이다. 이는 측정 전에 장치 Snapshot에서 확인한 값이며, 안정화·여러 센서 읽기 동안 각도를 연속 추적하거나 독립 계측기로 물리 각도를 검증했다는 뜻은 아니다.

## 5. Monitor: 요청 각도로 계산하고 관측 각도는 따로 기록

Monitor START는 기존 별도 튜닝을 유지한다. 공통 서비스의 Secant·10도 Probe로 바꾸지 않는다. 계산에 사용하는 `AttPosition`은 요청한 `targetAtt`이며, 기록한 관측 각도로 기존 샘플을 치환하지 않는다.

```mermaid
flowchart TD
  INIT["기존 현재 위치 기반 초기 후보"] --> MOVE["기존 MoveAbs / 명령 응답 / 안정화"]
  MOVE --> READ["기존 센서 평균 / 관측 각도는 읽을 수 있을 때만 기록"]
  READ --> OK{"허용오차 이내인가"}
  OK -->|예| DONE["OK / 통합 로그 / Table·Recipe 저장 없음"]
  OK -->|아니오| MAX{"최대 시도인가"}
  MAX -->|예| NG["기존 WARN / 로그 NG"]
  MAX -->|아니오| BR{"부호가 다른 오차 쌍이 있는가"}
  BR -->|예| GUARD["가장 좁은 Bracket / 안쪽 여유를 둔 보간"]
  BR -->|아니오| DIR["방향 선택 / best와 해당 경계의 중간값"]
  GUARD --> POST["범위·소수 4자리 정규화 / 기측정 후보면 빈 구간 탐색"]
  DIR --> POST
  POST --> MOVE
```

| Monitor 로그의 근거 | 해석 |
|---|---|
| `REQUESTED_SETPOINT` | 두 근거점의 각도는 기존 요청값. 관측 확인각과 구분 |
| `MONITOR_GUARDED_BRACKET` | 가장 좁은 Bracket의 기존 여유 제한 적용 후 후보를 RawNext로 기록 |
| `MONITOR_BOUNDARY_BISECTION` | 기울기 등으로 방향을 정한 뒤 best와 그 방향 경계의 중간값을 기록 |
| `REQUESTED_ANGLE_DIRECTION` | 기울기를 방향 선택에 사용했다는 뜻. 그 값으로 최종 이동량을 선형 역산했다는 뜻은 아님 |
| `Clamped` | Monitor에서는 범위 제한 외에 소수 4자리 정규화·기측정 후보 대체 차이도 포함 |
| `Actual_ATT_deg` | 센서 읽기 전에 캡처한 유효·신선·InPosition 캐시 관측이 있을 때만 값이 있음 |

캐시의 신선도는 평균을 끝내고 로그 샘플을 만들 때 확인하므로, 긴 평균 측정 중 오래된 관측이 되면 Actual이 비어 있을 수 있다. 이동 명령 성공은 도착 fence가 아니다. 관측값이 없을 때 요청각을 실제 확인각으로 채우지 않으며, 기록을 위해 새 장치 질의나 추가 도착 대기를 넣지 않는다. [Monitor 계산 근거·관측 구분](https://github.com/kjuws10-rgb/A3Drilling/blob/b706adbd8a3a132e62101ea1983b0af78eb68f41/Drilling.UI/Menu/Menus/CMenuMonitor.PowerLogging.cs#L32-L100).

Monitor는 Table·Recipe를 저장하지 않는다. 시작·완료 상태는 해당 경로의 근거에 포함하고 공통 Run의 Recipe·Release 생명주기를 가짜로 만들지 않는다. 기존 WARN은 로그 결과에서 NG로 구분한다.

## 6. 결과와 저장·종료 상태를 함께 읽기

```mermaid
flowchart TD
  HEAD["공통 측정 / Head별 최종 결과"] --> TABLE{"목표 도달 및 Finish 성공인가"}
  TABLE -->|예| SAVE["실측 평균 W와 확인 각도로 Head Table 저장"]
  TABLE -->|아니오| SKIP["NG·ERROR·STOPPED / Table 미저장"]
  SAVE --> LOG["같은 .log에 측정 근거·Head 결과·현재 상태 추가"]
  SKIP --> LOG
  LOG --> ALL{"전체 Head와 Stage·취소 조건이 정상인가"}
  ALL -->|예| RECIPE["Recipe 저장 앞뒤 상태 추가"]
  ALL -->|아니오| RELEASE["OFF 및 Stage 사용권 정리 시도"]
  RECIPE --> RELEASE
  RELEASE --> END["최종 Release·오류 상태를 같은 .log에 추가"]
```

`EVIDENCE`는 완료 시도와 계산·이동·Head 정리의 근거다. `RESULT`는 Head의 마지막 측정·최종 상태를 한 행으로 요약한다. `LIFECYCLE`은 공통 Run의 준비·중지·오류·Recipe·Release 단계를 구분한다. 세 종류는 상세 이름·값 정보에 보존되며, 한국어 요약은 각 행의 역할을 먼저 보여준다.

- 목표 도달 샘플이 OK여도 Finish나 Table 저장이 실패하면 최종 Head는 ERROR일 수 있다.
- 여러 Head 중 하나의 Table이 저장된 뒤 다른 Head가 실패할 수 있다. Table·Recipe·로그 전체를 묶은 원자적 트랜잭션은 아니다.
- Recipe는 전체 측정 정상 완료 후 별도로 저장한다. Recipe 저장 전 로그 오류와 저장 뒤 로그 오류를 구분한다. 후자의 경우 Recipe는 이미 바뀌었을 수 있다.
- 준비·측정 오류와 정리·로그 오류가 함께 생기면 원인을 함께 보존한다. 로그 오류만 보고 기존 장치 오류가 없었다고 판단하지 않는다.
- 공통 Run에 들어가기 전 입력 검사·확인창 취소, Monitor 기록 객체 생성 전 Head·등록·설정 거부는 아직 보정 실행이 아니다. 이 경우와 시작 뒤 준비 실패·중지 기록을 구분한다.

[공통 저장 앞뒤 상태·예외 구분](https://github.com/kjuws10-rgb/A3Drilling/blob/b706adbd8a3a132e62101ea1983b0af78eb68f41/Drilling.Common/Interface/CPowerMeasureRun.cs#L128-L235).

## 7. 누적 파일·잠김·복원·다른 로그와의 관계

한 파일을 계속 추가하므로 같은 경로의 프로세스 간 Mutex와 파일 쓰기 핸들로 배치를 보호한다. 잠금 충돌의 기본 대기 범위는 5초이며, 디스크 입출력 전체가 반드시 5초 안에 끝난다는 보장은 아니다. 기존 파일은 텍스트 형식 표지와 마지막 줄의 완결 조건을 확인하고, 다른 형식에 임의로 이어 쓰거나 자동 초기화하지 않는다.

잡힌 쓰기·flush 오류는 가능한 경우 추가 전 길이로 되돌린다. 복원도 실패하면 `PowerLogRollbackFailed`를 보존하고 공통 Run의 자동 재시도를 중단한다. 파일 확인이 필요하며, 강제 종료·정전·외부 편집에 대한 파일 전체 원자성을 보장하지 않는다. 형식 표지·줄 끝 검사는 본문 모든 과거 기록의 무결성 검사·자동 복구가 아니다.

라이브 Station의 POWERMEASURE 행은 기존 날짜별 Trace 로그에 남길 수 있다. 그것은 이 단일 `.log`와 다른 경로이며, 제한된 라이브 큐의 포화·기록 함수 오류로 빠질 수 있다. 공통 Run의 장치 정리 시도 전에 느린 라이브 Station 디스크 쓰기를 기다리지 않도록 분리한 기존 경계를 유지한다.

기존 알람 원인 분석기는 특정 날짜별 Sequence·Station·Interface 등의 경로를 선택한다. 이번 `PowerMeasure/PowerCorrection.log`를 자동 원인 분석에 추가하는 작업은 포함하지 않는다. 로그 뷰어에서 직접 여는 것과 알람 분석기가 이 파일을 자동 수집하는 것은 다른 기능이다. [현재 알람 분석 수집 경로](https://github.com/kjuws10-rgb/A3Drilling/blob/b706adbd8a3a132e62101ea1983b0af78eb68f41/Drilling.UI/Menu/Menus/CAlarmCauseAnalysis.cs#L790-L849).

[배치 쓰기·길이 복원](../../Drilling.File/PowerTable/CPowerUnifiedLogFile.cs#L39-L98), [파일 잠금·텍스트 형식 검사](../../Drilling.File/PowerTable/CPowerUnifiedLogFile.cs#L317-L351).

## 8. 검증 범위

| 확인 영역 | 검증할 내용 | 확대 해석하면 안 되는 범위 |
|---|---|---|
| 텍스트 로그 | 고정 .log 경로, 형식 표지, 한국어 요약, 원문 메타데이터·이스케이프 복원, 빈 값·0 구분 | CSV 확장자만 바꾼 것으로 대체하지 않음 |
| 기존 보정 | 증가·감소·평탄 기울기, Bracket/Secant/Probe, Monitor의 별도 후보와 요청·관측 각도 | 새 수식·장치 조건을 만들었다는 주장 |
| 파일 보호 | 다중 실행 추가, 잠김, 다른 형식 거부, 쓰기 실패 시 길이 복원과 복원 실패 표시 | 정전·강제 종료의 원자성이나 전체 과거 본문 복구 |
| Evidence 하네스 | 실제 서비스·기록 형식·Table·writer와 순수 계산·합성 파일 | 장비 Session·센서·레이저·PLC·실기 정밀도 |
| Run 하네스 | 실제 거래 클래스 원문 추출과 managed 장치·Recipe 대체로 후속 저장·취소·예외 구분 | 실제 장비 Session과 Recipe 운영파일 인수검사 |
| 제품 빌드 | 현재 코드·XAML 컴파일 확인 | 장비 실행·현장 동작 합격 |
| 로그 뷰어 | UTF-8 .log 파일의 기존 열람 계약 | 실시간 tail 또는 새 알람 자동 분석 |

최종 텍스트 로그·보정·Monitor 하네스는 **64/64**, 실제 Run 거래 클래스와 관리형 장치·Recipe 대체 및 실제 텍스트 writer를 연결한 하네스는 **12/12**를 통과했다. 합계 **76개 검증 항목**이며, Monitor의 Raw 225° 기방문 후보가 157.5°로 대체되는 사례의 설명도 포함한다. 제품 Drilling.UI 빌드는 **오류 0 / 경고 0**이며 프로그램·PLC·레이저·벤더 DLL을 실행하지 않았다. 이전 버전의 통과 수를 이번 텍스트 형식의 시험 결과로 합산하지 않는다. 센서 정확도, ATT 물리 위치, 출력 OFF, Stage 핸드셰이크, 혼합 Simulation과 현장 파일 권한은 실제 장비에서 별도로 확인해야 한다.
