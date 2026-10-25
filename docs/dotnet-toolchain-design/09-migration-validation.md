# 구현 순서·검증 gate·완료 조건

여기서 전환은 **구현 교체**다. 과거 사용자 호환·자동 데이터 migration·구형 API
adapter 유지가 목표가 아니다. 이 문서는 최초 설계의 구현 순서와 통과 기준을
보존한다. 후속 구현의 현재 진행 상태는 [고정 기능 목록](../desktop-replacement-coverage.md)을 따른다.

## 작업 패키지와 의존 순서

| 단계 | 구현 산출물 | 선행 조건 | 통과 기준 |
| --- | --- | --- | --- |
| A | 새 contract와 capability policy, asset/origin/profile 규칙 | 설계 maintainer issue | old contract alias 없이 대표 앱 설계 가능 |
| B | Dispatcher, DocumentSession, object/request lifetime | A | race·취소·shutdown의 pure managed tests |
| C1 | Windows Win32 + COM WebView2 vertical slice | B | managed/AOT 실제 WebView 생성·IPC·protocol·close |
| C2 | Linux GTK3 + WebKitGTK vertical slice | B | managed/AOT X11 및 native Wayland 경로 구분 |
| C3 | macOS AppKit + WKWebView, 필요 shim | B | arm64 main-thread·block·task-stop managed/AOT 실행 |
| D | menu/tray/image/paths, window API 완성 | 각 C | 공유 menu·accelerator·tray·DPI·reparent gate |
| E | dialog/clipboard/shortcut/notification 서비스 | B와 해당 C | OS 오류·취소·권한·실제 interaction gate |
| F | 독립 vault·선택형 key derivation | A, crypto source 검토 | vectors·atomic write·secret lifetime·AOT |
| G | 새 TS SDK, generators, plugin binding | A/B, C로 검증 | packed package로 import/type/runtime·IPC stream tests |
| H | CLI/build/package dependency 절단 | C/D/G, 선택 기능 E/F | Rust 없는 fresh consumer build·install lifecycle |
| I | 기존 Rust product 경로 제거 | 모든 채택 기능 gate | import/link/build graph 폐쇄성, 새 기본 경로 확인 |

C1/C2/C3는 독립적으로 구현 가능하지만 한 process에 두 UI event loop를 섞지 않는다.
플랫폼을 바꿔 가며 interface가 흔들리는 것을 막기 위해 먼저 B의 lifetime 계약을 고정한다.
패키지 분할은 compile/runtime 경계에 맞추고 모든 내부 class를 NuGet으로 나누지 않는다.

제안 assembly 구조는 Core(정책·계약), Desktop(공통 lifecycle),
Desktop.Windows/Linux/MacOS(interop·host), Generators, Build, CLI다.
Security.Vault와 선택 plugins는 기능을 사용하는 앱에만 포함한다.
플랫폼 package 선택은 compile-time/RID composition으로 하며 reflection scanning은 없다.
최종 public package 수는 소비자 restore·trim·distribution을 확인한 뒤 최소화한다.

## 첫 구현을 concrete하게 만드는 vertical slice

각 플랫폼에서 동일한 합성 앱을 실행한다.

1. local index.html을 가진 창 하나와 child WebView 하나를 생성한다.
2. document-start bootstrap을 설치하고 main-frame handshake를 완료한다.
3. 권한이 있는 typed endpoint로 숫자·문자열·binary 왕복을 수행한다.
4. fake source·subframe·unknown endpoint·wrong epoch를 거절한다.
5. worker에서 UI mutation을 요청하고 완료가 UI 적용 뒤에 도착하는지 확인한다.
6. asset request pending 중 navigation/close를 발생시켜 late response를 차단한다.
7. dialog 대기 또는 channel backlog 중 shutdown을 실행한다.
8. native 객체·callback registration·pending request를 모두 정리하고 loop를 반환한다.

Win32 callback 또는 COM vtable만 호출하는 POC는 C1의 일부 선행 위험만 줄인다.
WebView 실제 실행, native scheme, sender validation, profile lifetime은 독립 검증이다.
GTK/WK source inspection도 C2/C3 실행 증거가 아니다.

