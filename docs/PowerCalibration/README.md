# 파워 보정 로그

현재 구현은 **12.9.2의 사람이 읽는 텍스트 로그**다.

- 결과 파일: `<환경루트>/Log/PowerMeasure/PowerCorrection.log`
- [현재 동작·흐름도·로그 읽는 방법](Power_Correction_Flow_12.9.2.md)
- 수동 / AUTO Stage TPM / Monitor 튜닝을 같은 파일에 기록한다.
- 두 근거점 → 1°당 출력 변화량 → 선택 각도·요구 회전량 → 측정·저장 결과를 구분한다.

[12.9.1 문서](Power_Correction_Flow_12.9.1.md)는 CSV로 구현했던 이전 이력이다.
사용자 정정에 따라 현재 결과 파일 형식은 `.log`로 바뀌었으며, 과거 파일을 자동 삭제하거나 이름만 바꾸지 않는다.
