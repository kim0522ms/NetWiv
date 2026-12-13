# .NET 기반 데스크톱 툴체인 독립 설계

상태: **독립 구현의 설계·원본 분석 자료**. 전체 기능의 구현·검증 완료 선언이 아니다.
원본 분석 기준: NetWiv `0ed4cc88b5b2391f13ed90c317ab5d4188539e9c`,
해당 checkout의 `native/Cargo.lock`과 `compatibility/upstream-lock.json`.
후속 독립 구현은 원격 main의 `c9ca2455b9cfec19b28ff59af99cf56cf23f2cfa`에서
분리한 작업 경로에서 진행한다. 현재 제품 구성은 [툴체인 가이드](../desktop-toolchain.md),
구현·검증 상태는 [고정 기능 목록](../desktop-replacement-coverage.md)을 따른다.
이 문서 집합의 기존 경로·버전·알고리즘 분석은 원본 스냅샷을 설명한다.

## 결정

NetWiv의 데스크톱 구현을 **C# 정책·객체 모델 + OS별 직접 interop**로 통합한다.
Wry/Tao/Muda/Tray-icon을 C# 문법으로 복제하지 않는다.
이미 .NET이 소유하는 SDK, ACL, IPC, 소스 생성기, CLI, MSBuild, 패키징의 유용한 구현은 재사용하고,
Rust 어댑터가 소유하던 이벤트 루프와 네이티브 객체의 수명을 .NET으로 옮긴다.
OS WebView 엔진과 OS 라이브러리까지 재구현하는 계획은 아니다.

최종 제품 및 일반 유지보수 빌드에는 Cargo/rustc, Rust 어댑터,
Tauri npm 구현, Tauri CLI/build/codegen의 실행 의존성이 없어야 한다.
상류 비교 fixture는 별도 선택형 참조 lane으로 남길 수 있지만 제품 빌드의
선행 조건이 될 수 없다. 그 lane까지 Rust가 없다고 부르지는 않는다.

플랫폼별 기본 선택:

| 플랫폼 | 이벤트 루프 / 창 | WebView | 허용하는 네이티브 경계 |
| --- | --- | --- | --- |
| Windows x64 | Win32 메시지 루프, HWND | WebView2 COM | source-generated COM, Win32 P/Invoke, 공식 WebView2Loader |
| Linux x64 | GTK3/GDK + GLib main context | WebKitGTK 4.1 | GTK/GObject/GIO/WebKitGTK/libsoup C ABI, 필요한 X11 ABI |
| macOS arm64 | AppKit/NSApplication | WKWebView | Objective-C runtime, CoreFoundation; 필요 시 제한된 Objective-C C ABI shim |

macOS shim을 허용하는 이유는 앱 로직이 아니라 Objective-C exception containment,
block copy/dispose와 ABI 표현을 안전하게 고정하기 위해서다.
주요 런타임·정책·큐·리소스 테이블을 shim으로 옮기지 않는다.
엄격히 C#만 사용하는 대안과 선택 기준은 [아키텍처](02-runtime-architecture.md)에 있다.

## 읽는 순서

1. [의존성 및 교체 범위](01-dependency-map.md): 실제 의존과 비교 전용 의존, 제거 종료 조건.
2. [공통 런타임 설계](02-runtime-architecture.md): 타입 경계, UI 소유권, 승인·취소·종료 상태.
3. [Tao 분석](03-tao.md): 메시지 펌프, 재진입, 창 상태·DPI·입력.
4. [Wry 분석](04-wry.md): 세 WebView 엔진, 비동기 생성, 요청 응답, 문서 인증.
5. [Muda / Tray-icon 분석](05-menus-tray.md): 다중 부착, 별칭, 가속키, 셸 수명.
6. [보조 툴체인과 플러그인](06-platform-services.md): 단축키·대화상자·클립보드·알림·이미지·경로.
7. [Stronghold 제거 설계](07-stronghold.md): Rust 제거의 별도 난점, 암호·저장 형식·전환.
8. [빌드·프런트엔드·Tauri core](08-build-frontend.md): 이미 대체한 영역과 남은 제거 작업.
9. [전환·검증·구현 패키지](09-migration-validation.md): 의존 순서, 실패 기준, 계약별 검증.
10. [고정 소스와 1차 자료](10-sources.md): 버전·패키지 해시·알고리즘 위치·OS 문서.
11. [남은 기능의 지원 범위 평가](11-remaining-scope-assessment.ko.md): 유지·재설계·미지원 후보와 사용자 영향. 제외가 확정된 목록은 아니다.
12. [남은 구현 우선순위](12-implementation-priorities.ko.md): 현재 코드의 구현 공백, 지원 계약 결정과 별도 실행 검증의 작업 순서.