## 공통 불변식과 시험 설계

| 대상 | 주입하는 race / 오류 | 관찰할 결과 |
| --- | --- | --- |
| admission | enqueue와 stop 동시 실행 | admitted request만 정확히 한 terminal result |
| wakeup | drain clear 직전/직후 enqueue | queue에 남은 작업이 sleep으로 영구 고립되지 않음 |
| creation | parent close 후 async create callback | registry publish 없음, 반환 native object 해제 |
| document | navigation commit 뒤 옛 reply | 새 document에서 callback 실행 0건 |
| frame | child/raw/forged sender | capability가 없는 endpoint 실행 0건 |
| protocol | response와 stop 경합, pointer 재사용 | stopped task method 호출 0건, buffer 정확히 1회 해제 |
| resource | alias close·double close·generation 재사용 | 다른 live object 파괴 없음 |
| menu | shared subtree의 한 attachment 제거 | 남은 root의 accelerator 유지 |
| cancellation | mutation 완료 직후 token 취소 | 만들어진 object 결과 소실 없음 |
| stream | slow consumer·gap·duplicate·document close | bounded memory, deterministic terminal state |
| shutdown | callback 안에서 종료 요청 | 콜백 stack을 깨지 않고 종료, 반환 이후 callback 없음 |

테스트는 내부 구현 줄 수를 따라가지 않고 외부에서 관찰할 불변식으로 작성한다.
dispatcher scheduler·fake engine callback을 이용한 결정적 race tests와
실제 OS integration tests를 분리한다.
비밀·사용자 파일·clipboard·브라우저 profile을 fixture로 사용하지 않는다.

## 플랫폼 검증

| 환경 | 확인할 것 | 대체하지 못하는 것 |
| --- | --- | --- |
| Windows x64 physical | STA, HWND/COM, 최소화 생성, focus, menu/tray, dialog, DPI/IME | Linux/macOS 수명 |
| Linux X11 headless/WSLg | ABI, GLib callback, WebKit protocol, AOT | physical Wayland·native input·tray host acceptance |
| Linux physical Wayland | actual GDK backend, portal, focus/IME/clipboard/dialog, tray | 다른 compositor 또는 OS version의 모든 지원 |
| macOS arm64 physical | main thread, AppKit, WK scheme stop, reopen, menu/status item | macOS 12 최소 버전 acceptance |
| macOS minimum OS | 실제 해당 OS에서 availability·launch·WebView | 상위 OS CI 통과로 대체 불가 |

원격 접근은 해당 OS의 실제 세션에서 실행할 때 활용한다.
SSH 연결 성공이나 WSL 설치만으로 runtime 검증을 완료 처리하지 않는다.
다른 개발 작업의 display/session/build output을 점유하지 않도록 임시 독립 POC 경로를 쓴다.
장비 model·hostname·개인 경로를 결과 문서에 넣지 않는다.

## NativeAOT gate

프로젝트별로 managed 실행과 NativeAOT **publish 후 실행**을 모두 한다.
Windows .NET 8 baseline과 추가 SDK lane을 구분한다.
COM source generator 경고, trimming 경고, reflection serializer 의존을 검사한다.
reverse P/Invoke calling convention, struct layout, pointer width, UTF allocator,
GObject destroy-notify, ObjC block copy/dispose를 각 native smoke가 확인한다.

macOS shim은 compiler가 선언한 header와 .NET layout을 assertion으로 비교한다.
새 SDK가 지원하는 세 RID에 prebuilt native assets가 있는지 확인한다.
consumer가 Cargo 또는 clang을 호출하지 않도록 package-only consumer를 쓴다.
framework maintainer의 native build와 일반 consumer build는 별도 경로다.

## 기존 테스트를 쓰는 방법

기존 Core/desktop/isolation/dialog/BlazorHybrid tests는 실제 실패 사례와 security
invariant의 좋은 입력이다. 다만 구형 command string, enum 값, Rust debug representation,
old profile path를 assertion한다면 새 contract에 맞게 의미를 재검토한다.

