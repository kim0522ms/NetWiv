# 남은 기능 범위: 유지할 사용자 기능과 버릴 구현 관습

이 문서는 독립 .NET 제품의 범위를 결정하기 위한 **검토안**이다. 제외 권고는
채택된 결정이 아니다. 코드, 지원 계약, 고정 기능 목록의 판정을 변경하지 않는다.
사용량 통계나 소비자 조사는 없으며, 아래 판단은 저장소의 구형·신형 호출 경로와
구체적인 앱 사용 시나리오에 근거한다. 구현이 어렵거나 검증이 안 됐다는 이유만으로
사용자 기능을 불필요하다고 분류하지 않는다.

기준은 [설계 원칙](../design-principles.md), [현재 제품 경로](../desktop-toolchain.md),
[고정 기능 목록](../desktop-replacement-coverage.json)이다. 고정 baseline `c9ca245`의
106개 사용 사례와 해당 플랫폼 조합 **414개 분모를 유지한다**. 아래에서 기능 일부를
의도적으로 제외해도 원래 사용 사례의 나머지를 완성한 것으로 계산하지 않는다.
기존 generated upstream 자료와 비교 기준도 그대로 보존한다. 실행 현황 수치는
동시 작업으로 바뀌므로 여기 복사하지 않는다.

플랫폼 약어: W = Windows x64, X = Linux X11 x64, Y = Linux native Wayland x64,
M = macOS arm64. `유지`는 실행 검증까지 필요하다는 뜻이며, 현재 통과 선언이 아니다.
`재설계`는 사용자 목적을 다른 계약으로 제공한다는 권고다. `제외`는 명시한 세부
동작을 새 지원 계약에 넣지 않는다는 권고이며, 해당 broad case의 점수는 올리지 않는다.

## 먼저 결정할 후보

