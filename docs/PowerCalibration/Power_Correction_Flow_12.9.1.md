# 파워 보정 결과와 계산 근거 통합 기록 · 12.9.1

수동 Power Measure, AUTO의 Stage TPM 시퀀스, Monitor의 Power Meter START 결과를 **하나의 CSV**에서 찾아보도록 정리한다. 보정 수식, 센서 읽기 횟수, 장비 이동·출사 조건을 바꾸는 작업은 아니다. 서로 다른 보정 경로와 요청 각도·관측 각도를 구분하여 기록하는 것이 목적이다.

기준 프로그램은 `12.9.0`, 원본 Commit은 `9864b096b93ac57652014d5b64393d6f3bd50097`이다. 이 문서의 GitHub 링크는 해당 원본에 고정한다. 12.9.1에서 추가한 구현은 저장소 안 상대 링크로 연결한다. 장비·레이저·벤더 DLL을 실행하여 검증한 문서가 아니며, 마지막 검증 항목의 가상 시험과 실기 확인 범위를 구분한다.

## 1. 파일은 어디에 생기고, 어떤 실행이 들어가는가

```text
<Config의 상위 폴더>/Log/PowerMeasure/PowerCorrection.csv

예: ConfigRoot가 <환경루트>/Config이면
    <환경루트>/Log/PowerMeasure/PowerCorrection.csv
```