상류 conformance 실패를 새 API의 실패로 자동 분류하지 않는다.
반대로 이름을 바꾸고 기존 보안 테스트를 삭제하는 것만으로 통과시키지 않는다.
보존할 안전성, 의도적으로 버린 동작, 아직 구현되지 않은 동작을 따로 표시한다.
BlazorHybrid를 채택하는 새 transport도 document ownership과 binary/JSON fidelity를
같은 ingress에서 검증하며 privileged 예외 통로를 만들지 않는다.

## 성능 측정

Rust 버전은 동작·성능 비교의 연구 baseline일 뿐, 호환성 gate는 아니다.
같은 합성 앱·데이터·engine version·deployment mode에서 다음을 비교한다.

- process start → window ready → first successful authorized IPC.
- small command와 large binary의 latency 분포, throughput, allocations.
- idle CPU, menu/tray-only windowless session의 wake 빈도.
- WebView 반복 생성/폐기 후 managed·native 메모리 추세.
- channel slow-consumer에서 queue bytes 상한.
- managed/AOT package size와 maintainer/consumer build 경로.

평균만으로 tail stall을 숨기지 않고 cold/warm cache를 분리한다.
목표 수치는 baseline 측정 후 정한다. JSON 왕복을 없애면 빨라질 수 있다는
추론과 실제 개선 결과를 구분한다. 브라우저 process 비용은 Rust 제거로 없어지지 않는다.
측정용 environment inventory·진단 archive·per-run report를 저장소나 CI에 추가하지 않는다.

## 최종 Rust 제거 체크

1. production csproj/targets/template/frontend package graph에서 Rust/Tauri runtime 참조 제거.
2. publish output의 native import와 shipped file을 확인해 netwiv-native 및
   Rust로 작성된 fallback/helper가 남지 않음.
3. Cargo/rustc가 없는 격리된 consumer 환경에서 restore/build/publish/launch.
4. framework의 정상 build/release가 upstream reference lane에 의존하지 않음.
5. 선택한 dialog/clipboard/notification/shortcut/vault 기능도 같은 환경에서 실행.
6. native dependency 목록은 OS library·공식 loader·승인된 C crypto·좁은 ObjC shim으로 설명 가능.
7. old scheme/config/API/format fallback과 upstream npm copied implementation 제거.
8. license/NOTICE는 남은 코드의 실제 provenance에 맞게 정리.

설계 문서는 삭제할 파일을 지금 삭제하라는 지시가 아니다.
동시 진행 중인 다른 구현 작업은 변경하지 않고, 후속 구현에서 이 목록을 적용한다.

## 위험과 중단 기준

| 위험 | 수준 | 대응 / gate |
| --- | --- | --- |
| GTK frame provenance | 최상 | main-frame handshake·forgery tests 전에는 guest bridge 공개 금지 |
| WK task/ObjC block 수명 | 최상 | native stop/reuse·shutdown POC 실패면 C3 중단, shim 경계 수정 |
| vault security | 최상 | 검증 primitive·vectors·format review 전에는 실제 비밀 저장 금지 |
| COM async create·reentrancy | 높음 | pump-first startup와 create rollback 실제 AOT 검증 |
| menu alias·accelerator graph | 높음 | shared-root 회귀를 통과한 후 전체 API 확장 |
| Wayland feature 제약 | 높음 | capability 결과를 명시; XWayland를 대신 성공 처리하지 않음 |
| scope 확대 | 중간 | 변경된 기능만 구현; 모바일·updater·notarization 확장을 추가하지 않음 |
| 과도한 추상화 | 중간 | OS API 차이가 실제로 필요한 service만 분리; generic native VM 금지 |

**완료란 설계상 모든 의존에 대체 책임이 있고, 실제 전환에서는 채택된 기능의
gate를 통과한 상태**다. 문서가 존재하거나 POC 하나가 통과했다는 이유로 제품 교체를
완료했다고 기록하지 않는다.