| 안정 ID / 플랫폼 | 구형 실제 경로 → 현재 경로 | 사용자 시나리오와 비용 | 권고·확신도·결과 |
| --- | --- | --- | --- |
| `WEB-DEVTOOLS` / W, M; X/Y는 유지 | 구형 `internal_toggle_devtools`는 Wry의 조회 후 open/close를 호출한다. 신형 W는 open만 제공하고 조회는 `null`, close는 오류다. M은 inspector 조작을 거부한다. GTK는 공개 inspector show/close와 상태 signal이 있다. [S1][S2] | 개발 중 디버깅과 release의 검사 허용 정책은 필요하다. 하지만 inspector 창의 강제 닫기·정확한 상태 조회를 위해 엔진 내부 객체나 별도 창을 추적하면 버전 결합과 오인식 위험이 생긴다. | **재설계, 높음**: 개발 허용 정책과 OS가 제공하는 검사 경로 유지. W close/query와 M의 사설 inspector 조작을 portable 보장에서는 제외. .NET 로그·IDE 디버거는 host 진단 보조이며 DOM inspector의 동등 대체가 아니다. GTK의 release 정책 우회 문제는 반드시 수정·검증해야 하며 제외 근거가 아니다. |
| `WIN-EFFECTS` / W/X/Y/M | 구형 W는 Blur/Acrylic/Mica/Tabbed 변형을 고르고 적용 오류도 무시했다. Linux shadow/effects는 no-op이었다. M은 다수 material/state/radius를 조립했다. 신형 W는 지원 OS의 DWM backdrop, M은 소유 Blur, Linux는 None만 허용한다. [S3] | 제품의 투명한 창과 읽기 쉬운 native appearance는 가치가 있다. 모든 옛 material, 구형 blur 및 효과별 색·반경을 재현하는 일은 OS 버전/합성기마다 비용이 다르며 시각적으로도 동등하지 않다. | **재설계, 높음**: 불투명 기본값과 지원되는 native backdrop의 작은 집합 유지. 구형 W blur·모든 material의 일대일 대응·Linux compositor 효과의 portable 보장은 제외 권고. CSS 배경은 UI 대안일 뿐 뒤쪽 데스크톱을 합성하는 native blur와 같지 않다. 투명도 자체와 대비·hit-test 검증은 삭제하지 않는다. |
| `TRAY-INTERACTION`, `EXT-POSITIONER` / X/Y; W/M 기능은 유지 | 구형 선택 경로인 libappindicator는 tooltip no-op, rect None, menu 제거에도 제약이 있었다. 신형 Ayatana 경로는 이를 오류와 capability로 드러내며 menu 선택을 제공한다. W/M에는 실제 이벤트·위치 경로가 있다. [S4] | 상주 앱의 열기/일시정지/종료 메뉴와 host 복구는 필요하다. Linux에서 raw hover·모든 버튼·정확한 rectangle을 항상 제공하려면 별도 SNI/DBusMenu 구현·host별 의미·메뉴 revision·재등록까지 소유한다. | **재설계, 높음**: Linux 기본 context menu와 상태 갱신 유지. 정확한 tray geometry/raw pointer를 전 OS 공통 보장에서 제외. tray anchored popup 앱은 X에서도 해당 host가 위치를 주지 않으면 정확한 배치가 불가능하다고 알린다. 화면 모서리 배치는 명시적인 대안이며 같은 위치 보장이 아니다. W/M pointer·메뉴 품질이나 M tray 복구 누락까지 불필요하다고 볼 근거는 없다. |
| `WIN-POSITION`, `EXT-POSITIONER`, `WIN-FLAGS`, `WIN-PLATFORM-OPTIONS` / Y | 신형은 전역 이동/center, topmost, workspace와 nondefault focus 정책의 일부를 사전 거부한다. 구형 Tao의 API가 존재해도 compositor 제한을 제거하지 못한다. [S5] | tray popup, always-on-top 패널, 창 복원은 실제 가치가 있다. 그러나 compositor 사설 확장이나 XWayland 전환으로 구현하면 지원 플랫폼 의미가 바뀌며 데스크톱 정책을 우회한다. | **공개 native 기능에 한정해 재설계, 높음**: Y의 강제 전역 위치·portable topmost·임의 workspace/focus 강제를 제외 권고. 지원되는 크기/상태 복원과 사용자 제스처 기반 창 조작은 유지한다. X/W/M 위치와 multi-monitor 검증을 제거하지 않는다. 새 compositor 기능은 별도 명시적 기능 확장 판단이 필요하다. |
| `WIN-PLATFORM-OPTIONS` / W/X/Y/M: cursor warp·grab·일부 shape | 구형은 Tao cursor setter를 호출한다. 신형 W는 SetCursorPos/ClipCursor와 제한된 composition cursor, X는 GDK warp/confine, Y는 warp/grab 거부, M은 공개 cursor 집합과 lock만 제공한다. [S6] | 3D viewport·원격 조작 앱에는 상대 입력/lock이 유용하다. 일반 폼·목록 앱에는 CSS cursor와 DOM pointer capture가 충분할 수 있다. 전역 pointer 조작은 focus/접근성·해제 실패·다른 창 입력에 영향을 주며 lock과 confinement도 같은 의미가 아니다. | **재설계, 중간**: OS 전역 warp와 모든 Tao shape/lock의 공통 동등성은 기본 필수 범위에서 제외 권고. 이미 있는 공개 API의 기능은 즉시 삭제하지 않는다. 실제 3D/원격 입력 요구가 있다면 해당 플랫폼의 별도 계약을 유지한다. DOM pointer capture는 OS lock의 대체가 아니며 Pointer Lock 지원도 엔진에서 확인해야 한다. move/resize gesture·cursor 가시성·창 click-through는 별도 사용자 기능이므로 유지한다. |
| `WIN-PLATFORM-OPTIONS` / W/X/Y/M: workspace·bottommost·badge·titlebar 세부값 | 구형은 bottommost, workspace, badge label, title/tab/traffic-light 옵션을 플랫폼 adapter로 전달한다. 신형은 public owner/titlebar/attention 및 W progress, M badge/workspaces 등의 부분집합을 제공한다. [S7] | resident utility의 taskbar 제외, 문서 앱의 owner, 읽지 않은 항목 badge와 작업 progress는 사용자 가치가 있다. 반면 virtual-desktop pinning, 정확한 traffic-light 좌표, native tab 그룹은 OS별 의미·레이아웃·수명이 다르다. | **플랫폼 기능으로 재설계, 중간**: OS 공통 동등성은 제외하되 owner/표준 titlebar·attention/progress/badge 목적은 유지. Windows 전용 native tab처럼 새 기능을 발명하지 않는다. 정확한 tabbing/button inset·bottommost는 실제 대상 앱 요구를 확인하기 전 기본 필수로 확대하지 않는다. CSS 앱 탭은 native window tabbing과 동등하지 않다. |
| `WIN-PLATFORM-OPTIONS` / W/X/Y/M: content protection | 구형은 `contentProtected`와 `set_content_protected`를 Tao에 전달했다. 이는 화면 캡처가 실제로 차단됐다는 검증은 아니다. 신형 public window 옵션/interaction에는 대응 필드가 없다. [S7][S8] | 상담·비밀 입력 화면의 화면 공유 노출 억제는 유용한 목적이다. OS·캡처 경로마다 적용 범위가 다를 수 있으며 모든 캡처·카메라까지 막는 보호로 표현하면 안 된다. | **목적 유지·플랫폼 계약 재설계, 중간**: 불필요한 미용 옵션으로 묶어 제외하지 않는다. 실제 공개 OS 지원과 캡처 경로를 확인한 뒤 지원 범위를 결정한다. 민감정보를 표시하지 않는 UI나 짧은 표시 시간은 별도 완화이며 화면 캡처 제한의 동등 대체가 아니다. 현재 신형에 없다는 사실도 명시적으로 남겨야 한다. |
| `WEB-ENGINE-OPTIONS` / W: browser extension 허용 | 구형은 `browserExtensionsEnabled`를 WebView2 builder에 전달한다. 신형 `WebViewOptions`에는 그 필드가 없으며 owned browser-argument token 경로는 별도로 있다. [S8] | 확장 기반 브라우저 제품에는 유용할 수 있지만 NetWiv의 typed .NET host endpoint와 다른 확장 실행·권한·프로필·업데이트 수명을 도입한다. arbitrary flag로 켜는 것만으로 확장 지원 계약이 성립하지 않는다. | **기본 계약에서 제외 권고, 중간**: 현재 목표의 앱 host에는 정적 .NET plugin과 명시적 guest endpoint를 사용한다. 이는 기존 브라우저 확장을 실행하는 대체가 아니다. 확장이 핵심인 소비자가 있다면 별도 요구로 다시 결정해야 한다. 해당 세부 동작은 자동 대체 완료로 취급할 수 없다. |
| `WEB-ENGINE-OPTIONS` / W/X/Y/M: arbitrary flags·언어·프록시·프로필 경로 | 구형 추가 browser args는 W 조건부 경로였으며 다수 옵션이 OS별로 달랐다. 신형 W는 tokenized args와 context key, GTK는 process 고정 언어와 별도 proxy/profile, M은 공개 baseline에 없는 override를 거부하고 OS-managed store를 쓴다. [S9] | 인증·프록시·프로필 격리는 실제 네트워크/보안 요구다. context를 언어별로 위장하거나 private preferences를 쓰면 창 사이 설정 오염과 프로필 잠금 문제가 생긴다. | **유지+경계 재설계, 높음**: typed UA/proxy/profile과 supported 언어를 유지한다. 전 엔진 arbitrary flags와 같은 custom data-directory·context별 언어 격리 보장은 제외. `.NET HttpClient`는 host 통신 대안이며 브라우저 subresource/WebSocket·로그인 traffic proxy의 대체가 아니다. Linux 언어 변경은 새 process, M의 지원 불가 요청은 명시적 실패로 남긴다. |
| `WEB-ENGINE-OPTIONS` / M: background scheduling | 구형 `backgroundThrottling`은 macOS 14+ inactiveSchedulingPolicy를 설정했고 12/13에서는 기본값을 유지했다. hidden/minimized와 detached WebView도 같은 조건이 아니다. 신형에는 대응 옵션이 없다. [S10] | background 작업·재생·긴 처리 자체는 유용하다. WebView timer가 항상 특정 주기로 실행된다는 제품 보장은 구형도 제공하지 않았다. backend 작업과 DOM/미디어 작업의 수명도 다르다. | **작업 소유권 재설계, 중간**: 신뢰해야 하는 백그라운드 업무는 .NET lifecycle/service와 취소 가능한 worker에서 수행. 정확한 구형 scheduling selector 동등성은 필수 범위에서 제외 권고. UI media/WebRTC·detached page 동작은 .NET worker로 동등 대체되지 않으므로 해당 앱 요구가 있으면 public OS-version 한정 옵션을 별도 검토한다. 일반 작업의 지속성까지 불필요하다고 판단하지 않는다. |
| `WEB-ENGINE-OPTIONS`, `WIN-PLATFORM-OPTIONS` / W/M: 작은 engine·appearance 옵션 | 구형에는 autofill, zoom hotkeys, JS disable, Fluent overlay scrollbar, link preview, acceptFirstMouse 등이 전달됐다. 신형 public 옵션에는 대응 필드가 없다. [S8][S10] | scrollbar/preview는 선택적 UI 정책, activation click은 잘못된 첫 동작을 피하는 사용성, autofill은 credential UX다. JS disable은 static viewer에는 유효하지만 privileged bridge가 있는 앱 페이지와 충돌한다. 서로 다른 가치를 한꺼번에 미용 옵션으로 분류할 수 없다. | **세분화, 중간**: scrollbar·정확한 preview 기본값은 공통 필수에서 제외 권고. activation click·autofill 정책은 사용자 조작/자격정보 문제이므로 유지 후보로 남긴다. JS-disabled 보안 viewer가 필요하면 별도 unprivileged browsing 모드로 설계하고 IPC가 되리라 약속하지 않는다. CSS/zoom UI는 대안이지만 engine의 credential 저장 정책이나 JS 차단과 동등하지 않다. |
| `GEN-TYPESCRIPT` / W/X/Y/M | 구형/신형 모두 지원하는 DTO 모양과 static codec의 경계가 있다. 신형은 closed/recursive generic, record/constructor, tagged union 등을 제공하되 특정 init·optional `constructor` key·metadata mode는 진단한다. explicit static JsonTypeInfo와 수동 descriptor 경로가 있다. [S11] | 일반 record·collection·nullable·상속 DTO가 TS와 다르게 전송되면 실사용 오류다. 반면 모든 custom converter/런타임 metadata/TS structural type의 완전 동등성은 정적 생성과 충돌한다. `constructor` optional key는 JS prototype까지 고려해야 한다. | **일반 DTO 자동화 유지, 불가능한 자동 동등성 제외 권고, 높음**: 정상적인 .NET DTO를 불필요하다고 제거하지 않는다. arbitrary converter는 baseline도 자동 지원하지 않았으므로 새 누락 기능처럼 세지 않는다. 명시적 static codec·전용 wire DTO·수동 descriptor는 실제 usable 대안이지만 자동 생성 broad case의 pass는 아니다. 현재 P를 I로 올릴 근거가 되지 않는다. |
| `MENU-NATIVE-ROLES` / W/X/Y/M | 구형은 Muda 역할을 노출하나 GTK는 libxdo feature를 채택하지 않았다. 신형은 M의 native roles와 W/GTK의 명시적 부분집합을 제공하고 W 편집 role을 전역 키 주입으로 구현하지 않는다. [S12] | native menu의 copy/paste/undo, disabled ancestor, 현재 focus 대상은 일반 앱의 기본 기능이다. 역할 이름을 맞추려고 foreground와 무관한 키를 주입하면 다른 앱에 입력을 보낼 수 있다. | **사용자 기능 유지, 역할 이식성 재설계, 높음**: 정확한 소유 WebView/native responder target을 검사하는 공개 실행 경로를 사용한다. 플랫폼에 없는 role selector·안전하지 않은 global input 우회는 제외. 단순 DOM `execCommand`나 가짜 key event로 native 편집 결과를 통과 처리하지 않는다. |

