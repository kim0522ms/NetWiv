# Tao: 이벤트 루프·창·입력 교체

대상: Tao 0.36.0. [고정 소스 위치](10-sources.md#tao).
Tao의 핵심은 렌더링 엔진이 아니라 OS 이벤트를 공통 이벤트 순서와 창 상태로
바꾸는 일이다. 알고리즘 복잡도보다 재진입, OS ownership, 메시지 순서가 중요하다.

## Windows 소스 관찰

`platform_impl/windows/event_loop.rs::run_return`은 `GetMessageW`를 실행하고
선택적인 message hook을 거친 뒤 translate/dispatch한다.
`EventLoopProxy::send_event`는 channel과 숨은 target window를 이용해 UI를 깨운다.
`ControlFlow::Poll/Wait/WaitUntil/ExitWithCode`를 같은 이벤트 모델로 노출하며,
wait thread와 메시지로 deadline wake를 조율한다.

`event_loop/runner.rs::send_event`는 handler가 실행 중이면 이벤트를 버퍼에 넣는다.
현재 handler가 반환한 다음 버퍼를 배출한다. 버퍼의 mutable borrow를 잡은 채
다음 callback을 호출하지 않는다. 상태 순서는 다음과 같다.

```text
Uninitialized -> HandlingMainEvents -> HandlingRedrawEvents -> Idle
                         ^                                  |
                         +----------------------------------+
Idle -> Destroyed
```

이 순서는 공통 event lifecycle을 보장하는 용도다. .NET replacement가
Tao의 모든 redraw phase enum을 그대로 공개할 필요는 없지만, callback 순서와
재진입 중 state mutation 보호는 유지해야 한다.

`window_state.rs`와 window procedure는 HWND의 실제 상태와 캐시를 맞춘다.
현재 NetWiv는 TaskbarCreated에서 COM 호출이 window procedure로 재진입하는
deadlock을 피하는 Tao 버전을 고정하고 있다.
따라서 “UI thread 하나니까 lock이 있어도 안전”하다는 가정은 틀리다.

## Linux 소스 관찰

`platform_impl/linux/event_loop.rs`는 GTK application과 GLib main context를
사용한다. window signal을 event queue에, redraw를 별도 queue에 넣고
`run_return`의 `NewStart -> EventQueue -> DrawQueue` 상태로 배출한다.
마지막에 `gtk::main_iteration_do(blocking)`로 toolkit event를 처리한다.
`WaitUntil`은 deadline·queued event에 따라 대기 여부를 바꾼다.
remote GIO instance는 activate를 primary로 전달한 다음 반환하는 경로가 있다.

창의 위치·모니터·입력은 GTK/GDK가 제공하는 기능에 의존한다.
Wayland에서는 compositor가 전역 위치·프로그램에 의한 활성화 등을 제한한다.
GDK backend가 Wayland라는 사실은 별도 X11 연결을 사용하는 플러그인의
native Wayland 동작을 증명하지 않는다.

## macOS 소스 관찰

`platform_impl/macos/event_loop.rs::run_return`은 process main thread에서
`NSApplication.run`으로 들어간다. `observer.rs`의 CoreFoundation observers는
after-wait와 before-wait 구간에 이벤트 배출을 연결한다.
`Proxy::send_event`는 channel enqueue 뒤 CFRunLoopSource signal/wakeup을 한다.
source를 common modes에 추가하는 것은 메뉴 tracking 같은 run-loop mode에서도
wake를 받는 데 관련된다.

`app_delegate.rs`, `window_delegate.rs`, `view.rs`는 reopen, open URLs,
close 요청, window/input 이벤트를 연결한다.
AppKit 객체의 autorelease pool과 delegate retention은 Rust 소유권만으로
자동 해결되는 부분이 아니다.

## 대체 알고리즘

### Win32 dispatcher

1. main STA를 확인하고 DPI awareness/manifest 전제를 갖춘 뒤 UI window class 등록.
2. window procedure는 static `UnmanagedCallersOnly` entry point.
   HWND → session/object generation 연결은 native userdata 또는 별도 registry로 관리.
3. dispatcher용 message-only HWND에 작업 wakeup을 전송한다.
   **TaskbarCreated broadcast를 받을 tray용 창은 별도 hidden top-level HWND**로 둔다.
   message-only window가 broadcast를 받는다고 가정하지 않는다.
4. `GetMessage`의 양수·0·-1을 구분하고 accelerator translation 후 dispatch한다.
5. control operation은 common queue에서 처리하고 `WM_NCDESTROY`에서
   연결을 제거한 뒤 GC root를 해제한다. `WM_DESTROY`와 혼동하지 않는다.
6. resize/move modal loop 중에도 wake가 처리되는지 확인한다.
   외부 callback에 락을 들고 들어가지 않는다.

Tao의 helper wait thread를 곧바로 복제하지 않는다. OS timer/waitable timer 또는
deadline 기반 wake를 기존 pump에 통합하고, idle busy-spin이 없는지 확인한다.
게임용 redraw scheduler 전체는 NetWiv desktop API가 요구하지 않는 한 만들지 않는다.

### GTK dispatcher

GTK 초기화 및 GMainContext ownership을 한 UI thread에 고정한다.
worker가 등록하는 source는 UI context에 명시적으로 attach한다.
`g_main_context_invoke_full`은 조건에 따라 inline 실행될 수 있으므로
`Post`의 “항상 다음 turn” 계약을 위해 GSource를 사용한다.
destroy-notify는 UI thread 보장이 없으므로 managed root 해제만 하거나
별도 UI teardown과 구분한다.

GObject signal callback은 필요한 값만 복사하고 실행 queue에 넣는다.
동기 반환이 필수인 delete-event와 같은 OS callback은 최소 policy snapshot만
조회한다. 비동기 guest 응답을 기다리며 main loop를 중첩하지 않는다.
새 close API는 backend의 동기 veto와 명시적인 비동기 close deferral을 구분한다.
deferral은 OS close를 먼저 막고 loop에 복귀한 후 처리하며, 완료·취소·timeout은
host가 정한 정책으로 결정한다. guest listener 존재만으로 영구 veto를 주지 않는다.
force destroy는 deferral을 종결하고 즉시 teardown 경로로 들어간다.

### AppKit dispatcher

main thread에서 NSApplication을 설정하고 run한다. main run loop에 wake source를
common modes로 등록한다. autorelease pool은 app entry와 필요한 callback batch에 둔다.
delegate는 session이 retain하고 teardown 시 연결을 끊는다.
`stop:`과 wake event를 조합해 event loop가 반환하도록 하되 앱 종료 정책을
last-window-close와 혼합하지 않는다. reopen/opened는 native delegate에서만
trusted event로 발생시키며 guest emit으로 위조할 수 없게 한다.

## 창 상태·DPI·입력

| 분야 | 알고리즘 / 보장 |
| --- | --- |
| DPI | logical/physical 단위를 다른 타입으로 유지. scale 변경 시 client와 outer bounds를 구분해 재계산 |
| rounding | 새 DPI 계약에서 반올림과 signed 위치·크기 범위를 명시하고 fixture로 고정; double을 무조건 int truncation하지 않음 |
| monitor | primary/current/work area를 구분. 음수 좌표, monitor 제거, DPI 전환을 처리 |
| normal bounds | maximize/minimize 이벤트 중 임시 bounds를 저장하지 않음. GTK state가 안정된 event batch 끝에서 캡처 |
| fullscreen | 이전 decoration, bounds, maximize 상태를 별도 저장하고 restore를 멱등화 |
| focus | parent minimized일 때 초기 WebView focus 실패를 창 생성 실패로 승격하지 않음; 명시적 focus 호출은 오류 전달 |
| close | preventable close와 강제 destroy를 분리. 마지막 창을 닫아도 tray-only app의 loop 유지 정책 적용 |
| keyboard | physical code / logical key / text / modifier를 분리. accelerator는 IME text와 충돌하지 않도록 OS 경로 사용 |
| IME | Win32 composition, GTK IM context, AppKit text input의 기존 toolkit 경로를 보존; WM_KEYDOWN만으로 text 구성 금지 |
| drag/drop | native payload의 borrow 기간 안에 복사. file URI와 path decode를 혼용하지 않음 |
| child bounds | 부모 client bounds 안의 logical rect와 native pixel rect 구분. reparent 후 owner와 resize subscription을 함께 변경 |

상태 getter는 “마지막 요청 값”과 “OS가 실제 적용한 값”을 구분한다.
Wayland에서 unsupported한 위치 설정을 캐시만 수정하고 성공으로 반환하지 않는다.
과거 frontend의 플랫폼 no-op 관행은 승계하지 않는다. capability query 또는
명시적 Unsupported 결과로 요청이 실제 적용됐는지 드러낸다.

### 초기 focus와 focusability 계약

`Enabled`와 `Focusable`는 독립적인 정책이다. 아래 계약의 플랫폼별 검증 범위는
기능 대체 목록에서 따로 관리하며, 계약 설명 자체를 검증 완료로 계산하지 않는다.

- `WindowOptions.InitiallyFocused`의 기본값은 `true`로 두고, top-level 활성화와
  primary WebView 진입을 한 번 요청한다. 숨김·최소화·비활성 입력·focus 불가 상태에서는
  요청하지 않는다. 초기 요청은 best effort이며 load, navigation, show 또는 reparent
  이후에 재시도하지 않는다. 명시적 focus 호출은 정책 거부와 native 오류를 전달한다.
- 독립적인 `Focusable` 정책, capability와 변경 API를 제공한다. 요청한 native focus
  정책과 실제 `Focused` 관찰값을 구분한다. `Focusable=false`는 새 focus 획득을
  제한하는 정책이며 입력 비활성화, 이미 focus된 창의 강제 blur, IPC 권한 경계가 아니다.
  다시 허용해도 자동으로 focus하지 않는다.
  여기서 focus는 OS 창 활성화와 native keyboard focus 획득을 뜻한다. DOM의
  `activeElement`·`document.hasFocus()`와 engine focus 이벤트 억제를 보장하지 않는다.
  WebView2는 pointer를 처리하며 renderer logical focus를 보고할 수 있으므로, 실제
  foreground·native keyboard target·키 입력 전달을 별도로 검증한다.
- child 생성의 `InitiallyFocused` 기본값은 `false`다. 명시적으로 요청한 경우에도
  현재 부모가 이미 활성화되어 있고 focus 가능한 경우에만 child 대상으로 진입한다.
  child 생성이나 reparent가 부모 또는 목적지 창을 활성화하지 않는다.

Win32는 HWND 생성 전부터 `WS_EX_NOACTIVATE`와 최초 표시 방식을 적용한다.
maximize/restore를 포함한 중간 표시 경로가 먼저 활성화하지 않도록 하며,
style 변경은 owner·taskbar·appearance 비트를 보존한다. 이 style의 taskbar 영향도
별도 확인한다. 창·WebView의 명시적 focus, composition mouse/pointer 입력과 UIA
focus 경로는 같은 top-level 정책을 확인한다. native focus callback은 실제 변화를
보고하며 요청 성공을 가정한 이벤트를 만들지 않는다.
Windows adapter는 자신이 소유한 UI thread의 CBT hook으로 OS focus 획득을 제한한다.
다른 thread나 미소유 HWND를 변경하지 않으며, 이미 focus된 정확한 WebView subtree의
입력을 유지한다. pointer 처리는 계속 전달하며 DOM blur나 synthetic focus 이벤트로
정책을 흉내 내지 않는다. 비활성 maximize 및 초기 hidden-minimized 조합은 native
변경 전에 명시적으로 거부한다.

GTK는 mapping 전에 `accept-focus`와 `focus-on-map`을 구분해 적용하고, AppKit은
입력 enabled와 key-window eligibility를 분리한다. GTK compositor의 활성화 거부와
AppKit의 실제 key 상태를 요청값으로 덮어쓰지 않는다. 각 adapter는 지원하지 않는
nondefault 옵션을 native 변경 전에 명시적으로 거부한다.

AppKit의 명시적 창 focus 요청은 활성화·key-window 요청 직후의 같은 UI turn에서
성공을 가정하지 않는다. 실제 활성화 또는 key-window 변경 통지를 받은 뒤 현재
창의 visible/enabled/focusable 상태와 호출자의 권한을 다시 확인하고 WKWebView에
진입한다. 요청은 한 번만 보내며 최대 5초 안에 완료하거나 실패한다. 원래 요청자의
document lifetime 종료는 해당 획득을 취소한다. 진행 중인 요청에 합류한 다른
호출자의 lifetime 종료는 그 호출자의 대기만 취소한다. 창 닫기·종료와 늦은 통지가
새 요청을 잘못 완료하거나 취소하지 않도록 정확한 요청 identity를 유지한다.

focus 변경과 최초 요청은 기존 UI admission, document·owner generation 및 native
operation lifetime 검사를 따른다. 비동기 생성 완료와 재진입 callback 뒤에는
close·stop·현재 owner를 다시 확인한다. guest 생성 옵션과 focusability 변경도
기존 capability 및 정확한 대상 ownership 검사를 거친다.

검증은 managed와 NativeAOT에서 두 소유 창 사이의 비활성 생성, 지연된 WebView 준비,
최소화·최대화·숨김, enabled와 focusability의 독립성, child 기본값과 명시적 요청,
reparent·navigation·close·stop 경합을 포함한다. 실제 native focus 이벤트와 상태를
관찰하며, 이 검증만으로 물리 IME나 OS pointer ingress를 통과했다고 기록하지 않는다.

## 검증 항목

worker enqueue/stop race, reentrant callback, callback 중 창 폐기, startup rollback,
메뉴 tracking 중 dispatch, WM_QUIT/GetMessage 오류, shutdown 이후 callback 0건을
각각 확인한다. DPI/IME/drag/drop/multi-monitor·native Wayland·AppKit reopen은
실제 해당 OS의 interactive 검증이 필요하다.
작은 메시지 루프 POC나 HWND 생성만으로 이 표 전체를 완료 처리하지 않는다.
