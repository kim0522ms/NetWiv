# 창과 메뉴의 플랫폼별 지원 범위

앱은 실행 중인 창의 `GetCapabilitiesAsync()`, `GetInteractionCapabilitiesAsync()`와
메뉴의 `SupportedActions`를 조회한다. 운영체제 이름만으로 기능을 켜면 Linux에서
X11과 Wayland를 구분하지 못한다. [GTK 통합 가이드](desktop-linux-integration.md)에
제목 표시줄, 블러, 앱 진행률과 트레이 선택 방법이 있다.

## 창과 메뉴

- Windows와 X11의 `MenuAction.BringAllToFront`는 같은 데스크톱 디스패처에 등록된
  앱의 최상위 창만 앞으로 올린다. 숨긴 창과 최소화한 창은 그대로 둔다. 창 메뉴에서
  호출하면 그 창을 마지막에 올린다. 실제 순서는 운영체제의 최상위 창 정책과 창
  관리자에 달려 있다. 앱 메뉴와 트레이 메뉴에서도 사용할 수 있다.
- Windows와 GTK는 `Hide`로 해당 창만 숨긴다. `HideOthers`, `ShowAll`, `Services`는
  지원 목록에서 빠지며 메뉴 항목 생성 시 거부된다. [Win32 창 열거](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-enumwindows)나
  [X11 창 목록](https://specifications.freedesktop.org/wm-spec/latest/ar01s03.html)에는
  다른 앱의 창까지 포함된다. 두 방식 모두 다른 앱이 이미 숨겨 놓은 창의 복원 의도를
  알 수 없다. 다른 앱의 창을 조작하지 않는다. [AppKit 서비스 메뉴](https://developer.apple.com/documentation/appkit/nsapplication/servicesmenu)는
  macOS 전용이다. Windows와 Linux에서 파일 하나를 열 앱을 고르려면 .NET 호스트가
  [`IOpenWithDialog.ShowOpenWithDialogAsync`](../src/NetWiv.Desktop.Services/README.md)를
  사용한다. 사용자가 선택을 취소해도 정상 반환하므로 파일이 열렸다고 단정하지 않는다.
- macOS의 `MacDesktopServices.SetDockProgress(TaskbarProgress)`는 앱의 Dock 아이콘
  하나를 갱신한다. 창별 진행률, 커서 가두기와 앱이 모서리를 지정해 시작하는 크기
  조절은 지원하지 않는다. 사용자는 기본 창 테두리로 크기를 조절할 수 있다.

## 네이티브 Wayland

| 요청 | 현재 동작 | 앱에서 사용할 대안 |
| --- | --- | --- |
| 전역 이동, 중앙 배치, 항상 위 | `Position`, `AlwaysOnTop` 없음. `WindowPositioner`도 전역 좌표가 없으면 거부한다. | 창 크기와 상태를 복원하고 위치는 컴포지터에 맡긴다. |
| 포커스 정책 변경 | `Focusable` 없음. `Focusable=false`, `InitiallyFocused=false`, 실행 중 정책 변경을 거부한다. | 기본 정책에서 `FocusAsync()`로 요청한다. |
| 커서 이동, 동기 가두기, 창 주의 요청 | `CursorPosition`, `CursorGrab`, `Attention` 없음. 해당 요청을 거부한다. | 가두기는 아래의 비동기 요청을 사용한다. 주의 요청은 앱 내 알림으로 대체한다. |
| 모든 작업 공간에 표시, 앱 창 일괄 올리기 | `Workspaces`, `BringAllToFront` 없음. | 사용자에게 데스크톱의 창 관리 기능을 안내한다. |
| 전역 팝업 좌표 | 명시적 전역 좌표를 거부한다. | 좌표를 생략하고 부모 창 내 포인터 위치를 사용한다. |

[ext-workspace](https://wayland.app/protocols/ext-workspace-v1)의 `assign`은 작업
공간을 그룹에 할당한다. 창을 모든 작업 공간에 고정하는 기능은
[KDE의 창 관리 확장](https://wayland.app/protocols/kde-plasma-window-management)처럼
데스크톱별 프로토콜과 권한 확인이 필요하다. Sway에서 소유 창 하나를 확실히
식별할 때는 .NET 호스트가 [번호로 지정한 작업 공간에 창을 이동](desktop-wayland-placement.ko.md)할 수 있다.
[xdg-shell](https://wayland.app/protocols/xdg-shell)의 팝업 기준점은 부모 표면에
상대적이다. Wayland 트레이는 전역 좌표 지정을 거부하며 패널에 연결한 메뉴를 사용한다.

### 비동기 커서 가두기

세션 시작 후 `IDesktopBackend.SupportsCursorConfinement`로 컴포지터의
[포인터 제약 프로토콜](https://wayland.app/protocols/pointer-constraints-unstable-v1)
지원 여부를 확인한다. 지원하지 않는 환경에서 `EnableCursorConfinement = true`로
창을 열면 `NotSupportedException`이 발생한다. X11은 기존 `SetCursorGrabAsync`를 사용한다.

```csharp
var window = await session.CreateWindowAsync(new WindowOptions {
    Id = "canvas", EnableCursorConfinement = true
});
var capabilities = await window.GetInteractionCapabilitiesAsync();
if (capabilities.HasFlag(WindowInteractionCapabilities.CursorConfinementRequest))
{
    await using var request = await window.RequestCursorConfinementAsync(lifetime);
    if (await request.Activation)
        await request.Completion;
}
```

`lifetime`은 앱이 입력 모드를 종료할 때 취소하는 토큰이다. 표시된 최상위 창의
입력 영역에 대해 하나의 요청만 유지할 수 있다. 기본 좌석에 포인터가 없으면
창의 지원 목록에서 빠진다. 숨긴 창이나 같은 창의 중복 요청은
`InvalidOperationException`으로 거부된다.

- `Pending` 동안 컴포지터의 응답을 기다린다. 포인터가 창에 들어오거나 사용자가
  클릭해야 할 수 있고, 활성화가 보장되지 않으므로 취소 경로를 둔다.
- `Active`는 컴포지터가 `confined`를 보냈을 때 시작한다. 이때 `Activation` 결과가
  `true`가 된다. 활성화 전에 해제하면 `false`가 된다.
- `Released`는 최종 상태다. `DisposeAsync`, 토큰 취소, 포커스 상실, 창 숨김·닫기,
  컴포지터의 해제나 프로토콜 제거 시 네이티브 요청을 해제하고 `Completion`을
  완료한다. 창을 다시 표시하면 새로 요청한다.

동일한 좌석과 표면에서 포인터 잠금과 가두기가 겹치면 프로토콜 오류가 발생한다.
옵션을 켠 창에서는 생성부터 종료까지 기본·자식 WebView 모두
[WebKit의 자바스크립트 포인터 잠금 요청](https://webkitgtk.org/reference/webkit2gtk/2.42.0/class.PointerLockPermissionRequest.html)을
거부한다. 일반 창의 기본 동작은 유지한다. 두 정책이 다른 창 사이에서 기존
WebView를 이동할 수 없다. 프런트엔드 사용 시 [별도 권한](../src/NetWiv.Desktop.Bindings/README.md)이 필요하다.

[프런트엔드 SDK](../packages/desktop-api/README.md#wayland-cursor-confinement)에서는
호스트가 허용한 창에 한해 `api.window().requestCursorConfinement()`를 호출한다.
`desktop.window.interactionCapabilities`와 `desktop.window.cursorConfinement` 권한은
별도로 부여한다. 기존 `desktop.window.cursorGrab` 권한은 이 요청을 허용하지 않는다.
구독을 중단하면 해당 문서의 요청도 해제한다.

## Linux 트레이 입력

[StatusNotifierItem](https://specifications.freedesktop.org/status-notifier-item/latest/status-notifier-item.html)은
활성화, 보조 활성화, 컨텍스트 메뉴와 스크롤 요청을 전달한다. 입력 장치의 종류나
연속적인 포인터 이동을 알 수 없다. X11의 선택형 [`CreateX11TrayIcon`](desktop-linux-integration.md)은
아이콘을 소유한 GTK 플러그에 입력을 연결한다. `PointerTracking`이 켜지면 아이콘 위의
진입·이동·이탈 이벤트를 제공한다. `KeyboardActivation`이 켜지고
[XEmbed 패널](https://specifications.freedesktop.org/xembed/latest-single/)이
아이콘에 포커스를 전달하면 Enter·Space 활성화와 메뉴 키 요청을 마우스 입력과 구분한다.

## 확인 방법

- Windows에서 `NetWiv.Desktop.Windows.Smoke --edit-menu`로 창 사이의 순서와
  숨긴 창 보존, 앱 메뉴의 상속과 분리, 전체 화면 전환을 확인한다.
- Linux에서 `NetWiv.Desktop.Linux.Smoke --appearance`를 X11과 Wayland로 각각
  실행한다. Wayland에서 `--synthetic-focus-policy`로 창 생성과 실행 중 거부를 확인한다.
- `--cursor-confinement`는 미지원 환경의 거부와 지원 환경의 대기, 중복, 취소,
  해제, 창 수명을 검사한다. 포인터가 연결된 격리된 Wayland 세션에서는
  `--cursor-confinement --input`을 사용하고 입력 안내마다 표시된 창을 클릭한다.
  실제 활성화와 옵션에 따른 WebKit 포인터 잠금 차이를 검사한다.
- X11에서는 [격리된 패널 검사](../tests/NetWiv.Desktop.Linux.Services.Tests/README.md)를
  사용한다. 창 관리자가 `_NET_CLIENT_LIST_STACKING`을 제공해야 창 순서를 확인할 수 있다.
  Wayland에서는 `NetWiv.Desktop.Linux.Services.Tests --exclude-clipboard`로 메뉴 지원
  목록을 확인한다. 이 실행은 클립보드를 검증하지 않는다.