이 표의 engine 세부 옵션은 broad case를 쪼개어 점수를 얻자는 제안이 아니다.
특히 `WEB-ENGINE-OPTIONS`의 현재 설명은 “adopted owned fields”에 집중한다.
구형 `webview.rs`에 실제로 전달되지만 새 `WebViewOptions`에 없는 세부 옵션을
의도적으로 채택하지 않을지 먼저 결정해야 한다. 채택한 필드만 구현됐다는 사실로
모든 구형 옵션을 대체했다고 판정하면 안 된다. 현황 파일의 판정은 고정 목록의
전체 조건과 실제 검증에 따라 별도로 관리한다.

## 제외하면 안 되는 남은 사용자 기능

아래 항목은 주요 미검증·부분 구현 범위를 전부 기능 삭제 대상으로 오해하지 않도록
묶은 것이다. 기존 검증된 하위 경로를 다시 실패로 분류하지 않으며, source/managed
검증과 실제 OS interaction의 차이는 기존 목록의 플랫폼별 scope를 따른다.

| 안정 ID / 플랫폼 | 유지할 목적과 남은 확인 | .NET 대안의 경계 / 권고 |
| --- | --- | --- |
| `APP-VISIBILITY`, `APP-REOPEN` / 주로 X/Y/M | resident 앱의 show/hide, Dock/activation, 실제 reopen/URL 수신. GUI가 없는 앱도 종료·재표시 정책이 필요하다. | `DesktopSession`/native activation의 계약을 유지. endpoint만 호출하는 headless tests가 OS reopen을 대체하지 않는다. **유지, 높음**. |
| `WIN-GEOMETRY`, `WIN-STATES`, `WIN-FLAGS`, `WIN-MONITORS`, `WIN-FOCUS-INPUT`, `EXT-WINDOW-STATE` / W/X/Y/M | DPI·다중 모니터/음수 좌표, 정상 bounds 복구, 실제 focus·IME·drop, 재시작 후 사용자 창 배치. owner·자식 view 수명도 유지한다. | OS-supported 차이는 명시하되 캐시 성공으로 대체하지 않는다. 브라우저 IME를 그대로 쓴다는 사실도 실제 입력 수용성의 검증 면제가 아니다. **유지, 높음**. |
| `WEB-NAVIGATION`, `WEB-CHILD`, `WEB-REPARENT`, `WEB-PROFILE`, `WEB-DATA`, `WEB-ENGINE-OPTIONS` / 남은 M·GTK subset 포함 | navigation error/취소, child identity, context 격리·정리, printing 결과. child/reparent를 단순 URL reload로 바꾸면 세션과 권한 의미가 달라진다. | async .NET 소유권은 적절한 대체 구조이며 native 실행이 필요하다. print submission과 실제 출력/취소는 구분한다. `.NET` 파일 삭제는 engine data-store 정리와 동등하지 않다. **유지, 높음**. |
| `MENU-ACCELERATOR`, `MENU-NATIVE-ROLES`, `TRAY-LIFETIME`, `TRAY-INTERACTION` / W/X/Y/M | 메뉴 실제 선택·keyboard routing·shell/status-host 복구, 무창 상주, disposal. 기존 X tray 복구를 다른 OS의 증거로 돌리지 않는다. | 메뉴는 native public 역할 중심으로, tray는 지원 host/capability 중심으로 유지. M 복구 누락을 앱 상주 기능이 불필요하다는 이유로 덮지 않는다. **유지, 높음**. |
| `IMAGE-DECODE`, `PATH-DIRECTORIES`, `DIALOG-FILES`, `DIALOG-MESSAGE`, `DIALOG-CANCEL`, `CLIP-TEXT`, `CLIP-HTML`, `CLIP-IMAGE` / 해당 미검증 OS | PNG/ICO fidelity·malformed 실패, 실제 OS directory, file/message dialog 선택·취소·종료, clipboard 실제 ownership/roundtrip. | BCL path와 native decoder·dialog·clipboard 경로의 조합은 적절하다. synthetic data로 검증하되 사용자 clipboard/content를 임의 증거로 사용하지 않는다. decoding bitfield/RLE 보완은 진행 중인 기능 완성 작업이며 삭제 후보가 아니다. **유지, 높음**. |
| `SHORTCUT-ACTIVATE`, `SHORTCUT-RELEASE`, `NOTIFY-SUBMIT`, `NOTIFY-DISPLAY` / W/X/Y/M | 비활성 앱 단축키, 눌림/해제, portal consent, 실제 OS identity/banner/center/소리. | .NET event/timer는 inactive-app global shortcut이나 native notification을 대신하지 못한다. release는 push-to-talk 등 독립 가치가 있어 “일반 앱에는 적다”만으로 제거할 근거가 부족하다. **유지, 높음**. |
| `EXT-OPENER`, `EXT-AUTOSTART`, `EXT-DEEP-LINK`, `BUILD-CONSUMER` / W/X/Y/M의 남은 subset | 외부 앱/파일 관리자 실제 열기, 로그인 launch, 외부 URL의 시작·상주 앱 전달, package-only Wayland GUI. | Process/registration 함수의 성공만으로 OS 실행을 주장하지 않는다. host 승인·literal args·integration 소유권을 유지한다. 사용자의 login/default-handler 설정을 불필요하게 바꾸지 않는 별도 acceptance가 필요하다. **유지, 높음**. |
| `TS-PACKAGE`, `TS-DESKTOP`, `GEN-TYPESCRIPT` / 남은 OS·모양 | packed SDK, 실제 native wrapper의 권한/대상/취소·document disposal, typed wire contract. | JS package 자체는 AOT 코드가 아니지만 연결된 native host의 AOT 검증은 별개다. 가짜 service 통과로 native wrapper를 승격하지 않는다. **유지, 높음**. |
| `CLI-SIGNER`, `PACKAGE-SIGNING`, `CLI-COMPLETIONS`, `PACKAGE-LIFECYCLE` / W/X/Y/M의 채택된 조합 | 기존 서명 실행·실패 전달, 실제 shell completion, install/upgrade/repair/uninstall과 앱 데이터·외부 변경 보존. | dotnet publish·기존 OS installer/sign 도구는 적절한 대체다. 설치 형식을 제공하면서 데이터 보존이나 실패 복구를 부가 기능으로 제외하지 않는다. Windows per-machine을 계속 설정으로 제공하면 그 실행 검증도 필요하다. Mac copy/replace와 AppImage의 교체는 MSI repair와 다른 계약으로 검사한다. **유지, 높음**. |