## 중요한 설계 제약

- 내부 JSON/C ABI 왕복은 제거한다. **브라우저 경계의 IPC 검증은 제거하지 않는다.**
- UI 객체는 UI 스레드가 생성·변경·해제한다. GC 도달 불가능과 OS 객체 종료는 다른 사건이다.
- 승인받은 요청도 실행 시점의 문서 세대와 객체 수명을 확인한다.
- Linux script-message 콜백의 프레임 출처 부족을 현재 URI 하나로 대체하지 않는다.
- 메뉴 RID와 OS 메뉴 객체를 일대일로 가정하지 않는다.
- 과거 사용자 API·설정·저장 형식의 호환은 요구하지 않는다. 기존 origin·profile·
  Stronghold 파일·installer identity를 승계하기 위한 우회 설계를 만들지 않는다.
- `IDesktopRuntime`과 공개 SDK도 더 나은 계약으로 교체할 수 있다.
  구형 interface adapter, command alias, 설정 fallback은 필수가 아니다.
- 기존 archival Windows/Linux 바인딩은 interop 참고 자료이지 새 런타임의 완성본이 아니다.

## 범위와 승인 경계

최초 설계 요청은 기존 문서가 배제하던 네이티브 툴체인 교체를 포함했다.
후속 요청으로 별도 작업 경로의 구현과 파괴적 API 재설계도 승인되었다.
원본 분석과 실제 구현의 차이는 현재 툴체인 가이드와 기능 목록에 기록하며,
구현 단위별 기능·성능 검증을 거친다.

Windows x64, Linux x64 X11/Wayland, macOS 12+ arm64의 기존 범위를 따른다.
macOS x64 공식 지원, 모바일, 배포 notarization 범위 확장은 포함하지 않는다.
이 항목들은 향후 과제나 교체 완료의 blocker로 추가하지 않는다.
이미 있는 signing/packaging 기능은 유지한다.
자동·수동 업데이트의 설치 실행 이후 남은 작업과 화이트라벨 전환 시 데이터 보존은
[구현 우선순위](12-implementation-priorities.ko.md)에서 다룬다.

이 설계가 다루는 “모든 Tauri 툴체인”은 NetWiv 제품·빌드·SDK·참조 구현으로
연결되는 전체 의존 경로다. 관련 없는 Tauri 조직의 모든 저장소를 새 제품으로
재개발한다는 뜻이 아니다. 이름에 Tauri가 없는 Rust 의존도 제품에 남으면 제거 대상이다.

## 설계의 확실성과 남은 검증

소스에서 관찰한 동작과 제안하는 대체 알고리즘을 각 문서에서 분리한다.
Windows/GTK/AppKit ABI를 호출할 수 있다는 사실만으로 WebView 호환성·성능·안정성이
입증되지는 않는다. 세 OS backend, 독립 vault 및 SDK의 현재 구현 여부와
실행 검증 여부를 기능 목록에서 따로 관리한다. 필수 실험과 통과 기준은 전환 문서에 있다.
per-run 로그, 장비 정보, 개인 경로, 원본 분석용 소스 덤프는 이 문서 집합에 넣지 않는다.
