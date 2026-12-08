# 파워미터 보정 흐름 — 12.7.1

문서 버전: **12.7.1** · 기준 프로그램: **Ver12.7.0** · 기준 소스: `c8fadf0b395fc32771f0c8a3aaabb8d9d972baf9` · 작성일: 2026-12-08

이 문서는 목표 출력 W에 맞도록 ATT 각도를 찾는 현재 동작과, 그 과정을 확인할 근거를 설명한다. 12.7.1 작업에서는 보정 알고리즘을 유지하고 근거 기록을 보완한다. 코드에서 확인한 절차이며, 장비 연결·레이저 출사·실제 보정 성공을 확인한 기록은 아니다. 예제 숫자는 모두 설명용 합성값이다.

## 1. 먼저 알아둘 기준

| 값 | 뜻과 단위 | 판단에 쓰는 위치 |
|---|---|---|
| Target | 사용자가 요구하거나 AUTO Setting에서 읽은 목표 출력, W | 각 측정 시도의 평균 출력과 비교 |
| Angle / θ | ATT 각도, deg(°) | 시작 각도, 이동 후보, 이동 후 위치 확인 |
| Power / P | 같은 각도에서 지정 횟수만큼 읽은 출력의 산술평균, W | OK/LOW/HIGH 판정과 다음 각도 계산 |
| Error | `P − Target`, W | 절댓값이 허용오차 이하면 OK |
| W/deg | **실제로 관측한 두 점**의 출력 차이를 각도 차이로 나눈 기울기 | 다음 후보 각도를 추정할 때 사용 |
| Stage Y | 파워 측정 중 0 mm 부근에서 정지해야 하는 별도 축 | 측정 허용 조건이며 보정 계산의 θ와 다름 |