## 이미 충분한 대체와 이미 정해진 차이

- C# dispatcher·정적 endpoint/plugin 등록·문서 권한과 수명은 Tao enum/Rust macro/
  Tauri command string을 공개적으로 복제할 필요가 없다. `IAsyncDisposable`,
  source-generated codec, bounded stream, NuGet/MSBuild가 대응하는 .NET 구조다.
  유용한 요청/이벤트/stream/plugin 기능은 그대로 유지한다.
- `CLI-CONFIG`의 완전한 config 선택과 MSBuild RID 조건은 구형 JSON5/TOML 탐색·
  merge 규칙의 복제가 필요 없다. 선택한 설정이 build/resource/bundle 전체에서
  같다는 사용자 보장은 유지한다. `CLI-PLUGIN`의 정적 명시 등록도 runtime reflection
  discovery를 복제할 필요가 없다.
- `VAULT-SECRETS`/`VAULT-PERSIST`/`VAULT-PROCEDURES`의 새 저장소는 구형 IOTA
  snapshot/command 형식을 복제하지 않는다. 하지만 encrypted storage·atomic commit·
  비밀을 꺼내지 않는 서명이라는 목적은 유지한다. BCL/OS credential store만으로
  portable vault와 key procedure가 동등해진다고 주장하지 않는다. [S13]