여러 실행과 Head의 행을 같은 파일에 추가한다. 파일명으로 실행을 구분하는 대신 `RunId`로 묶고 `Source`, `ExecutionMode`, `Trigger`, `Recipe`로 찾는다. PowerTable의 교정값 파일과 이 로그 파일은 서로 다른 용도다. 로그 통합을 위해 기존 교정값이나 과거 결과 파일을 지우지 않는다. 새 `SaveReport`는 이 통합 파일에 연결되며, 별도의 실행별 요약·상세 CSV를 새로 만들지 않는다. [통합 저장 연결](../../Drilling.File/PowerTable/CPowerTableFile.cs#L32-L39), [경로 계산](../../Drilling.File/PowerTable/CPowerUnifiedLogFile.cs#L25-L32).

| 사용자가 한 작업 | Source | ExecutionMode | Trigger | 계산 경로 |
|---|---|---|---|---|
| Manual → Power Measure → START | `POWER_MEASURE_RUN` | `MANUAL` | `MANUAL_POWER_PANEL` | 여러 Head를 공통 보정 서비스로 실행 |
| AUTO에서 Stage의 TPM ABLE 요청 | `POWER_MEASURE_RUN` | `AUTO` | `STAGE_TPM` | 같은 공통 서비스를 Stage 핸드셰이크 안에서 실행 |
| Monitor → Power Meter → START | `MONITOR_POWER_TUNE` | `MANUAL` | `MONITOR_START` | 선택한 ATT·PowerMeter의 기존 Monitor 튜닝 |

`ExecutionMode`는 실행 방법이다. `ROUGH/FINE/DETAIL`은 허용오차와 시도 횟수를 고르는 측정 조건이며, 이 실행 모드와 다르다. `Simulation` 역시 별도 정보다. AUTO라는 이유만으로 실장비이고 MANUAL이라는 이유만으로 가상 장비인 것은 아니다.

```mermaid
flowchart LR
  MP["Manual Power Measure START"] --> MC["공통 Run / MANUAL / MANUAL_POWER_PANEL"]
  ST["Stage TPM ABLE / AUTO 시퀀스"] --> AC["공통 Run / AUTO / STAGE_TPM"]
  MO["Monitor Power Meter START"] --> MT["Monitor 기존 튜닝 / MANUAL / MONITOR_START"]
  MC --> LOG["Log/PowerMeasure/PowerCorrection.csv"]
  AC --> LOG
  MT --> LOG
  VIEW["Main TPM 카드 클릭"] --> RO["읽기 전용 현황 창 / 새 실행 없음"]
  GET["Monitor GET POWER"] --> DIAG["단발 진단 / 보정 CSV 대상 제외"]
```

Manual은 선택된 Recipe를 읽고 공통 Run을 생성한다. AUTO는 Stage TPM 시퀀스에서 Prepare → Measure → Save를 실행하고 마지막에 Release한다. 시퀀스 카드의 `TPM_MEASURE` 클릭은 읽기 전용 창을 열어 기존 Snapshot을 표시하며, 별도 측정을 시작하지 않는다. [Manual 연결](https://github.com/kjuws10-rgb/A3Drilling/blob/9864b096b93ac57652014d5b64393d6f3bd50097/Drilling.UI/Menu/Menus/CMenuManual.cs#L6284-L6322), [AUTO 연결](https://github.com/kjuws10-rgb/A3Drilling/blob/9864b096b93ac57652014d5b64393d6f3bd50097/Drilling.UI/CRootView.cs#L3150-L3161), [TPM 시퀀스](https://github.com/kjuws10-rgb/A3Drilling/blob/9864b096b93ac57652014d5b64393d6f3bd50097/Drilling.Common/Station/CStationProcess.cs#L5836-L5869), [읽기 전용 창](https://github.com/kjuws10-rgb/A3Drilling/blob/9864b096b93ac57652014d5b64393d6f3bd50097/Drilling.UI/Menu/Menus/CMenuMain.cs#L2299-L2316).

다음 작업은 보정 실행으로 새 행을 만들지 않는다.

- Monitor의 `GET POWER/READ POWER`: 센서 값을 한 번 읽는 진단이다.
- 배경 상태 표시와 Main의 읽기 전용 현황 창: 보관된 상태를 표시한다.
- Manual Power 화면의 Stage 이동: 측정 위치를 준비하는 별도 이동이다.
- 기존 `RunPowerCheckStep`: 현재 캐시 값을 남기는 예약 단계이며, 목표 W를 맞추는 보정 반복이 아니다.
- Default Offset에서 PowerTable을 조회하여 ATT를 설정하는 작업: 측정 피드백으로 PowerTable을 갱신하는 이 보정 실행과 다르다.

[Monitor 명령 분기](https://github.com/kjuws10-rgb/A3Drilling/blob/9864b096b93ac57652014d5b64393d6f3bd50097/Drilling.UI/Menu/Menus/CMenuMonitor.cs#L5535-L5573), [예약 PowerCheck](https://github.com/kjuws10-rgb/A3Drilling/blob/9864b096b93ac57652014d5b64393d6f3bd50097/Drilling.Common/Station/CStationProcess.cs#L1151-L1155).

## 2. CSV를 읽을 때 먼저 구분할 값

| 정보 | 의미와 읽는 방법 |
|---|---|
| `RunId` | 한 번의 보정 실행을 묶는 식별자. 같은 Recipe를 다시 측정해도 다른 실행이다. |
| `Source/ExecutionMode/Trigger` | 어느 보정 엔진을 어떤 방법으로 시작했는지 구분한다. 화면을 다시 연 행을 측정으로 세지 않는다. |
| `Recipe` | 공통 Run은 실행할 Recipe를 고정한다. Monitor는 시작할 때 선택된 Recipe 문맥을 기록하며, 이 기록이 Recipe 저장 실행을 뜻하지는 않는다. |
| `Head` | 1부터 시작하는 Head 번호. Monitor에서는 선택한 ATT 번호에 1을 더한 값이다. |
| `Sensor` | 프로그램 내부의 0부터 시작하는 PowerMeter 번호. Monitor에서는 ATT와 센서 번호를 독립 선택할 수 있다. |
| `Simulation` | 해당 실행 경로가 판단한 가상 장치 여부. 혼합 설정에서는 모든 장치가 가상이라는 보장이 아니다. |
| `Requested_ATT_deg` | 이동을 요청한 각도. 명령 성공·실제 위치 도착·측정 당시 위치와 구분한다. |
| `Actual_ATT_deg` | 읽을 수 있는 장치 Snapshot에서 관측한 각도. 값이 없으면 요청 각도로 대체하지 않는다. |
| `ReferenceAngleBasis` | 공통 서비스의 `ACTUAL_READBACK`과 Monitor의 `REQUESTED_SETPOINT`를 구분한다. |
| `Power_W/Diff_W` | 완료된 시도의 평균 W와 `평균 W − 목표 W`인 부호 있는 오차다. |
| `Readings_W` | 해당 평균을 만든 원시 읽기값 목록. 시도 도중 실패하여 평균이 만들어지지 않은 목록까지 보장하는 필드는 아니다. |
| `LastReadCompletedUtc` | 완료된 시도의 마지막 유효 센서 읽기가 반환된 직후 시각. OFF·냉각 뒤 행을 만든 시각과 다르다. |
| `ToleranceMode` | `ROUGH/FINE/DETAIL` 측정 조건. `ExecutionMode`와 별도다. |
| `RunStartedUtc/BatchCapturedUtc` | 실행 시작 시각과 이번 파일 추가 배치를 만든 시각. `BatchCapturedUtc`는 전체 실행·Recipe·Release가 끝났다는 시각이 아니다. |
| `HeadState` | 해당 배치를 만들 때의 최종 Head Snapshot 상태. 모든 근거 행에 붙을 수 있으며, 각 이벤트 발생 당시의 상태를 뜻하지 않는다. |

Head가 없는 실행 전체의 상태 행을 읽을 때 빈 Head·Sensor를 임의로 Head 1 또는 Sensor 0으로 해석하지 않는다. `Sequence`는 행 종류별로 쓰이는 순번의 범위를 함께 읽고, 실행의 저장 순서를 비교할 때는 `RunId`, 행 종류, 이벤트와 UTC를 함께 확인한다.

`RecordKind`로 구분하는 세 종류의 행은 역할이 다르다.

| 행 종류 | 무엇을 보여주는가 | 이것만으로 확인할 수 없는 것 |
|---|---|---|
| `EVIDENCE` | 시작값, 이동 요청, 완료 측정, 다음 각도 계산의 두 점·기울기·후보, Head 정리와 Table 저장 근거 | Recipe 저장과 Stage 전체 핸드셰이크 완료 |
| `RESULT` | Head마다 마지막 측정·상태를 한 행으로 요약. 모든 완료 시도는 `EVIDENCE`의 `MEASURED`에서 확인 | 목표에 도달했다고 해서 후속 파일 저장도 성공했다는 판단 |
| `LIFECYCLE` | 준비·중지·오류·Report·Recipe 저장·Release 단계 | 행이 없다는 이유만으로 해당 단계가 실행되지 않았다는 판단 |

현재 통합 CSV는 **53열**이다. 측정 근거 40열에 행 종류와 실행 조건 13열을 붙인다. 모든 필드를 따옴표로 감싸고, 따옴표·개행이 있는 메시지도 CSV 규칙으로 기록한다. 수치는 환경 언어와 무관한 형식을 사용한다. 아래는 운영 레코드가 아닌 코드의 헤더 계약이다.

```text
SchemaVersion,RunId,Sequence,TimestampUtc,Elapsed_ms,Recipe,Origin,Head,Sensor,Simulation,
Event,Attempt,Target_W,Tolerance_W,Requested_ATT_deg,Actual_ATT_deg,Power_W,Diff_W,Result,Readings_W,
Method,Ref1_Attempt,Ref1_ATT_deg,Ref1_W,Ref2_Attempt,Ref2_ATT_deg,Ref2_W,Ref_Delta_deg,Ref_Delta_W,
Slope_W_per_deg,RawNext_ATT_deg,Next_ATT_deg,RequestedDelta_ATT_deg,Clamped,ProbeStep_deg,TableSource,Detail,
LastReadCompletedUtc,SlopeRole,ReferenceAngleBasis,
RecordKind,ExecutionMode,Trigger,RunStartedUtc,BatchCapturedUtc,HeadState,
Settle_ms,MeasureCount,Interval_ms,MaxAttempts,Cooling_ms,Source,ToleranceMode
```

파일의 물리적 행 순서만으로 사건 발생 순서를 판단하지 않는다. 한 배치는 근거 행 → Head 결과 행 → 후속 상태 행 순으로 구성될 수 있다. 근거 순번과 생명주기 순번은 서로 다른 범위이고, `RESULT`에는 같은 의미의 순번을 임의 생성하지 않는다. [근거 필드](../../Drilling.Common/Interface/CPowerMeasureEvidence.cs#L39-L76), [통합 필드·행 구성](../../Drilling.File/PowerTable/CPowerUnifiedLogFile.cs#L14-L22), [세 종류의 행](../../Drilling.File/PowerTable/CPowerUnifiedLogFile.cs#L98-L155).

`RESULT.TimestampUtc`는 마지막 센서 읽기 시각이 아니라 `BatchCapturedUtc`에 해당하는 배치 생성 시각이다. 실제 마지막 읽기 시각은 `LastReadCompletedUtc`, 완료 측정 행이 만들어진 시각은 `EVIDENCE.TimestampUtc`로 확인한다. 목표 도달 후 Table 저장이 실패하면 완료 시도의 `Result=OK`와 최종 Head의 `HeadState=ERROR`가 함께 나타날 수 있으며, 서로 다른 판정 단계를 보여주는 값이다.

## 3. 공통 Power Measure는 어떻게 다음 각도를 고르는가

Manual Power Measure와 AUTO TPM은 같은 보정 서비스를 사용한다. Head별 전용 센서와 Stage Y 정지 조건 등을 먼저 검사하고, Head를 CENTER로 준비한다. 측정은 Head별로 진행되며 성공한 Head의 Table이 다른 Head보다 먼저 갱신될 수 있다.

```mermaid
flowchart TD
  PRE["Head와 센서 경로 / Stage Y 정지 / 출사 준비 확인"] --> START["PowerTable의 유일한 시작값 조회"]
  START --> HAS{"시작 추정 각도가 있는가"}
  HAS -->|예| MOVE["ATT 이동 요청 후 현재 위치 확인"]
  HAS -->|아니오| CUR["현재 ATT를 읽고 첫 측정 / 첫 이동 없음"]
  MOVE --> MEAS["출사 / 안정화 / 지정 횟수 읽기 / OFF / 냉각"]
  CUR --> MEAS
  MEAS --> AVG["평균 W / signed 오차 / 허용오차 판정"]
  AVG --> OK{"목표 허용오차 이내인가"}
  OK -->|예| END["Finish 확인 후 Head Table 저장 조건 검사"]
  OK -->|아니오| LIMIT{"최대 시도에 도달했는가"}
  LIMIT -->|예| NG["NG / Table 저장 안 함"]
  LIMIT -->|아니오| BR{"목표 W 양쪽 관측점이 있는가"}
  BR -->|예| BI["Bracket 선형 보간 / 0~360도 제한"]
  BR -->|아니오| SEC["가장 좋은 점과 인접 유효점의 Secant 추정"]
  SEC --> CHECK{"제한 후 후보가 유한하고 미방문인가"}
  CHECK -->|예| MOVE
  CHECK -->|아니오| PROBE["best 기준 +10 / -10 / +20 / -20 등 탐색"]
  BI --> MOVE
  PROBE --> MOVE
```

첫 시작 각도는 Table의 유일한 목표 W 일치점 또는 유일한 보간 구간에서 구한다. 파일이 없거나 후보를 유일하게 정하지 못하면 현재 ATT에서 첫 측정을 시작한다. 이 시작값 조회와 일반 PowerTable 역변환의 단조성·범위 검사는 다른 정책이다. [시작값 조회](https://github.com/kjuws10-rgb/A3Drilling/blob/9864b096b93ac57652014d5b64393d6f3bd50097/Drilling.File/PowerTable/CPowerTableFile.cs#L150-L183), [엄격한 일반 역변환](https://github.com/kjuws10-rgb/A3Drilling/blob/9864b096b93ac57652014d5b64393d6f3bd50097/Drilling.File/PowerTable/CPowerTableFile.cs#L69-L136).

각 시도의 판정식은 다음과 같다.

```text
평균 W = 완료한 읽기값의 산술평균
signed 오차 = 평균 W − 목표 W
OK 조건 = abs(signed 오차) <= 허용오차 W

두 관측점 (θ1, P1), (θ2, P2)의 기울기:
s = (P2 − P1) / (θ2 − θ1) [W/deg]

선형 추정 후보:
θnext = θ1 + (목표 W − P1) × (θ2 − θ1) / (P2 − P1)
```

`W/deg`는 두 점 사이의 관측 기울기다. **1도를 움직이면 항상 이 W만큼 바뀐다는 장비 고정계수가 아니다.** 증가 곡선과 감소 곡선에서 부호가 다르며, 비선형 구간에서는 다음 점의 실제 출력이 예상과 다를 수 있다.

- **Bracket:** 목표보다 낮은 W 중 가장 높은 점과, 목표보다 높은 W 중 가장 낮은 점으로 보간한다. 후보를 0~360도로 제한하고 반환한다. 이 분기에는 별도의 미방문 검사가 없다.
- **Secant:** 절대오차가 가장 작은 점과 각도가 가깝고 유효한 W 차이를 갖는 다른 점으로 추정한다. 먼저 0~360도로 제한한 뒤 유한값·미방문 조건을 검사한다.
- **Probe:** 유효한 추정이 없으면 best의 주변을 ±10도부터 넓혀 찾는다. 기록에 참고 기울기가 있더라도 Probe의 각도는 그 값으로 나누어 정하지 않는다.
- **새 각도 없음:** 탐색 후보가 모두 방문한 값이면 best 각도를 유지한다. 최대 시도 안의 수렴을 보장하는 분기는 아니다.

서로 다른 각도에서 같은 W를 측정하면 `0 W/deg`를 관측값으로 남길 수 있다. 같은 각도라면 기울기는 정의되지 않아 비워 둔다. `SlopeRole`이 `OBSERVATION_ONLY`이면 참고 정보이며, `ANGLE_ESTIMATE`와 구분한다. `Clamped`는 계산 범위 0~360도에 대한 정보로, 별도 Setting의 더 좁은 ATT SW Limit을 통과했다는 표지가 아니다.

[원래 측정·판정 순서](https://github.com/kjuws10-rgb/A3Drilling/blob/9864b096b93ac57652014d5b64393d6f3bd50097/Drilling.Common/Interface/CPowerMeasureService.cs#L104-L224), [원래 후보 계산](https://github.com/kjuws10-rgb/A3Drilling/blob/9864b096b93ac57652014d5b64393d6f3bd50097/Drilling.Common/Interface/CPowerMeasureService.cs#L230-L257).

## 4. Monitor START는 같은 계산을 쓰는가

Monitor에는 기존의 별도 튜닝이 있다. 통합 기록을 추가해도 이를 공통 서비스의 알고리즘으로 바꾸지 않는다. ATT와 센서를 하나씩 선택하고, 기존 명령과 안정화·평균 측정 순서를 그대로 따른다.

```mermaid
flowchart TD
  START["Monitor START / 선택 ATT와 센서 및 설정 고정"] --> FIRST{"첫 시도인가"}
  FIRST -->|예| INIT["기존 현재 위치 기반 초기 후보"]
  FIRST -->|아니오| BR{"오차 부호가 다른 두 점이 있는가"}
  BR -->|예| GUARD["가장 좁은 Bracket / 내부 여유를 둔 보간"]
  BR -->|아니오| DIR["best의 탐색 방향 선택 / 해당 경계와의 중간값"]
  GUARD --> NORMAL["범위 제한 / 소수 4자리 / 기측정 후보 대체"]
  DIR --> NORMAL
  INIT --> MOVE["기존 MoveAbs 요청 / 명령 응답"]
  NORMAL --> MOVE
  MOVE --> SETTLE["기존 안정화 시간 / 캐시 각도는 관측 가능할 때만 기록"]
  SETTLE --> READ["기존 센서 읽기 횟수와 간격 / 평균 W"]
  READ --> SAMPLE["계산용 샘플 각도는 요청값 유지"]
  SAMPLE --> OK{"허용오차 이내인가"}
  OK -->|예| DONE["OK / 통합 CSV 기록 / Table 및 Recipe 저장 없음"]
  OK -->|아니오| MAX{"최대 횟수인가"}
  MAX -->|아니오| FIRST
  MAX -->|예| NG["목표 미도달 / 기존 WARN 결과 / 통합 CSV 기록"]
```

Monitor는 오차 부호가 다른 쌍 중 각도 간격이 가장 좁은 Bracket을 고른다. 보간 후보가 끝점에 너무 붙으면 구간 안쪽으로 제한한다. Bracket이 없으면 best와 인접점의 기울기 등으로 이동 **방향**을 정하고 해당 방향의 경계와 best 사이 중간값을 후보로 삼는다. 후보가 이미 측정된 각도면 가장 큰 빈 구간의 중간값을 찾는다. 공통 서비스의 Secant 후보·10도 Probe와 같은 계산이라고 해석하면 안 된다. [Monitor 실행](https://github.com/kjuws10-rgb/A3Drilling/blob/9864b096b93ac57652014d5b64393d6f3bd50097/Drilling.UI/Menu/Menus/CMenuMonitor.cs#L5844-L5970), [Monitor 후보·Bracket](https://github.com/kjuws10-rgb/A3Drilling/blob/9864b096b93ac57652014d5b64393d6f3bd50097/Drilling.UI/Menu/Menus/CMenuMonitor.cs#L6134-L6207), [방향·중복 후보 처리](https://github.com/kjuws10-rgb/A3Drilling/blob/9864b096b93ac57652014d5b64393d6f3bd50097/Drilling.UI/Menu/Menus/CMenuMonitor.cs#L6229-L6365).

원래 Monitor 샘플의 `AttPosition`은 이동을 요청한 `targetAtt`다. 12.9.1의 기록은 요청 각도와 추가로 읽을 수 있는 관측 각도를 구분하고, 기존 계산용 샘플을 관측 각도로 바꾸지 않는다. 따라서 Monitor의 다음 각도 근거점은 `ReferenceAngleBasis`를 확인해야 한다.

Monitor의 `MONITOR_GUARDED_BRACKET`은 이미 기존 구간 여유 제한을 적용한 후보를 `RawNext`로 기록한다. `MONITOR_BOUNDARY_BISECTION`은 best와 선택 경계 사이의 중간값이 `RawNext`다. 이후 소수 4자리 정규화와 기방문 후보 대체를 거친 값이 `Next`가 되므로, **Monitor의 `Clamped=true`는 반올림·대체 후보 차이도 포함한다.** 공통 서비스의 0~360도 범위 제한만을 뜻한다고 확대 해석하지 않는다. 기울기 역할도 `REQUESTED_ANGLE_ESTIMATE`, `REQUESTED_ANGLE_DIRECTION`, `OBSERVATION_ONLY`를 구분한다. [Monitor 계산 근거 기록](../../Drilling.UI/Menu/Menus/CMenuMonitor.PowerLogging.cs#L32-L69).

MoveAbs의 성공 응답만으로 실제 도착을 확정하지 않는다. 기존 ATT 명령은 공유 Snapshot을 `LOADING`으로 무효화할 수 있다. 기록을 위해 기존 캐시를 읽을 때 새 유효 관측값이 없으면 Actual을 비워 두며, 기록 때문에 새 장치 질의나 추가 도착 대기를 넣지 않는다. 관측값이 있어도 센서 읽기 전후 내내 각도를 연속 측정했다는 뜻은 아니다. [요청값을 쓰는 원래 샘플](https://github.com/kjuws10-rgb/A3Drilling/blob/9864b096b93ac57652014d5b64393d6f3bd50097/Drilling.UI/Menu/Menus/CMenuMonitor.cs#L5900-L5940), [캐시 읽기와 명령 무효화](https://github.com/kjuws10-rgb/A3Drilling/blob/9864b096b93ac57652014d5b64393d6f3bd50097/Drilling.Common/Interface/CInterfaceManager.cs#L1079-L1118).

Monitor는 센서 평균 읽기 전에 Snapshot을 캡처하지만, 읽기를 끝낸 뒤 로그 샘플을 만들면서 유효성·2초 이내 신선도·InPosition을 검사한다. 긴 평균 측정 중 Snapshot의 나이가 늘면 Actual이 비어 있을 수 있다. 이는 도착 확인용 fence가 아니다. 기존 화면의 `WARN`은 통합 결과에서 `NG`로 분류하며 Table·Recipe 저장은 `NOT_APPLICABLE`이다. Monitor의 시작·종료 상태는 `EVIDENCE`에 포함되고, 공통 Run의 Recipe·Release `LIFECYCLE`을 Monitor에 가짜로 만들지 않는다. [관측 각도와 Monitor 결과](../../Drilling.UI/Menu/Menus/CMenuMonitor.PowerLogging.cs#L71-L100).

## 5. Table 저장, Recipe 저장, 로그 저장은 언제 다른가

```mermaid
flowchart TD
  MEASURE["공통 서비스의 완료 측정"] --> TARGET{"목표 도달 및 Head Finish 성공인가"}
  TARGET -->|예| TABLE["해당 Head PowerTable에 실측 W와 확인 각도 저장"]
  TARGET -->|아니오| NO["Head NG / ERROR / STOPPED / Table 미저장"]
  TABLE --> REPORT["통합 CSV에 EVIDENCE / RESULT / 현재 LIFECYCLE 추가"]
  NO --> REPORT
  REPORT --> ALL{"전체 Head OK이며 Stage·취소 오류 없는가"}
  ALL -->|예| RECIPE["Recipe Save 요청 기록 / Recipe ATT 저장 / 성공 또는 실패 기록"]
  ALL -->|아니오| RELEASE["출력 OFF 및 Stage 사용권 해제 시도"]
  RECIPE --> RELEASE
  RELEASE --> FINAL["준비 실패·중지·Recipe·Release 후속 상태를 같은 CSV에 추가"]
  MON["Monitor 튜닝 종료"] --> MONLOG["같은 CSV에 근거·결과·종료 상태 추가"]
  MONLOG --> NONE["Table / Recipe 저장 단계 없음"]
```

| 경계 | 공통 Power Measure | Monitor 튜닝 |
|---|---|---|
| 시작값 | Table 조회 또는 현재 ATT | 기존 현재 위치 기반 초기값 |
| 계산 근거각 | 측정 전 확인된 각도 | 기존 이동 요청 각도 |
| Head Table 저장 | 목표 도달과 Finish 성공 후 저장 가능 | 실행하지 않음 |
| 저장하는 Table W | 목표 W가 아닌 마지막 실측 평균 W | 해당 없음 |
| Recipe ATT 저장 | 전체 측정 정상 완료 후 별도 실행 | 실행하지 않음 |
| Release | 출력 OFF 및 Stage 사용권 정리 결과를 구분 | 기존 Monitor 취소·종료 처리 결과를 구분 |
| 통합 CSV | 측정 근거·요약과 뒤이은 상태를 같은 RunId로 추가 | 별도 Source와 Trigger로 같은 파일에 추가 |

한 Head의 Table이 저장된 뒤 다른 Head가 실패할 수 있다. 이때 일부 Table만 바뀌고 Recipe 저장은 진행되지 않을 수 있다. Table·Recipe·로그 전체를 하나의 원자적 트랜잭션으로 묶었다는 의미가 아니다. Table은 `R` 형식으로 실측 수치를 기록하고 Recipe는 기존 `0.####` 직렬화를 유지하므로 표시·저장 자릿수도 구분한다. [Table 저장](https://github.com/kjuws10-rgb/A3Drilling/blob/9864b096b93ac57652014d5b64393d6f3bd50097/Drilling.File/PowerTable/CPowerTableFile.cs#L186-L242), [Recipe 병합 저장](https://github.com/kjuws10-rgb/A3Drilling/blob/9864b096b93ac57652014d5b64393d6f3bd50097/Drilling.Common/Managers/CRecipeManager.cs#L112-L127).

공통 서비스의 Simulation 판정에는 PowerMeter·ATT·Automation 설정이 관여한다. Monitor는 선택한 센서·ATT 문맥을 구분한다. 가상 Table은 별도 Simulation 경로에 쓰지만, 기존 공통 Recipe 저장은 Simulation Head를 일괄 제외하는 기능이 아니다. 로그 통합으로 혼합 장치의 무출사나 별도 가상 Recipe 저장을 새로 보장하지 않는다.

공통 Run은 완료 측정의 근거·Head 결과를 저장한 뒤, Recipe와 Release의 후속 상태를 같은 파일에 추가한다. 이미 추가한 Head 결과를 매번 다시 쓰지 않고 후속 생명주기 행을 구분한다. 장치 정리에 실패했을 때는 그 오류와 파일 오류를 함께 보존한다. [Recipe 저장 앞뒤 기록](../../Drilling.Common/Interface/CPowerMeasureRun.cs#L128-L149), [작업 오류·Release·로그 오류의 구분](../../Drilling.Common/Interface/CPowerMeasureRun.cs#L151-L191), [후속 상태 추가 경계](../../Drilling.Common/Interface/CPowerMeasureRun.cs#L193-L235), [보고 계약](../../Drilling.Common/Interface/CPowerMeasureReport.cs#L3-L15).

## 6. 중지·오류와 기록 파일의 문제를 어떻게 읽는가

| 상황 | 확인할 기록과 해석 |
|---|---|
| 준비 단계에서 실패·취소 | 공통 Run의 `PREPARE_REQUEST`, `PREPARE_FAILED/PREPARE_STOPPED`, 뒤이은 Release 상태를 확인한다. 센서 시도 행이 없어도 준비 실패는 측정 성공이 아니다. |
| 측정 도중 센서 오류·취소 | 완료된 시도와 Head의 `ERROR/STOPPED`를 구분한다. 일부 읽기값만 받은 미완료 시도의 평균을 정상 결과로 만들지 않는다. |
| 목표에는 도달했지만 Finish 실패 | Table 저장 조건과 최종 Head 오류를 확인한다. 목표 도달 샘플의 OK와 종료 성공은 다르다. |
| Table 저장 실패 | 실측값·목표 도달과 `TABLE_SAVED` 여부를 따로 확인한다. |
| Recipe 저장 전 CSV 실패 | 해당 오류 때문에 후속 Recipe 저장으로 진행하지 못할 수 있다. 일부 Table이 이미 바뀌었을 수 있다. |
| Recipe 저장 뒤 CSV 실패 | Recipe는 이미 저장됐을 수 있다. 로그 쓰기 실패를 Recipe 자체의 저장 실패로 바꾸어 기록하지 않는다. |
| Release 실패와 로그 실패가 함께 발생 | 장치 정리 오류와 기록 오류를 함께 보존해야 한다. 로그 오류 때문에 실제 정리 실패가 감춰지지 않도록 구분한다. |
| 측정 오류와 종료·CSV 오류가 겹침 | 기존 측정 오류와 뒤이은 정리·기록 오류를 함께 확인한다. Monitor의 최종 파일 기록 실패도 기존 측정 상태·메시지를 유지하고 결합된 예외 원인을 보존한다. |
| Monitor 중지 | 기존 취소·ATT STOP 처리와 측정 종료를 구분한다. STOP 요청 기록은 물리 정지 완료의 독립 증명이 아니다. |
| 파일 잠김·권한·경로 문제 | 파일 기록 실패로 처리한다. 성공 기록이 없다는 사실만으로 장치·Recipe가 원복됐다고 판단하지 않는다. |
| 기존 CSV 헤더 불일치 | 다른 열 구조에 현재 행을 섞거나 기존 파일을 임의 초기화하지 않는다. 파일 형식을 확인한 뒤 별도로 조치한다. |

통합 CSV와 별도로 남기는 라이브 Station 표시는 가능한 범위의 기록이다. 제한된 큐가 포화되거나 Station 기록 함수가 실패하면 행이 빠질 수 있다. 장치 정리 전에 느린 Station 디스크 쓰기를 기다리지 않도록 분리하며, 정리 시도 뒤의 큐 대기 역시 완료 보장이 아니다. 통합 CSV의 파일 기록과 이 라이브 표시는 별도 저장 경로다.

여기서 준비 실패는 공통 Run에 진입한 뒤 `Prepare`에서 실패한 경우를 뜻한다. 사용자가 확인창에서 취소했거나 입력 검사에서 실행이 거절되면 아직 보정 Run이 아니다. Monitor도 Head 사용·장치 등록·설정 검사에서 거절되어 기록 객체를 만들지 못한 경우는 실행 미시작이며 CSV 행이 없다. 시작한 Monitor에서 뒤이은 오류·취소·종료 결과를 기록하는 범위와 구분한다.

파일이 잠겨 있으면 사용 중인 Excel 등에서 닫은 뒤 오류 원인을 확인한다. 기존 파일의 헤더가 다른 경우에는 확인 없이 열 이름만 바꾸거나 행을 이어 쓰지 않는다. 파일 오류 후 재실행은 새 보정·장치 동작을 포함할 수 있으므로, 현재 Table·Recipe·장치 정리 상태를 먼저 확인해야 한다.

통합 파일 기록의 실제 보호 범위는 다음과 같다.

- 배치의 행을 먼저 검사·변환한 다음, 같은 경로의 프로세스 간 Mutex와 파일 쓰기 핸들을 확보한다. 파일은 다른 읽기만 허용하며, 쓰기를 위한 잠금 충돌은 기본 5초의 대기 범위 안에서 다시 시도한다. 이 5초는 파일 전체 입출력의 최대 완료시간을 보장하는 값은 아니다.
- 비어 있는 파일에는 헤더를 한 번 쓴다. 기존 파일은 현재 53열 헤더와 같은지 확인하고, 파일 마지막이 LF로 끝나는지도 확인한다. UTF-8 BOM 및 동일 열의 인용·비인용 헤더를 허용하지만, 다른 schema에 자동 변환하여 이어 쓰지는 않는다.
- 쓰기·디스크 flush에서 잡힌 오류는 가능한 경우 추가 전 파일 길이로 되돌리고 오류를 보고한다. 복원도 실패하면 예외의 `PowerLogRollbackFailed` 정보를 남긴다. 공통 Run은 이 표지를 받으면 해당 Run의 자동 추가 재시도를 중단하며, 파일 확인 전 복구됐다고 가정하지 않는다.
- 헤더와 마지막 LF 검사는 **기존 본문 모든 레코드의 무결성 검사나 복구가 아니다.** 강제 종료·정전·다른 프로그램의 편집에 대한 파일 전체 원자성도 보장하지 않는다.

[배치 추가·복원 처리](../../Drilling.File/PowerTable/CPowerUnifiedLogFile.cs#L34-L94), [잠금·기존 파일 검사](../../Drilling.File/PowerTable/CPowerUnifiedLogFile.cs#L204-L245).

## 7. 검증 범위와 현장 확인 항목

이 문서는 장비 조건이나 두 보정 알고리즘을 통일했다고 주장하지 않는다. 12.7.0과 12.9.0의 공통 보정·Table·센서·두 UI 진입점 등 관련 11개 파일은 동일한 Git blob이지만, 12.9.0에는 Automation1 축 이름 검증 등 연결 조건의 변화가 있다. 계산 함수의 동일성과 전체 장비 동작의 동일성을 구분한다.

검증 도구의 실행 범위를 먼저 구분한다. 최종 수치와 실행 결과는 별도 검증 완료 후 추가하며, 도구가 있다는 사실이나 아래 시나리오 목록 자체는 통과 결과가 아니다.

| 검증 도구 | 실제로 사용하는 부분 | 대신 구현하거나 실행하지 않는 부분 |
|---|---|---|
| [PowerCalibrationEvidenceHarness](../../tests/PowerCalibrationEvidenceHarness/README.md) | 공통 측정 서비스·근거 형식·PowerTable·통합 CSV writer와 순수 계산·합성 파일 | 장비 세션은 차단하거나 가상 세션으로 대체. 센서·레이저·PLC·실제 ATT 정확도와 설비 인수검사는 미실행 |
| [PowerCalibrationRunHarness](../../tests/PowerCalibrationRunHarness/README.md) | 실제 `CPowerMeasureRun` 거래 클래스의 원문을 정확히 추출한 사본과 실제 측정 서비스·보고 계약으로 후속 상태·저장 순서 검사 | 실제 장비 Session과 Recipe 저장소는 managed stand-in. Stage I/F·Recipe 운영파일·장치 통신을 검증한 시험이 아님 |
| 제품 빌드 | 현재 제품 코드와 XAML 등의 컴파일·연결 확인 | 빌드 성공만으로 장비 실행·로그 디스크 장애의 모든 경우·현장 정밀도를 검증한 것은 아님 |

두 하네스는 서로 다른 경계를 검사한다. 원문 추출과 소스 SHA 대조가 있더라도 가상 장치에서의 거래 시험을 실제 장비 Session 시험으로 확대하지 않는다.

통합 담당이 수행한 **Run 거래 가상 검증은 12/12**을 통과했다. 준비 실패·해제 실패·로그 실패가 겹치는 경우의 원인 보존도 포함한다. 이는 장비 Session을 대체한 거래 클래스 시험의 결과이며, 실제 PLC·센서·Recipe 운영파일 인수 결과가 아니다. 실제 통합 writer를 연결한 거래 시험에서 단일 CSV의 결과·SAVED·RELEASED까지 함께 확인했다. Evidence·통합 writer·Monitor 관찰 하네스는 최종 **59/59**, Run 거래 하네스는 **12/12**을 통과했다. 합계 71개 가상 시나리오이며 장비 인수시험과 다르다. 공통 후보는 기존 식의 131개 이력, Monitor 관찰은 128개 이력을 대조했다. 최종 Drilling.UI 제품 빌드는 **오류 0 / 경고 0**이며, 프로그램·PLC·레이저·벤더 DLL을 실행하지 않았다. 이전 12.7.1의 시험 수를 이번 결과에 합산하지 않는다.

| 구분 | 검증 시나리오 |
|---|---|
| 진입 경로 | 세 Trigger가 같은 파일에 쌓이고 Source·Mode·Recipe·RunId가 섞이지 않는지 확인 |
| 번호 체계 | Head 1과 Sensor 0을 정확히 기록하고 Monitor의 서로 다른 ATT·센서 선택을 보존 |
| 공통 수학 | 증가·감소 응답, Bracket, Secant, Probe, 제한 후 기방문 후보를 기존 원식과 비교 |
| Monitor 수학 | 초기값·guarded Bracket·방향·경계 반분·최대 빈 구간의 기존 후보와 비교 |
| 기울기 해석 | ±W/deg, 평탄 응답의 0, 같은 각도의 미정, 계산용과 관측 참고용을 구분 |
| 각도 해석 | 요청값과 관측값을 다르게 주고, 관측값 없음·오래됨을 요청값으로 채우지 않는지 확인 |
| 결과와 상태 | 완료 시도·미완료 읽기·취소·준비 실패·Table 실패·Recipe 실패·Release 실패를 구분 |
| 저장 계약 | 한 파일의 헤더 한 번 작성, 세 행 종류, 후속 상태 추가, 잠김·헤더 불일치·오류 시 기존 내용 보존 |
| 실행 조건 | 기존 센서 명령 수·이동 후보·시간 설정·Table/Recipe 호출 조건을 유지하는지 확인 |
| 가상 경계 | Simulation 표시·별도 Table과 기존 Recipe 저장 조건을 각각 확인 |

실기 확인에는 센서 정확도·통신 지연·ATT 물리 위치·출력 OFF·Stage 핸드셰이크·혼합 Simulation·설비 인터락과 현장 파일 권한 검증이 남는다. 순수 함수와 합성 파일 시험을 통과해도 이 장비 항목의 합격을 뜻하지 않는다.