W/deg는 장비에 고정된 상수로 선언되어 있지 않다. 현재 측정한 두 점의 관계로 후보를 계산하며, 각도가 커지면 반드시 W가 커진다고 가정하지 않는다. ROUGH/FINE/DETAIL도 10°/1°와 같은 고정 이동 간격의 이름이 아니다. 기본 허용오차와 최대 시도 횟수를 고른다. [계산 근거](https://github.com/kjuws10-rgb/A3Drilling/blob/c8fadf0b395fc32771f0c8a3aaabb8d9d972baf9/Drilling.Common/Interface/CPowerMeasureService.cs#L230-L257), [옵션 기본값](https://github.com/kjuws10-rgb/A3Drilling/blob/c8fadf0b395fc32771f0c8a3aaabb8d9d972baf9/Drilling.Common/Interface/CPowerMeasureService.cs#L267-L284)

| 모드 | 기본 허용오차 | 기본 최대 시도 |
|---|---:|---:|
| ROUGH | ±0.05 W | 8회 |
| FINE | ±0.01 W | 12회 |
| DETAIL | ±0.003 W | 18회 |

옵션의 `ToleranceW`·`MaximumAttempts`가 있으면 기본값 대신 쓴다. 서비스는 Head 1~8, 양의 유한 Target, 중복 없는 Head/전용 센서, 허용 모드, 시간·횟수 범위를 먼저 검사한다. AUTO는 Head별 Setting을 읽고, Head별 허용오차/최대 시도 키가 비어 있을 때만 공통 키를 참조한다. [입력 검사](https://github.com/kjuws10-rgb/A3Drilling/blob/c8fadf0b395fc32771f0c8a3aaabb8d9d972baf9/Drilling.Common/Interface/CPowerMeasureService.cs#L18-L28), [AUTO 대상 생성](https://github.com/kjuws10-rgb/A3Drilling/blob/c8fadf0b395fc32771f0c8a3aaabb8d9d972baf9/Drilling.Common/Interface/CPowerMeasureRun.cs#L20-L45)

## 2. 수동과 AUTO가 만나는 전체 흐름

수동 화면은 선택한 Head의 입력을 모아 실행 확인 후 공통 실행 객체를 호출한다. 실제 실행은 선택 Recipe를 다시 읽고 `CreateRun(..., automatic:false).Execute(...)`로 들어간다. 화면 생성자의 `simulation:true` 인자만 보고 수동 측정 전체가 Simulation이라고 판단하면 안 된다. 실제 실행 콜백은 장치 세션의 Head별 상태에 따라 Table 저장소를 고른다. [수동 입력·시작·정지](https://github.com/kjuws10-rgb/A3Drilling/blob/c8fadf0b395fc32771f0c8a3aaabb8d9d972baf9/Drilling.UI/Menu/Menus/CManualPowerMeasurePanel.cs#L157-L202), [수동 실행 연결](https://github.com/kjuws10-rgb/A3Drilling/blob/c8fadf0b395fc32771f0c8a3aaabb8d9d972baf9/Drilling.UI/Menu/Menus/CMenuManual.cs#L6284-L6323)

AUTO는 선택 Recipe와 Setting으로 공통 실행 객체를 만들되 `Prepare → Measure → Save → Release`를 Stage 핸드셰이크의 단계에 연결한다. Stage의 TPM ABLE 수신 후 준비하고, 준비 성공 뒤 Process ABLE을 보낸다. 측정·결과 저장 성공 후 Process COMPLETE를 보내고 상대 COMPLETE와 신호 해제를 기다린다. `TPM_MEASURE`의 Action에는 전체 측정용 유한 타임아웃 대신 `Timeout.InfiniteTimeSpan`을 넘기지만, 개별 장치 작업의 제한 시간과 취소 검사는 별도로 존재한다. [AUTO 연결](https://github.com/kjuws10-rgb/A3Drilling/blob/c8fadf0b395fc32771f0c8a3aaabb8d9d972baf9/Drilling.UI/CRootView.cs#L3220-L3231), [AUTO TPM 순서](https://github.com/kjuws10-rgb/A3Drilling/blob/c8fadf0b395fc32771f0c8a3aaabb8d9d972baf9/Drilling.Common/Station/CStationProcess.cs#L5836-L5869)

```mermaid
flowchart TD
  M["수동: Head 선택·목표 W·측정 옵션 확인"] --> C["선택 Recipe로 공통 Run 생성"]
  A["AUTO: Stage TPM ABLE 수신"] --> AS["Setting의 Head별 목표·옵션 읽기"]
  AS --> C
  C --> P["Prepare: Stage·전용 센서·장치·Task 검사"]
  P --> XY["출사 전 모든 Head 확인 후 Scanner CENTER 이동"]
  XY --> R["Measure: Head별 보정 반복을 병렬 실행"]
  R --> HT["Head별 OK와 종료 처리 성공 시 PowerTable 저장"]
  HT --> RP["측정 Snapshot의 Report 작성"]
  RP --> ALL{"모든 Head가 OK이고 취소·Stage 오류가 없는가?"}
  ALL -->|예| RS["Save: 최신 Recipe의 ATT 각도 항목 저장"]
  ALL -->|아니오| FAIL["실패·중지 처리 / Recipe 저장 단계로 진행하지 않음"]
  RS --> DONE["AUTO는 COMPLETE·상대 응답·신호 해제 / 수동은 실행 종료"]
  DONE --> REL["Release: 출력 OFF·정지 정리 후 Stage 사용권 해제"]
  FAIL --> REL
```

그림의 Report는 측정 결과 기록이다. **PowerTable 저장, Report 저장, Recipe 저장, Stage COMPLETE는 서로 다른 완료 지점**이다. c8에서는 Report를 `Measure`의 `finally`에서 먼저 호출하며, 그 뒤 모든 Head OK를 확인하고 `Save`에서 Recipe를 저장한다. 따라서 Report에 Head가 OK로 남았다는 사실만으로 Recipe 저장 성공이나 Stage 핸드셰이크 완료를 증명할 수 없다. [Run의 측정·Report·Recipe 저장 순서](https://github.com/kjuws10-rgb/A3Drilling/blob/c8fadf0b395fc32771f0c8a3aaabb8d9d972baf9/Drilling.Common/Interface/CPowerMeasureRun.cs#L60-L148)

## 3. 출사 전 조건과 측정 중 감시

준비 단계는 Stage Y를 0 mm로 이동시키지 않는다. 현재 위치/BUSY 입력 맵, 연결 상태, 유효하고 최신인 입력을 읽어 0 mm 부근의 정지를 요구한다. 기본 허용 범위는 `TPM_STAGE_Y_TOLERANCE_MM` 0.03 mm이며, HEAVY(Critical) 알람도 검사한다. 위치/BUSY는 같은 MELSEC 장치의 올바른 입력 맵이어야 한다. 값이 없거나 잘못됐거나 2초보다 오래됐으면 허용하지 않는다. [Stage 검사](https://github.com/kjuws10-rgb/A3Drilling/blob/c8fadf0b395fc32771f0c8a3aaabb8d9d972baf9/Drilling.Common/Interface/CPowerMeasureRun.cs#L161-L244)

모든 대상의 Head USE, `PowerMeterNo = HeadNo − 1`, 센서·ATT 연결, Scanner X/Y·Automation 연결·Task·Recipe Frequency·Jump Speed와 중복 경로를 확인한다. Task가 허용된 정지 상태이고 ATT 위치와 Laser ON/Gate ON/Shutter OPEN의 최신 상태가 확인된 뒤 Scanner X/Y를 CENTER(0,0)로 이동시킨다. Scanner Jump Speed의 단위는 mm/sec이며 ATT 각도 단위와 다르다. [전체 준비](https://github.com/kjuws10-rgb/A3Drilling/blob/c8fadf0b395fc32771f0c8a3aaabb8d9d972baf9/Drilling.Common/Interface/CPowerMeasureRun.cs#L246-L324)

측정 중에는 별도 작업이 Stage 입력을 갱신하고, 약 100 ms 간격의 감시 작업이 정지 조건을 확인한다. 이동 전·출사 전·파워 읽기 전에도 검사한다. Head들은 `Task.WhenAll`로 병렬 실행한다. Snapshot의 `StageState=COMPLETE`는 Head 실행 전의 Stage 선행 검사 통과를 뜻하며 모든 Head의 측정·저장 완료 표지가 아니다. 출사 ON/OFF와 공유 TPM Laser ON 플래그를 바꾸는 짧은 구간은 세마포어로 조정하며, Head별 전체 측정을 하나씩 직렬화하는 구조는 아니다. 이런 소프트웨어 검사와 취소가 실제 장치의 물리적 정지 성공을 보장한다는 뜻은 아니다. [Stage 감시](https://github.com/kjuws10-rgb/A3Drilling/blob/c8fadf0b395fc32771f0c8a3aaabb8d9d972baf9/Drilling.Common/Interface/CPowerMeasureRun.cs#L65-L99), [Head 병렬 실행](https://github.com/kjuws10-rgb/A3Drilling/blob/c8fadf0b395fc32771f0c8a3aaabb8d9d972baf9/Drilling.Common/Interface/CPowerMeasureService.cs#L59-L101), [출사·읽기·종료](https://github.com/kjuws10-rgb/A3Drilling/blob/c8fadf0b395fc32771f0c8a3aaabb8d9d972baf9/Drilling.Common/Interface/CPowerMeasureRun.cs#L343-L417)

## 4. 한 Head의 측정 반복

```mermaid
flowchart TD
  S["PowerTable에서 시작 각도 조회"] --> T{"유일한 시작 각도가 있는가?"}
  T -->|예| MV["그 각도로 ATT 이동"]
  T -->|아니오| CUR["최신 현재 ATT 각도 읽기 / 첫 시도는 이동 생략"]
  MV --> RB["이동 완료 확인 후 ATT 현재 위치를 다시 읽기"]
  RB --> ON["Stage 재검사 후 출사 ON"]
  CUR --> ON
  ON --> SET["안정화 시간 대기"]
  SET --> READ["지정 횟수 읽기 / 읽기 사이 간격 대기"]
  READ --> OFF["finally에서 출사 OFF / 필요 시 냉각 대기"]
  OFF --> AVG["평균 W·오차 W·OK 또는 LOW 또는 HIGH 기록"]
  AVG --> OK{"오차 절댓값이 허용오차 이하인가?"}
  OK -->|예| FIN["Finish 종료 처리"]
  FIN --> CLEAN{"종료 성공·취소 없음?"}
  CLEAN -->|예| SAVE["최종 확인 각도와 실측 평균 W를 Table에 저장"]
  CLEAN -->|아니오| ERR["ERROR 또는 STOPPED / 저장하지 않음"]
  OK -->|아니오| MAX{"최대 시도에 도달했는가?"}
  MAX -->|예| NG["NG / Finish 종료 처리"]
  MAX -->|아니오| NEXT["관측값으로 다음 각도 계산"]
  NEXT --> MV
```

시작 각도는 PowerTable의 목표 W 일치점이 유일하면 그 점, 목표 W를 가로지르는 구간이 유일하면 선형 보간값이다. 파일 없음·부적합·중복 후보·범위에 맞는 구간 없음 등은 시작 추정값을 주지 못한 이유가 되며, 이 보정 경로에서는 현재 ATT에서 첫 측정을 시작한다. 이 동작은 일반적인 `ResolveAttenuatorAngle`의 엄격한 Table 변환과 구별해야 한다. 후자는 최소 두 점·단조성·범위 등의 조건을 만족하지 못하면 실패한다. [보정 시작 조회](https://github.com/kjuws10-rgb/A3Drilling/blob/c8fadf0b395fc32771f0c8a3aaabb8d9d972baf9/Drilling.File/PowerTable/CPowerTableFile.cs#L150-L183), [일반 Table 변환](https://github.com/kjuws10-rgb/A3Drilling/blob/c8fadf0b395fc32771f0c8a3aaabb8d9d972baf9/Drilling.File/PowerTable/CPowerTableFile.cs#L69-L136)

각 시도는 출사 ON → 안정화 대기 → `MeasureCount`개 읽기 → 출사 OFF → 냉각 → 평균 계산 순서다. 읽은 값이 음수 또는 비유한 값이면 오류다. `EndMeasurement`는 읽기 구간의 `finally`에서 호출되며, 별도 `Finish`도 실행된다. 판정은 `abs(평균 W − Target) <= Tolerance`이다. [한 Head 반복과 저장 조건](https://github.com/kjuws10-rgb/A3Drilling/blob/c8fadf0b395fc32771f0c8a3aaabb8d9d972baf9/Drilling.Common/Interface/CPowerMeasureService.cs#L104-L224)

### 요청 각도와 확인 각도

다음 각도 계산값은 이동 **후보**다. ATT 이동 서비스는 설정의 Min/Max SW Limit을 검사하고 전송 각도를 소수 3자리로 만든 뒤, 명령 이후의 최신 Snapshot과 목표 도착을 확인한다. 보정 서비스는 이동 후 `GetAttenuatorPosition`을 다시 호출하고 이 **현재 위치 Snapshot의 각도**를 측정 샘플에 넣는다. Table에도 마지막 샘플의 이 각도와 실측 평균 W를 넘긴다. 이 readback은 측정 전 확인값이며, 안정화·여러 번의 W 읽기 동안 각도를 계속 측정했다는 뜻은 아니다. 또한 독립된 외부 계측으로 검증한 실제 각도라는 뜻도 아니다. [SW Limit 검사](https://github.com/kjuws10-rgb/A3Drilling/blob/c8fadf0b395fc32771f0c8a3aaabb8d9d972baf9/Drilling.Common/Interface/CInterfaceManager.cs#L1947-L1966), [전송·완료 확인](https://github.com/kjuws10-rgb/A3Drilling/blob/c8fadf0b395fc32771f0c8a3aaabb8d9d972baf9/Drilling.Common/Interface/CInterfaceManager.cs#L2299-L2407), [현재 위치 조회](https://github.com/kjuws10-rgb/A3Drilling/blob/c8fadf0b395fc32771f0c8a3aaabb8d9d972baf9/Drilling.Common/Interface/CPowerMeasureRun.cs#L327-L349), [샘플 각도 갱신](https://github.com/kjuws10-rgb/A3Drilling/blob/c8fadf0b395fc32771f0c8a3aaabb8d9d972baf9/Drilling.Common/Interface/CPowerMeasureService.cs#L115-L160)

## 5. 다음 각도는 어떻게 정하는가

```mermaid
flowchart TD
  N["현재까지의 실제 측정 샘플"] --> B{"Target보다 낮은 점과 높은 점이 모두 있는가?"}
  B -->|예| BI["Bracket: Target에 가장 가까운 LOW와 HIGH로 선형 보간"]
  B -->|아니오| BEST["오차 절댓값이 가장 작은 best 점 선택"]
  BEST --> O{"다른 각도이고 출력 차이가 있는 관측점이 있는가?"}
  O -->|예| SE["Secant: best와 각도가 가장 가까운 유효 관측점으로 후보 추정"]
  SE --> SC["계산 후보를 먼저 0~360도로 clamp"]
  SC --> V{"clamp 결과가 유한값이고 기존 각도와 충분히 다른가?"}
  V -->|예| OUT["다음 ATT 이동 후보"]
  V -->|아니오| PR["Probe: best 기준 +10°, -10°부터 미방문 후보 탐색"]
  O -->|아니오| PR
  PR --> W["후보가 겹치면 ±20°, ±40° … ±640° / 각 후보 0~360도 제한"]
  W --> F{"미방문 후보를 찾았는가?"}
  F -->|예| OUT
  F -->|아니오| SAME["best 각도를 반환 / 시도 제한은 계속 적용"]
  BI --> BC["0~360도로 clamp / 별도 미방문 검사 없이 반환"]
  BC --> OUT
  SAME --> OUT
```

계산의 우선순위는 **Bracket → Secant → Probe**다. 다음 식은 구현을 이해하기 위한 수학 표기이며, 별도의 고정 W/deg 설정을 읽는다는 뜻은 아니다. [전체 계산 구현](https://github.com/kjuws10-rgb/A3Drilling/blob/c8fadf0b395fc32771f0c8a3aaabb8d9d972baf9/Drilling.Common/Interface/CPowerMeasureService.cs#L230-L257)

서로 다른 각도의 두 관측점 `(θ1, P1)`, `(θ2, P2)`에 대해:

```text
관측 기울기 s = (P2 - P1) / (θ2 - θ1)       [W/deg]
예상 보정량 Δθ = (Target - P1) / s           [deg]
후보 θ = θ1 + (Target - P1) * (θ2 - θ1) / (P2 - P1)
최종 후보 = clamp(후보 θ, 0, 360)
```

각도 차이가 0이면 W/deg를 정의할 수 없다. Secant는 같은 각도를 제외하지만 Bracket은 같은 각도에서 서로 다른 W가 관측된 경우를 별도로 제외하지 않는다. 그 경우에도 원래 보간식은 같은 각도 후보를 돌려줄 수 있으므로, 기울기 미정과 후보 반환을 구분해야 한다.

| 분기 | 실제로 고르는 점과 제한 | 합성 예 |
|---|---|---|
| Bracket | 모든 관측 중 Target보다 낮은 W가 가장 큰 점과 높은 W가 가장 작은 점. 각도 순서의 인접점이라는 조건은 없음 | 40°에서 1 W, 60°에서 2 W, Target 1.5 W → 50° |
| Secant | 오차가 가장 작은 best와, 각도가 다르고 출력 차이가 `1e-9 W`보다 큰 점 중 각도 차이가 가장 작은 점 | 40°에서 1 W, 50°에서 1.2 W, Target 1.5 W → 65° |
| 감소 곡선 | 위 식은 음의 관측 기울기도 사용 | 40°에서 2 W, 50°에서 1.5 W, Target 1 W → 60° |
| Probe | 기울기를 구할 수 없거나 Secant 후보가 유한하지 않거나 이미 방문한 각도이면 best 기준 `+10, −10, +20, −20…` 순서 | best가 55°이면 먼저 65° 후보. 최초 각도를 무조건 10°로 이동시키는 뜻은 아님 |

Secant와 Probe의 미방문 판정은 기존 샘플 각도와 `0.000001°`보다 떨어졌는지 검사한다. Bracket 분기에는 같은 미방문 검사가 없다. `clamp`는 계산 후보를 0~360°로 제한할 뿐, Setting의 더 좁은 SW Limit으로 자동 보정하지 않는다. SW Limit 밖 후보는 이동 단계에서 거부될 수 있다. 비선형 응답·평탄 구간·노이즈·반복 후보 때문에 목표에 도달하지 못하면 최대 시도 횟수에서 NG가 될 수 있다. 코드 존재만으로 수렴이나 현장 성공을 확정할 수 없다. [후보 계산](https://github.com/kjuws10-rgb/A3Drilling/blob/c8fadf0b395fc32771f0c8a3aaabb8d9d972baf9/Drilling.Common/Interface/CPowerMeasureService.cs#L170-L176), [Bracket/Secant/Probe](https://github.com/kjuws10-rgb/A3Drilling/blob/c8fadf0b395fc32771f0c8a3aaabb8d9d972baf9/Drilling.Common/Interface/CPowerMeasureService.cs#L230-L257), [SW Limit](https://github.com/kjuws10-rgb/A3Drilling/blob/c8fadf0b395fc32771f0c8a3aaabb8d9d972baf9/Drilling.Common/Interface/CInterfaceManager.cs#L1947-L1966)

## 6. 무엇이 언제 저장되는가

| 단계 | 저장 내용과 위치 계약 | 실패·중지와의 관계 |
|---|---|---|
| Head별 PowerTable | `Config/PowerTable/HEADnn.csv`; `Attenuator_deg,Power_W`. 마지막 확인 각도와 **목표 W가 아닌 실제 평균 W** | 해당 Head가 목표 도달하고 Finish가 성공하며 저장 직전 취소가 없어야 함 |
| Simulation Table | `Config/PowerTable/Simulation/HEADnn.csv` | 실측 Table과 파일 경로 분리. 초기 조회만 실측 Table을 참조할 수 있고, 저장 때 초기 곡선을 복제하지 않음 |
| 측정 Report | Config의 상위 폴더 아래 `Data/PowerMeasure/<Recipe>/`; AUTO/MANUAL·시작 시각·고유값을 포함하는 CSV 이름 | Measure의 finally에서 Snapshot 기록. 샘플이 없는 Head도 상태 행 생성. c8에서는 Recipe 저장보다 앞서 실행 |
| Recipe ATT | 최신 Recipe의 `Hnn_ATTENUATOR_POSITION`, 소수 최대 4자리 | 전체 Head OK인 Measure 완료 후 별도 Save. 다른 Recipe 항목은 최신 내용을 읽어 ATT 항목만 병합 |
| AUTO Stage COMPLETE | 파일이 아니라 Process/Stage 핸드셰이크 신호 | Measure·Save 성공 후 Process COMPLETE ON. 상대 응답·신호 해제·Release는 이후 단계 |

PowerTable은 같은 각도가 `0.000001°` 이내면 그 점을 교체하고 아니면 삽입한다. 각도순 정렬 후 임시 파일을 쓰고 기존 파일이 있으면 `.bak`을 남기는 Replace, 없으면 Move로 반영한다. 경로별 프로세스 내 잠금을 사용하지만 여러 Head Table·Report·Recipe 전체를 하나의 원자적 저장으로 묶지는 않는다. 한 Head의 Table 저장 뒤 다른 Head가 실패하면 일부 Table만 갱신되고 Recipe 저장은 진행되지 않을 수 있다. [Table 저장](https://github.com/kjuws10-rgb/A3Drilling/blob/c8fadf0b395fc32771f0c8a3aaabb8d9d972baf9/Drilling.File/PowerTable/CPowerTableFile.cs#L186-L242), [서비스 저장 조건](https://github.com/kjuws10-rgb/A3Drilling/blob/c8fadf0b395fc32771f0c8a3aaabb8d9d972baf9/Drilling.Common/Interface/CPowerMeasureService.cs#L187-L223), [전체 완료 검사](https://github.com/kjuws10-rgb/A3Drilling/blob/c8fadf0b395fc32771f0c8a3aaabb8d9d972baf9/Drilling.Common/Interface/CPowerMeasureRun.cs#L94-L118)

Report는 각 시도 평균의 ATT·W·오차·결과와 Head 최종 상태 등을 기록한다. 서비스 `Start`가 성립한 실행에서 Report를 호출하므로, 그 이전 Prepare 또는 Stage 선행 검사에서 실패한 실행은 Report가 없을 수 있다. 기준 c8의 헤더는 아래 코드 계약이며 운영 측정 레코드를 옮긴 것이 아니다. [Report 호출 조건](https://github.com/kjuws10-rgb/A3Drilling/blob/c8fadf0b395fc32771f0c8a3aaabb8d9d972baf9/Drilling.Common/Interface/CPowerMeasureRun.cs#L83-L99), [Report 작성](https://github.com/kjuws10-rgb/A3Drilling/blob/c8fadf0b395fc32771f0c8a3aaabb8d9d972baf9/Drilling.File/PowerTable/CPowerTableFile.cs#L32-L55)

```text
Recipe,Origin,StartedAt,FinishedAt,Head,Sensor,Simulation,Target_W,
Settle_ms,MeasureCount,Interval_ms,Tolerance_W,MaxAttempts,State,
Attempt,ATT_deg,Power_W,Diff_W,Result,Message
```

기준 c8의 시도 샘플에는 평균값이 들어간다. 각 읽기의 원시 W 배열, 다음 후보를 고른 분기·두 관측점·기울기, Recipe 저장 완료 여부가 이 헤더에 모두 들어 있다고 해석하면 안 된다. Report 쓰기 예외는 `Report()` 호출자까지 전파될 수 있다. Station 상태 로그는 `PREPARED/MEASURED/FAILED/SAVED`를 남기려 하지만 `Log`가 기록 예외를 삼키므로, 로그 행이 없다는 사실만으로 단계 미실행을 확정할 수 없다. [샘플 생성](https://github.com/kjuws10-rgb/A3Drilling/blob/c8fadf0b395fc32771f0c8a3aaabb8d9d972baf9/Drilling.Common/Interface/CPowerMeasureService.cs#L132-L161), [Report 및 Station 로그](https://github.com/kjuws10-rgb/A3Drilling/blob/c8fadf0b395fc32771f0c8a3aaabb8d9d972baf9/Drilling.Common/Interface/CPowerMeasureRun.cs#L139-L148), [Recipe 병합](https://github.com/kjuws10-rgb/A3Drilling/blob/c8fadf0b395fc32771f0c8a3aaabb8d9d972baf9/Drilling.Common/Managers/CRecipeManager.cs#L112-L127)

경로는 reader/writer의 계약이다. c8 checkout에 Config/Data 운영 CSV 본체가 포함되어 있다는 설명이 아니다. 보정 Table writer가 성공 시 해당 폴더/파일을 만들 수 있다는 사실과, 시작에 필요한 외부 환경·Setting·장치 맵·Recipe가 준비되어 있다는 사실도 구분해야 한다.

## 7. 중지·오류·Simulation의 경계

중지는 실행 CancellationToken을 취소하고 서비스 완료 Task를 기다린다. 진행 중인 읽기 구간은 `finally`의 OFF, Head의 `Finish`, Run의 `DisposeAsync` 정리를 거친다. OFF 또는 ATT 정지 확인에 실패하면 ERROR로 보고하며, 장치 세션은 정리가 확인되지 않은 상태에서 Stage 사용권을 해제하지 않도록 작성되어 있다. 이미 저장된 다른 Head Table이나 이미 완료된 저장을 자동 롤백하는 기능은 아니다. [수동 STOP](https://github.com/kjuws10-rgb/A3Drilling/blob/c8fadf0b395fc32771f0c8a3aaabb8d9d972baf9/Drilling.UI/Menu/Menus/CManualPowerMeasurePanel.cs#L197-L202), [서비스 취소·정리](https://github.com/kjuws10-rgb/A3Drilling/blob/c8fadf0b395fc32771f0c8a3aaabb8d9d972baf9/Drilling.Common/Interface/CPowerMeasureService.cs#L179-L223), [세션 정리와 사용권](https://github.com/kjuws10-rgb/A3Drilling/blob/c8fadf0b395fc32771f0c8a3aaabb8d9d972baf9/Drilling.Common/Interface/CPowerMeasureRun.cs#L370-L417)

독립 데모용 `CPowerMeasureSimulationSession`은 장치 명령 없이 각도에 비례하는 합성 W를 만든다. 그러나 수동/AUTO의 현재 진입점은 공통 **장치 세션**이다. 그 장치 세션의 Simulation 표지는 PowerMeter·ATT·Automation 중 하나라도 Simulation인 Head에 대해 true이며, 모든 장치가 가상이라는 뜻은 아니다. 혼합 구성의 일부 실제 장치 동작까지 없다고 판단하면 안 된다. [데모 세션](https://github.com/kjuws10-rgb/A3Drilling/blob/c8fadf0b395fc32771f0c8a3aaabb8d9d972baf9/Drilling.Common/Interface/CPowerMeasureService.cs#L313-L339), [Head별 Simulation 판단](https://github.com/kjuws10-rgb/A3Drilling/blob/c8fadf0b395fc32771f0c8a3aaabb8d9d972baf9/Drilling.Common/Interface/CPowerMeasureRun.cs#L151-L171)

Simulation 분리는 Table 경로와 Report의 표지에서 확인된다. **기준 c8의 Recipe 저장은 Simulation Head를 제외하지 않는다.** 따라서 Simulation Table로 저장했다고 해서 Recipe ATT도 별도 가상 Recipe에만 기록된다고 단정할 수 없다. [저장소 선택](https://github.com/kjuws10-rgb/A3Drilling/blob/c8fadf0b395fc32771f0c8a3aaabb8d9d972baf9/Drilling.Common/Interface/CPowerMeasureRun.cs#L139-L148), [Simulation Table 경로](https://github.com/kjuws10-rgb/A3Drilling/blob/c8fadf0b395fc32771f0c8a3aaabb8d9d972baf9/Drilling.File/PowerTable/CPowerTableFile.cs#L18-L33), [Recipe Save](https://github.com/kjuws10-rgb/A3Drilling/blob/c8fadf0b395fc32771f0c8a3aaabb8d9d972baf9/Drilling.Common/Interface/CPowerMeasureRun.cs#L109-L118)

## 8. 확인 범위와 검증 시나리오

이 문서의 현재 동작은 위 c8 원문과 호출 연결을 정적으로 대조했다. 문서 작성 과정에서 장비 접속, ATT 이동, 레이저 출사, 통신·SDK·AeroScript 실행 또는 정식 설비 프로그램 실행을 하지 않았다. 아래 항목은 합성 입력·가짜 세션으로 확인할 수 있는 시나리오이며, 이 표 자체가 실행 PASS 기록은 아니다. 12.7.1 근거 로깅과 별도 회귀 결과는 실제 실행 산출물과 구분해 읽어야 한다.

실제로 실행한 합성 회귀의 최종 소스 해시·검증 범위·개별 결과는 [전용 검증 README](../../tests/PowerCalibrationEvidenceHarness/README.md)에 별도로 기록한다. 과거 실행 횟수를 이번 결과에 합산하지 않으며, 그 순수 코드 검증도 실제 장치·설비 정식 실행의 성공을 뜻하지 않는다.

| 확인 대상 | 합성 시나리오와 기대 경계 |
|---|---|
| 시작 각도 | 유일 Table 점/유일 보간 구간이면 이동, 파일 없음·후보 모호이면 현재 각도에서 첫 측정하고 첫 ATT 이동 없음 |
| Probe | 한 점 또는 평탄 응답에서 best 기준 +10°부터 탐색. 경계와 기존 각도 중복이면 다음 후보 |
| Bracket·Secant | 증가·감소 관측값 모두 계산. 위 합성 예의 50°/65°/60°와 관측 두 점 확인 |
| Clamp와 SW Limit | 계산 결과 0~360° 제한과 별도 Setting Min/Max 거부를 각각 확인 |
| readback | 요청 후보와 확인 Snapshot 각도를 일부 다르게 주어 샘플·Table이 확인 각도를 쓰는지 확인 |
| 평균·판정 | 여러 읽기 평균, ±허용오차 경계, 음수/NaN/무한 응답 거부 확인 |
| 저장 단계 | Head 한 개만 OK·다른 Head NG, Table 실패, Report 실패, Recipe 실패를 각각 주어 완료 표지를 혼동하지 않는지 확인 |
| 취소·정리 | 읽기/이동/저장 직전 취소와 OFF 실패를 분리. 종료 실패 때 OK 저장·사용권 해제를 성공으로 기록하지 않는지 확인 |
| Simulation | 가상 Table 경로·Report 표지와 Recipe Save 호출 여부를 각각 확인. 혼합 구성도 별도 사례로 구분 |

12.7.1 기능 브랜치는 master에 병합된 것으로 간주하지 않는다. 앞 절의 c8 고정 링크는 12.7 현재 동작의 근거다. 아래 새 로깅 절은 12.7.1 기능 브랜치에서 추가한 구현을 구분해 설명하며, 상대 소스 링크는 이 문서와 함께 있는 브랜치의 파일을 가리킨다.

## 9. 12.7.1에서 추가한 근거 로그

보정값을 정하는 식과 분기 우선순위를 유지하면서, **왜 그 각도를 골랐는지**, **실제 이동 뒤 어떤 위치를 읽었는지**, **어느 저장·정리 단계까지 성공했는지**를 따로 기록한다. `CPowerMeasureEvidence`가 형식이 정해진 Trace와 공통 CSV 변환을 제공한다. Snapshot에는 RunId, Head에는 Trace 목록을 보존한다. 라이브 Station 로그의 기록 함수가 예외를 내더라도 서비스가 이미 보관한 Trace는 남는다. 이는 Station 로그나 디스크 저장의 성공을 보장하는 뜻은 아니다. [Trace 형식과 변환](../../Drilling.Common/Interface/CPowerMeasureEvidence.cs#L6-L87), [Trace 보관과 라이브 전달](../../Drilling.Common/Interface/CPowerMeasureService.cs#L256-L269), [Snapshot의 RunId·Trace](../../Drilling.Common/Interface/CPowerMeasureService.cs#L358-L377)

```mermaid
flowchart TD
  ST["START: TABLE_EXACT / TABLE_INTERPOLATED / CURRENT_FALLBACK"] --> MR["이동하는 시도: MOVE_REQUEST"]
  ST --> FB["현재 위치 시작의 첫 시도: 이동 없음"]
  MR --> MC["이동 성공 뒤 MOVE_CONFIRMED / 요청 후보와 readback 구분"]
  MC --> MS["MEASURED: 완료한 시도의 원시 W 배열·평균·오차·판정"]
  FB --> MS
  MS --> DC["다음 시도 필요: CORRECTION_DECISION / 근거점·기울기·후보"]
  DC --> MR
  MS --> HF["FINISH_REQUEST / FINISH_CONFIRMED / Head 종료 상태"]
  HF --> TS["조건 만족 시 TABLE_SAVE_REQUEST / TABLE_SAVED"]
  TS --> SS["Snapshot에 Trace 보존 / Station 전달 큐에 요약 추가"]
  SS --> RP["REPORT_SAVE_REQUEST: 기존 20열 요약 CSV 저장"]
  RP --> EV["같은 이름의 _evidence.csv: 39열 상세 기록 저장"]
  EV --> DONE["REPORT_SAVED / 이후 Recipe Save·Release는 Station 생명주기 로그로 확인"]
```

### 어떤 정보로 계산을 재구성하는가

| 정보 | 읽는 방법과 한계 |
|---|---|
| RunId·Sequence·UTC·경과 ms | 한 실행의 여러 Head 기록을 묶는다. Sequence는 실행 안의 Trace 생성 순번이며, UTC와 경과 시간도 Trace를 만든 시점이다. 개별 센서 읽기마다 별도 타임스탬프를 제공하는 구조는 아님 |
| LastReadCompletedUtc | 해당 완료 샘플의 마지막 유효 `ReadPower` 반환 직후 시각. 이후 OFF·냉각을 거친 Trace 생성 시각과 구분하며, 모든 원시 읽기의 개별 시각 목록은 아님 |
| START | `TABLE_EXACT`는 일치 Table 점, `TABLE_INTERPOLATED`는 보간에 쓴 두 Table 점, `CURRENT_FALLBACK`은 현재 각도 시작. 참조 경로와 조회 실패/부족 이유도 보존 |
| MOVE_REQUEST | 이동 서비스 호출 전의 후보. SW Limit 검사 전 거부될 수 있으므로 실제 전송·물리 이동 성공의 증거가 아님. 전송 시 소수 3자리로 만드는 과정과도 구분 |
| MOVE_CONFIRMED | 이동 서비스와 이후 현재 위치 조회가 성공한 뒤의 요청 후보·측정 전 readback. 안정화/여러 번 읽기 동안 각도를 계속 관측한 기록은 아님 |
| MEASURED | 완료한 시도의 원시 W 배열, 평균 W, Target과 차이, OK/LOW/HIGH. 시도 도중 읽기 실패·취소·종료 실패로 평균 샘플 생성까지 못 가면 미완료 배열이 이 이벤트로 남는 것은 아님 |
| CORRECTION_DECISION | BRACKET/SECANT/PROBE/NO_NEW_ANGLE, 근거 관측점·시도 번호, signed W/deg, 제한 전/후 후보, clamp 여부, 현재 확인 각도 대비 요구 회전량 |
| SlopeRole | ANGLE_ESTIMATE는 BRACKET/SECANT의 후보 계산, TABLE_INTERPOLATION은 초기 Table 보간, OBSERVATION_ONLY는 PROBE/NO_NEW_ANGLE의 참고 관측값, UNAVAILABLE은 기울기 미정 |
| ProbeStep | best 관측점에서 시도하는 탐색 간격. `RequestedDelta`는 가장 최근 확인 각도에서 제한 후 후보까지의 차이이므로 둘이 항상 같지는 않음 |
| Table·Head 종료 | FINISH와 TABLE_SAVE를 각각 REQUEST/성공으로 구분. HEAD_OK/NG/ERROR/STOPPED 상태가 별도로 남음 |

Table에서 읽은 근거점에는 현재 실행의 시도 번호가 없으며, 한 점 조회나 현재 각도 시작에는 두 점 기울기가 없을 수 있다. 같은 각도 두 점도 W/deg를 정의할 수 없으므로 기울기를 비워 둔다. 다른 각도에서 같은 W가 관측되면 `0 W/deg`를 근거로 보존할 수 있지만, PROBE/NO_NEW_ANGLE의 `OBSERVATION_ONLY`는 그 값으로 나누어 각도를 구했다는 뜻이 아니다. `Clamped`는 계산 후보에 대한 0~360° 제한 여부이며, Setting SW Limit을 통과했다는 표지가 아니다. [Table 조회 근거](../../Drilling.File/PowerTable/CPowerTableFile.cs#L163-L199), [시작·이동·완료 측정 Trace](../../Drilling.Common/Interface/CPowerMeasureService.cs#L123-L201), [판단 근거와 순번](../../Drilling.Common/Interface/CPowerMeasureService.cs#L272-L328), [기울기 역할·미정 처리](../../Drilling.Common/Interface/CPowerMeasureEvidence.cs#L10-L49)

### 기존 요약 CSV와 별도 상세 CSV

기존 요약 CSV의 20열 계약은 유지한다. 같은 폴더·이름 stem에 `_evidence.csv`를 붙인 별도 파일에 상세 근거 **39열**을 쓴다. 상세 파일은 모든 Head Trace를 Sequence순으로 정렬하며, 원시 W 배열은 `|`로 구분한 `Readings_W` 값으로 저장한다. 라이브 Station의 `EVIDENCE` 요약은 큐를 통해 별도 작업으로 전달하며, 같은 변환 형식을 사용하되 긴 원시 배열은 제외한다. 두 CSV 파일은 **요약 → 상세 순서**로 각각 임시 파일에서 Move한다. 파일 쌍 전체를 하나의 원자적 저장으로 묶지 않으므로 요약만 남고 상세 저장은 실패할 수 있다. [파일 저장 순서](../../Drilling.File/PowerTable/CPowerTableFile.cs#L35-L68), [39열 및 Station 요약](../../Drilling.Common/Interface/CPowerMeasureEvidence.cs#L36-L84)

기준 c8에도 요약 Report 저장 실패는 측정 호출자의 오류로 전파된다. 12.7.1에서는 새 상세 CSV 저장 실패도 같은 경로로 전파되므로, Table이 이미 갱신됐어도 `Measure`가 실패하고 다음 Recipe Save를 진행하지 않을 수 있다. 이는 평균·후보 각도 계산식의 변경과 별개인 새 기록 파일의 실패 조건이다. [저장 호출과 이후 완료 검사](../../Drilling.Common/Interface/CPowerMeasureRun.cs#L102-L114), [Report 오류 전파](../../Drilling.Common/Interface/CPowerMeasureRun.cs#L159-L170)

```text
SchemaVersion,RunId,Sequence,TimestampUtc,Elapsed_ms,Recipe,Origin,Head,Sensor,Simulation,
Event,Attempt,Target_W,Tolerance_W,Requested_ATT_deg,Actual_ATT_deg,Power_W,Diff_W,Result,Readings_W,
Method,Ref1_Attempt,Ref1_ATT_deg,Ref1_W,Ref2_Attempt,Ref2_ATT_deg,Ref2_W,Ref_Delta_deg,Ref_Delta_W,
Slope_W_per_deg,RawNext_ATT_deg,Next_ATT_deg,RequestedDelta_ATT_deg,Clamped,ProbeStep_deg,TableSource,Detail,LastReadCompletedUtc,SlopeRole
```

위 헤더는 코드의 schema를 옮긴 것이며 운영 측정 행은 포함하지 않는다. TableSource는 실제 로그에서 환경 파일 경로를 담을 수 있으므로, 외부 공유용 샘플은 합성 경로를 써야 한다.

### 최종 완료는 어떤 기록으로 나누어 확인하는가

| 단계 | Station 생명주기 기록 | 의미 |
|---|---|---|
| 장치 준비 | PREPARED | 준비와 CENTER 단계가 끝남. 아직 측정 성공 아님 |
| Head별 근거 | EVIDENCE | START·측정·다음 후보·Head 정리·Table 결과를 RunId로 연결 |
| Report | REPORT_SAVE_REQUEST / REPORT_SAVED / REPORT_SAVE_FAILED | 요약과 상세 CSV 쓰기의 요청·성공·실패. 실패 시 요약 일부 성공 가능 |
| 전체 측정 | MEASURED | Report 후 전체 Head OK·Stage 오류·취소를 확인한 상태. Recipe 저장 이전 |
| Recipe | RECIPE_SAVE_REQUEST / SAVED / RECIPE_SAVE_STOPPED / RECIPE_SAVE_FAILED | 요청에는 확인 각도와 Recipe 직렬화 각도를 구분. 성공 기록은 Recipe API가 반환된 뒤 남음 |
| 최종 정리 | RELEASE_REQUEST / RELEASED / RELEASE_FAILED | 출력 OFF·Stage 사용권 해제를 측정·저장 성공과 구분 |

이 생명주기 기록에는 같은 RunId를 넣는다. 상세 근거 CSV는 `Measure`에서 얻은 Snapshot으로 만들어지므로 이후 Recipe 저장과 Release의 결과를 그 파일에 사후 덧붙인다고 해석하면 안 된다. 후속 단계는 Station 기록을 함께 확인해야 한다. Station 전달은 가능한 범위의 기록이며, 큐 포화·기록 함수 오류로 행이 남지 않을 수 있으므로 저장 파일·실행 오류와 함께 확인해야 한다. [Report·Recipe·Release 기록](../../Drilling.Common/Interface/CPowerMeasureRun.cs#L117-L181)

Snapshot과 상세 근거 CSV의 보관 대상은 생성된 **Head별 측정 Trace**(START/MOVE/MEASURED/CORRECTION_DECISION/FINISH/TABLE/HEAD 상태)다. Run의 Report·Recipe·Release 등 생명주기는 이 Trace 목록에 포함되지 않고 Station 전달 큐에만 남으므로 포화·기록 실패 시 누락될 수 있다. 공개 Run 속성 `LiveEvidenceDropped`, `LiveEvidenceSinkFailures`, `LiveEvidenceDrainTimedOut`으로 같은 큐의 전달 누락 수·기록 예외 수·종료 대기 시간 초과를 조회할 수 있다. [Run 진단 속성](../../Drilling.Common/Interface/CPowerMeasureRun.cs#L21-L25)

라이브 Station 전달은 기본 용량 256의 큐에 `TryWrite`로 넣으며, 포화되면 제어 경로를 기다리게 하는 대신 전달 항목을 버리고 수를 센다. 별도 소비 작업이 실제 Station 기록 함수를 호출한다. 큐 비우기는 장치 OFF·정리를 시도한 뒤 최대 2초만 기다리며, 기록 함수가 멈췄다면 그 작업은 뒤에서 계속 남을 수 있다. 이것은 느린 Station 디스크 쓰기를 측정·OFF 호출 경로에서 기다리지 않도록 하는 조치다. 별도로 수행하는 Summary/Evidence CSV 저장은 여전히 동기 파일 쓰기와 오류 전파 조건을 가진다. [Station 전달과 정리 뒤 대기](../../Drilling.Common/Interface/CPowerMeasureRun.cs#L139-L181), [큐와 제한된 완료 대기](../../Drilling.Common/Interface/CPowerMeasureEvidence.cs#L94-L143)

12.7.1에서 근거를 추가했다고 해서 수렴 성능, 장치 readback의 물리적 정확도, Recipe와 Table의 일괄 원자성, 혼합 Simulation의 무출사를 새로 보장하지 않는다. 앞 절의 현재 동작 경계는 계속 적용된다.

문서 자체는 Mermaid 11.4.1 파서와 jsdom 26.0.0으로 흐름도 4개를 파싱하고, Markdown fence·기준 c8 및 현재 브랜치의 소스 줄 범위·39열 헤더 순서를 대조했다. 이 문서 검사는 SVG 렌더링이나 설비 실행을 포함하지 않는다.