- `BLAZOR-AOT`는 이미 모든 대상에서 R이며 새로운 제외 후보가 아니다. 공식 managed
  renderer를 쓰는 `BLAZOR-MANAGED`는 유지한다. 구형 자체 AOT Razor renderer의
  재개발을 권고하지 않는다. JS/TS UI와 AOT host는 다른 제품 선택이며 Razor AOT의
  동등 대체나 고정 목록의 pass가 아니다. [S14]
- Linux tray의 사용자 지정 임시 디렉터리와 성공 no-op은 새 계약에 불필요하다.
  host-owned private 임시 파일·예산·cleanup은 적절한 대체이며 신뢰 경계는 더
  명확하다. 새 registry/setter를 만들어 구형 기구를 복제할 이유가 없다. [S4]

## 권고 순서와 결정 조건

1. **공개 API 제한을 먼저 계약으로 확정:** DevTools 불가능 조작, native Wayland
   강제 전역 위치/정책, 구형 효과 변형, Linux tray portable raw interaction을
   명시적 기능 제한으로 승인할지 결정한다. 기능이 있는 OS의 구현과 검증은 유지한다.
2. **미채택 engine 옵션을 명시적으로 정리:** browser extension, small appearance
   옵션, background scheduling을 각각 판단한다. arbitrary args가 있으므로 전부
   지원된다는 주장은 금지한다. 첫 클릭·autofill·JS-disabled viewer는 사용자 가치가
   달라 일괄 제외하지 않는다.
