# Wayland 창 이동과 트레이 메뉴

| 요청 | 네이티브 Wayland에서의 동작 |
| --- | --- |
| 소유 창을 2번 워크스페이스로 이동 | Sway 전용 .NET API에서 단일 창을 확인한 후 이동 |
| 모든 워크스페이스에 표시 | `WindowInteractionCapabilities.Workspaces` 미제공, `SetVisibleOnAllWorkspacesAsync` 거부 |
| 특정 화면 좌표에 트레이 메뉴 열기 | `Menus.Popup`에 전역 좌표를 지정하면 `NotSupportedException` |
| 트레이에 메뉴 연결 | Ayatana AppIndicator를 통해 패널에 메뉴 제공. 표시 위치와 입력은 패널이 결정 |

## Sway에서 창 옮기기

`NetWiv.Desktop.Linux`에서 앱 생성에 사용한 `LinuxDesktopBackend`와 화면에 표시된
`DesktopWindow`를 사용합니다. 창이 매핑되고 Sway의 창 목록에 나타난 다음 호출합니다.

```csharp
await backend.MoveToSwayWorkspaceAsync(window.Host, 2, cancellationToken);
```

이 메서드는 [Sway IPC](https://github.com/swaywm/sway/blob/master/sway/sway-ipc.7.scd)를
Unix 소켓으로 직접 호출합니다. 앱에서 `swaymsg`를 실행하거나 프런트엔드에 명령 문자열을
노출하지 않습니다. 번호는 양의 정수입니다. 이미 대상 번호에 있으면 이동 명령 없이 반환합니다.
[번호가 같은 워크스페이스](https://github.com/swaywm/sway/blob/master/sway/sway.5.scd#L300)가
있으면 해당 공간을 사용하며 화면 전환 명령은 보내지 않습니다.

1. `SWAYSOCK`이 절대 경로이고 GTK가 네이티브 Wayland를 사용해야 합니다.
   [SO_PEERCRED](https://man7.org/linux/man-pages/man7/unix.7.html)로 디스플레이와 IPC
   소켓의 상대 프로세스가 같은지 확인한 후 `GET_VERSION`에서 Sway를 확인합니다.
2. 이 백엔드에 살아 있는 창이 하나이고 해당 창이 매핑돼 있어야 합니다. 다른 GTK 최상위 창이
   매핑돼 있거나 Sway의 일반 창과 부동 창 중 같은 PID인 창이 여러 개면 거부합니다.
   대상의 `xdg_shell`, 창 제목, 컨테이너 ID, 워크스페이스 번호도 확인합니다.
3. GTK에서 소유권을 재확인하고 [컨테이너 ID와 PID](https://github.com/swaywm/sway/blob/master/sway/sway.5.scd#L681-L690)를
   함께 지정해 이동합니다. 제목과 포커스는 명령의 선택 조건으로 쓰지 않습니다.
   명령이 성공해도 다시 조회한 창과 워크스페이스 번호가 일치해야 완료됩니다.

번호가 잘못되면 `ArgumentOutOfRangeException`, 이미 닫혔거나 다른 백엔드의 창이면
`ArgumentException`, 지원 환경이 아니면 `NotSupportedException`이 발생합니다.
숨김·중복·미확인 상태는 `InvalidOperationException`으로 거부합니다.
취소 토큰은 명령 전송 전까지 확인합니다. IPC 통신 제한 시간은 5초입니다.
소켓 오류나 시간 초과가 명령 전송 뒤에 발생하면 이동이 이미 적용됐을 수 있습니다.
구현은 [SwayWorkspace.cs](../src/NetWiv.Desktop.Linux/SwayWorkspace.cs)에 있습니다.

## 패널 메뉴 연결

GTK UI 디스패처에서 `LinuxDesktopServices`와 `PixelBuffer`를 사용합니다.
`tray`는 앱이 보관하고 사용이 끝나면 같은 디스패처에서 폐기합니다.

```csharp
if (services.SupportedCapabilities.Tray)
{
    var menu = services.Menus.CreateMenu();
    var open = services.Menus.CreateItem(new() { Text = "열기" });
    menu.SetItems(open);
    services.Menus.Activated += item =>
    {
        if (ReferenceEquals(item, open)) OpenMainWindow();
    };
    tray = services.CreateTrayIcon(new() { Icon = pixels, Menu = menu });
}
```

[StatusNotifierItem](https://wiki.freedesktop.org/Specifications/StatusNotifierItem/StatusNotifierItem/#contextmenu)의
좌표는 메뉴 표시에 참고하는 값입니다. 패널이 트레이 아이콘의 실제 경계를 앱에 제공할 의무는 없습니다.
[AppIndicator](https://github.com/AyatanaIndicators/libayatana-appindicator/blob/main/src/app-indicator.h)는
메뉴를 패널에 제공하므로 `tray.GetRectangle()`과 원시 클릭 이벤트 등록을 지원하지 않습니다.
패널에서 메뉴를 열려면 StatusNotifier와 D-Bus 메뉴를 처리하는 호스트가 필요합니다.

앱 창에서 `Menus.Popup(menu, (INativeWindowHandle)window.Host)`를 사용하면
[GTK가 부모 창 안의 포인터 위치를 기준으로 팝업을 배치](https://docs.gtk.org/gtk3/method.Menu.popup_at_rect.html)합니다.
[Wayland의 팝업 기준점](https://github.com/wayland-mirror/wayland-protocols/blob/main/stable/xdg-shell/xdg-shell.xml#L147-L160)은
부모 창에 속합니다. [GTK3 Wayland의 루트 좌표](https://github.com/GNOME/gtk/blob/gtk-3-24/gdk/wayland/gdkwindow-wayland.c#L3607-L3626)로
다른 프로세스의 트레이 아이콘 위치를 알아낼 수 없습니다. 따라서 전역 좌표는 그대로 거부합니다.

## 다른 컴포지터에서의 경계

- [ext-workspace-v1](https://github.com/wayland-mirror/wayland-protocols/blob/main/staging/ext-workspace/ext-workspace-v1.xml#L341-L365)의
  `activate`는 공간 전환을, `assign`은 공간을 그룹에 배정하는 동작을 뜻합니다. 특정 창 이동 요청은 없습니다.
  [GTK3의 move_to_desktop](https://docs.gtk.org/gdk3-x11/method.X11Window.move_to_desktop.html)은 X11 전용입니다.
- [GNOME Mutter](https://mutter.gnome.org/meta/method.Window.change_workspace_by_index.html)는 셸 측
  `Meta.Window`를 요구합니다. GNOME Shell에서 창 메뉴를 통해 이동할 수 있습니다.
- [KDE Plasma](https://github.com/KDE/plasma-wayland-protocols/blob/master/src/protocols/plasma-window-management.xml#L276-L315)는
  가상 데스크톱 참여와 해제를 별도로 요청합니다. GTK 창을 해당 객체에 매핑해야 하고
  [KWin의 접근 제한](https://github.com/KDE/kwin/blob/master/src/wayland_server.cpp#L128-L158)도 적용됩니다.
  고정 배치가 필요하면 KWin 창 규칙을 사용할 수 있습니다.
- [wlroots 외부 창 제어](https://github.com/swaywm/wlr-protocols/blob/master/unstable/wlr-foreign-toplevel-management-unstable-v1.xml)에는
  워크스페이스 지정이 없습니다. [layer-shell](https://github.com/swaywm/wlr-protocols/blob/master/unstable/wlr-layer-shell-unstable-v1.xml#L122-L177)은
  출력 가장자리에 패널을 붙이는 용도이며 트레이 아이콘의 경계를 알려주지 않습니다.
  Sway IPC 지원은 다른 wlroots 기반 컴포지터로 확대되지 않습니다.

## 검증 방법

격리된 Sway 세션에서 빈 StatusNotifier 패널과 `swaymsg`를 준비하고
`GDK_BACKEND=wayland`로 [Linux 서비스 검사](../tests/NetWiv.Desktop.Linux.Services.Tests/SwayPlacementChecks.cs)를
실행합니다. `--sway-placement`는 실제 워크스페이스 이동과 복귀를 `swaymsg`로 독립 확인하고,
잘못된 소켓·숨김·닫힘·중복 창 거부, 전역 좌표 거부, 등록된 메뉴의 D-Bus 활성화를 검사합니다.
`--sway-placement --input`은 D-Bus 이벤트 직접 호출을 생략합니다. Waybar에서 준비 문구가
출력되면 생성된 빨간 아이콘을 우클릭하고 `Owned Wayland command`를 선택합니다.
앱 콜백이 실행돼야 통과합니다.
