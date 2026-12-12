# 플랫폼 서비스와 보조 Rust 의존 제거

이 문서는 기능별 **관찰한 알고리즘 → 대체 선택 → 실패·검증 조건**을 기록한다.
crate 하나마다 public NuGet package를 만들지는 않는다.
UI-affine 서비스와 background I/O 서비스를 분리하고, 기존 managed plugin 중
유용한 로직은 새 계약에 연결한다. [소스 위치](10-sources.md#support-libraries).

## Global-hotkey

0.8.0의 Windows 경로는 hidden window에 RegisterHotKey를 연결하며
MOD_NOREPEAT를 사용한다. WM_HOTKEY에서 pressed 이벤트를 만들고,
key-up은 GetAsyncKeyState를 이용한 별도 처리로 보강한다.
RegisterHotKey 자체가 released 이벤트를 제공하는 것은 아니다.

X11은 key symbol을 keycode로 변환한 뒤 root window에서 grab한다.
CapsLock/NumLock 조합도 등록해야 lock key 상태와 무관하게 작동한다.
여러 grab 중 BadAccess가 발생하면 획득한 조합을 ungrab하고 등록 충돌을 반환한다.
전용 X11 event thread와 request channel, key pressed state로 release를 구분한다.
macOS는 Carbon RegisterEventHotKey와 pressed/released event handler를 사용한다.

대체 선택:

- Windows: RegisterHotKey를 dispatcher에서 관리. 기본 API는 activation 중심이며,
  release가 필요한 API에는 별도 지원 capability를 부여한다.
  상류 polling 동작을 정확한 물리 key-up 보장으로 공개하지 않는다.
- X11: 독립 XCB 또는 Xlib 연결을 한 owner thread에 고정.
  keyboard mapping 변경 시 재등록하고 partial grab rollback을 구현한다.
- Wayland: GlobalShortcuts portal 사용. CreateSession → BindShortcuts →
  Activated/Deactivated → Session.Close 상태를 모델링한다.
  portal 부재·사용자 거절·shortcut 재매핑을 정상 결과로 표현한다.
  XWayland fallback을 native Wayland 성공으로 반환하지 않는다.
- macOS: 기존 Carbon hotkey ABI를 사용하는 좁은 adapter.
  keycode/layout 변경 및 registration conflict를 확인한다.

새 `ShortcutRegistration`은 disposable lease이며 OS가 결정한 실제 trigger와
지원 이벤트를 제공한다. 대량 등록은 새 API에서 all-or-nothing으로 정의한다.
OS가 일부만 등록했으면 rollback한다.
[GlobalShortcuts portal 사양](https://flatpak.github.io/xdg-desktop-portal/docs/doc-org.freedesktop.portal.GlobalShortcuts.html).

## Rfd와 dialog

Rfd 0.16.0은 Windows IFileDialog, macOS NSOpenPanel/NSSavePanel/NSAlert,
Linux GTK 또는 portal backend를 감싼다. 현재 NetWiv Linux는 gtk3 feature를 선택하고
자체 `dialog/linux.rs`에서 pending request와 response/cancel을 관리한다.
crate 기본 feature가 portal이라고 현재 제품도 portal이라고 판단하면 안 된다.

Windows native Show는 modal 호출이다. macOS는 parent가 있으면 sheet completion을
사용할 수 있고, GTK async 경로는 response signal을 future에 연결한다.
제품 API를 async로 만들었다고 modal native loop의 재진입 위험이 없어지지 않는다.

새 선택:

| OS | dialog 구현 | 취소 / 완료 |
| --- | --- | --- |
| Windows | generated COM IFileOpenDialog/IFileSaveDialog, TaskDialog | UI callback 밖에서 Show 시작; 취소는 dialog owner thread로 Close 요청 |
| macOS | parent sheet + completion block | cancel/parent close와 completion을 단일 request 상태로 합침 |
| Linux | GTK3 async response를 기본; sandbox integration에는 portal adapter | response signal 또는 portal Response, request Close로 취소 |

Windows에서 modal Show가 dispatcher wake를 처리하는지 POC로 확인한다.
부모 owner STA 대신 별도 STA를 선택한다면 cross-thread owner HWND와 modality,
COM ownership을 별도로 검증해야 한다. `Task.Run(() => Show())`를 일반 해법으로 쓰지 않는다.

file/folder/multiple/save 결과는 각각 typed result이고 user-dismiss는 `CancelledByUser`,
caller-token 취소는 cancellation, OS 오류는 오류로 구분한다.
selected file 접근 grant는 document/session에 묶인 capability다.
dialog success만으로 arbitrary filesystem scope를 영구 확장하지 않는다.
대기 중 navigation·parent close·app exit는 grant를 폐기하고 dialog를 닫는다.

## Arboard와 clipboard

Arboard 3.6.1은 Windows clipboard format 변환, NSPasteboard, X11 selection 및
선택적 Wayland data-control 경로를 제공한다.
Windows HTML은 CF_HTML의 byte offset과 fragment markers를 작성한다.
X11에서는 데이터가 clipboard server에 즉시 복사되는 것이 아니라 selection owner가
요청에 답한다. TARGETS negotiation, INCR chunk transfer, ownership loss,
clipboard manager handoff가 핵심이다.
Wayland data-control 초기화 실패 시 X11 fallback 경로도 존재한다.

새 선택:

- Windows: OpenClipboard/EmptyClipboard/SetClipboardData/CloseClipboard를 한 transaction으로.
  성공한 SetClipboardData의 HGLOBAL ownership은 OS에 이전한다. 실패한 handle만 직접 free.
  busy clipboard는 짧고 bounded한 비동기 retry 후 오류; UI busy-wait 금지.
- macOS: NSPasteboard의 type별 데이터; change count를 이용해 경쟁 변경을 판단.
- Linux: GTK clipboard/selection API로 X11/Wayland negotiation을 toolkit에 위임.
  owner callback 및 데이터 root를 ownership 종료까지 유지한다.

새 API의 읽기는 text/html/image content별 결과와 unsupported를 구분한다.
HTML offset은 UTF-8 byte 길이로 계산하며 UTF-16 string index를 쓰지 않는다.
이미지는 RGBA8·stride·alpha 모델을 명시하고 OS별 DIB/PNG/TIFF 변환을 경계에서 처리한다.
Wayland의 background read 제한은 API에 드러내며 data-control extension을 당연시하지 않는다.
사용자 clipboard를 실험 데이터로 읽지 않고 합성 콘텐츠로 전용 테스트를 한다.

## Notify-rust와 tauri-winrt-notification

현재 adapter는 요청을 검증한 뒤 thread를 만들어 notify-rust.show를 호출하고,
표시 오류를 버린 채 요청을 성공 처리한다. 이 동작은 새 설계에서 채택하지 않는다.
notify-rust 4.11.0은 OS별 backend를 선택하고 Windows에서는
tauri-winrt-notification 0.2.1의 XML/WinRT ToastNotificationManager 경로를 사용한다.

새 `NotificationService.SendAsync`는 OS에 제출된 결과까지 반환한다.
“제출됨”과 “사용자에게 보임/클릭됨”은 구분한다.
Windows는 앱 identity와 WinRT activation을 정적으로 binding하고 XML을 안전하게 만든다.
macOS는 UNUserNotificationCenter의 permission/request/completion 흐름을 사용한다.
Linux는 GDBus의 org.freedesktop.Notifications 또는 portal을 사용한다.

권한 거절, D-Bus service 부재, WinRT identity 실패, app shutdown 중 완료를
typed failure로 전달한다. 사용자별 화면에 실제 표시됐는지는 OS가 알려 주지 않으면
추측하지 않는다. 다른 앱의 AUMID를 기본값으로 차용하지 않는다.
notification action은 새 document와 자동 연결하지 않으며 session이 정책적으로 처리한다.

## Window-vibrancy와 시각 효과

0.6.0은 Windows blur/acrylic/mica 관련 DWM/기타 API와
macOS NSVisualEffectView를 감싼다. 일부 Windows 효과는 undocumented API를 사용하고
상류 문서 자체가 OS build별 resize/drag 성능 문제를 명시한다.

새 설계는 documented DWM system backdrop 지원을 우선한다.
효과를 `BackdropPreference`와 `AppliedBackdrop`으로 나누고
unsupported fallback을 caller가 선택하게 한다.
undocumented composition API에 의존하는 blur variant를 이름만 같게 복제하지 않는다.
macOS는 visual effect view를 content 뒤에 배치하고 material/state/blending을
AppKit availability에 따라 적용한다.
Linux compositor blur는 portable desktop contract로 제공하지 않는다.

## Image / paths / raw handles / build helper

### 이미지

image crate는 PNG/ICO decode 후 width·height·RGBA를 native icon으로 변환한다.
공통 `PixelBuffer`는 RGBA8 straight alpha, row-major, checked dimensions/length로 정의한다.
OS별 premultiplication, BGRA, stride, vertical orientation은 adapter에서 변환한다.
decode는 Windows WIC, macOS ImageIO, Linux GdkPixbuf를 우선 사용한다.
지원 포맷은 PNG/ICO로 제한해서 공통 계약을 만든다.

PNG palette/16-bit·alpha, ICO의 BMP/PNG frame, 고해상도 frame 선택, malformed length,
decompression bomb를 합성 fixture로 확인한다. OS decoder 차이를 자동으로 동일하다고
보지 않는다. 정확한 cross-OS pixel identity가 제품 요구가 되면 검증된 managed
decoder를 별도 평가하지만 직접 PNG decoder를 새로 작성하지 않는다.

### 경로

dirs/tauri path enum 숫자는 제거한다. `AppDirectories`는 Config/Data/Cache/Runtime/
Resources를 typed 값으로 제공한다. Windows known-folder, macOS Foundation search path,
Linux XDG base directory를 사용한다.
LocalData와 app-specific data를 혼합하지 않는다. macOS .app Resources는
executable directory와 구분한다. 앱 identity로 만든 새 위치만 사용하고 구형 경로 fallback은 없다.

### raw-window-handle·binding helper

Rust의 raw-window-handle enum은 플랫폼 통합을 위해 필요했으나 새 public API로
옮길 이유가 없다. native handle escape hatch는 OS별 typed borrowed lease에 한정한다.
수명 밖 보관, 다른 thread 사용, native object 직접 파괴는 계약 위반으로 명시한다.
webview2-com macros와 objc2/GTK Rust codegen은 정적 interop 생성으로 대체한다.
embed-resource의 manifest/DPI/common-controls/icon/version 설정은 MSBuild 산출물에 포함한다.

## 이미 managed인 ancillary 기능

아래는 모두 새로 포팅할 대상이 아니다. 현재 `src/NetWiv.Plugin.*`를 읽어
플랫폼 경계만 새 서비스에 연결하고, 구형 guest command DTO는 폐기한다.

| 그룹 | 유지할 알고리즘 / 재설계 점 |
| --- | --- |
| Fs, PersistedScope | canonical path·scope·watcher ownership; grant를 새 capability에 연결 |
| Http, Upload, Websocket | HttpClient/stream/cancellation; redirect마다 destination policy, backpressure |
| Store | snapshot load와 serialized mutation; atomic replace 및 flush 의미를 명시 |
| Sql | SQLite C ABI, transaction·migration; DB를 UI thread에서 실행하지 않음 |
| Shell, Process, Opener | ProcessStartInfo.ArgumentList, process lifetime, allowlist; shell string interpolation 금지 |
| Autostart, DeepLink, SingleInstance | OS registration과 instance coordination; app identity 및 owner teardown |
| WindowState, Positioner | normal bounds·work area·scale 계산; 새로운 window typed service 사용 |
| Log, Os, Cli | .NET logging/context/argument model; Rust enum·string debug 표현 제거 |
| Localhost | 명시적으로 선택한 용도만 유지; 기본 WebView transport로 강제하지 않음 |

특정 기능이 존재한다고 모든 OS·NativeAOT 조합을 지원한다고 선언하지 않는다.
선택한 plugin의 managed/AOT execution, 실제 OS permission 및 UI 경로를 별도로 검증한다.