3. **핵심 미검증 경로를 완료:** 실제 창 상태·입력·메뉴/tray·dialog/clipboard·
   notification·activation·package lifecycle을 우선한다. 이미 시행한 focused gate와
   앞으로 필요한 실제 상호작용을 구별한다. packaged artifact가 현재 소스보다 이전이면
   새 소스 검증을 그 package에 소급하지 않는다.
4. **성능과 지원 범위를 독립 판정:** 할당량 개선이 latency/처리량 저하를 상쇄한다고
   가정하지 않는다. 같은 engine/workload/deployment mode의 반복 성능 문제는 설계를
   고칠 이유이며 유용한 기능을 제거할 자동 근거가 아니다.

제외를 채택하기 전에 maintainer가 해당 사용자 시나리오를 받아들일지 결정해야 한다.
그 뒤 변경할 계약의 플랫폼/OS 버전, 호출 결과, 명시적 대안, migration, 검증을
관련 설계와 API 문서에 반영한다. baseline 분모 및 과거 비교 자료는 변경하지 않는다.
지원 계약에서 뺀 세부 동작을 완료로 계산하지 않으므로 이 검토안 자체로 구현률이나
실행 검증률이 오르지 않는다.

## 소스 근거

링크는 판정의 검토 진입점이다. 여기서 새 native 실행이나 빌드·GUI 검증은 하지 않았다.
구형 소스는 역사적 참고이며 신형 제품의 acceptance 증거가 아니다.

- **[S1]** 구형 [WebView command dispatch](../../native/netwiv-native/src/runtime/webview.rs)
  `plugin:webview|internal_toggle_devtools`; 신형
  [W WebView features](../../src/NetWiv.Desktop.Windows/WindowsWindow.WebViewFeatures.cs),
  [M WebView features](../../src/NetWiv.Desktop.MacOS/MacOSWindowFeatures.cs),
  [GTK features](../../src/NetWiv.Desktop.Linux/LinuxFeatures.cs).
- **[S2]** [공유 capability와 nullable 관찰값](../../src/NetWiv.Desktop/DesktopFeatures.cs),
  [Apple shim의 공개 API 경계](../../native/netwiv-apple/README.md).
- **[S3]** 구형 [platform effects](../../native/netwiv-native/src/runtime/platform.rs)
  `set_shadow`/`set_window_effects`, [M material](../../native/netwiv-native/src/macos.rs);
  신형 [W state](../../src/NetWiv.Desktop.Windows/WindowsWindow.State.cs),
  [GTK features](../../src/NetWiv.Desktop.Linux/LinuxFeatures.cs),
  [M features](../../src/NetWiv.Desktop.MacOS/MacOSWindowFeatures.cs).
- **[S4]** [tray 설계의 실제 baseline 제한](05-menus-tray.md#linux),
  구형 [tray adapter](../../native/netwiv-native/src/resources/trays.rs),
  신형 [Linux tray](../../src/NetWiv.Desktop.Services/LinuxTray.cs),
  [positioner](../../src/NetWiv.Desktop.Extensions/WindowPositioner.cs).
- **[S5]** [창·focus 계약](03-tao.md),
  [GTK capabilities와 명시적 거부](../../src/NetWiv.Desktop.Linux/LinuxFeatures.cs),
  [GTK interaction](../../src/NetWiv.Desktop.Linux/LinuxInteractions.cs).
- **[S6]** 구형 [window cursor dispatch](../../native/netwiv-native/src/runtime/window.rs);
  신형 [공유 interaction 계약](../../src/NetWiv.Desktop/AdvancedFeatures.cs),
  [W cursor ownership](../../src/NetWiv.Desktop.Windows/WindowsWindow.Interaction.cs),
  [GTK interaction](../../src/NetWiv.Desktop.Linux/LinuxInteractions.cs),
  [M interaction](../../src/NetWiv.Desktop.MacOS/MacOSInteraction.cs).
- **[S7]** 구형 [window options/dispatch](../../native/netwiv-native/src/runtime/window.rs),
  [M window configuration](../../native/netwiv-native/src/macos.rs);
  신형 [owned interactions](../../src/NetWiv.Desktop/WindowInteractions.cs)와 [S6] adapter.
- **[S8]** 구형 [WebView creation](../../native/netwiv-native/src/runtime/webview.rs),
  신형 [public options](../../src/NetWiv.Desktop/Contracts.cs)와
  [context options](../../src/NetWiv.Desktop/DesktopFeatures.cs).
- **[S9]** 신형 [W context/arguments](../../src/NetWiv.Desktop.Windows/WindowsWindow.cs),
  [Linux context acquisition](../../src/NetWiv.Desktop.Linux/LinuxDesktopBackend.cs),
  [M context acquisition](../../src/NetWiv.Desktop.MacOS/MacBrowserContext.cs),
  [언어·profile 설계](04-wry.md#originassetsprofiles의-새-설계).
- **[S10]** 구형 [M WebView 옵션과 검증 경계](../macos-webview-options.md),
  실제 adapter는 [S8]의 WebView creation. 이 문서는 구형 runtime 설명이다.
- **[S11]** [생성기](../../src/NetWiv.Desktop.Generators/DesktopEndpointGenerator.cs),
  [고정 목록 `GEN-TYPESCRIPT`의 지원 모양·진단·수동 경로](../desktop-replacement-coverage.json),
  [frontend/build 설계](08-build-frontend.md).
- **[S12]** [menu graph·기본 역할·안전한 target 경계](05-menus-tray.md),
  구형 [menu adapter](../../native/netwiv-native/src/resources/menus.rs),
  신형 [공유 메뉴](../../src/NetWiv.Desktop.Services/Menus.cs).
- **[S13]** [구형 Stronghold 목적과 새 vault 경계](07-stronghold.md),
  [새 vault](../../src/NetWiv.Security.Vault/SecretVault.cs).
- **[S14]** [현재 Blazor host](../../src/NetWiv.Desktop.Blazor/BlazorDesktopHost.cs),
  [현재 toolchain의 managed·untrimmed 경계](../desktop-toolchain.md),
  [고정 목록 `BLAZOR-AOT`](../desktop-replacement-coverage.json).
