# Muda와 Tray-icon: 객체 graph 및 셸 통합

대상: Muda 0.20.0, Tray-icon 0.25.1.
[소스 위치](10-sources.md#menus-and-tray).

## Muda 소스 관찰

Muda는 순수한 트리가 아니다. 논리 menu item 하나가 여러 메뉴·창에 부착될 수 있다.
Windows 구현의 `ParentMenu`, `AcceleratorTableRef`, `MenuChild`는 이 관계를 저장한다.
`MenuChild::set_text/set_checked/set_enabled`는 각 parent의 native 항목을 갱신한다.
menu bar와 popup representation도 구분한다.

accelerator table은 root별 `id -> ACCEL` map을 가진다. 추가·삭제·변경 시
CreateAcceleratorTable로 다시 만들고 이전 handle을 해제한다.
subtree를 attach/detach할 때 root membership을 하위 항목에 재귀 반영한다.
detach는 다른 parent에서 사용하는 accelerator까지 없애면 안 된다.
Drop은 window attachment, child membership, parent 목록 및 handle을 순서대로 정리한다.

GTK는 GtkMenu/GtkMenuItem과 accelerator group을 사용하고,
macOS는 NSMenu/NSMenuItem·target/action 및 predefined selector를 사용한다.
각 toolkit의 item parenting 제약 때문에 하나의 native pointer를 모든 attachment가
공유할 수 있다고 가정하면 안 된다.
`state_cell.rs`는 일반 모드에서 Rc/RefCell 기반 shared logical state를 제공한다.
snapshot feature의 Arc/Mutex 경로는 현재 GTK3 사용 경로와 구분한다.

현행 NetWiv `resources.rs`는 menu/tray/image를 한 RID table에서 관리하고,
lookup으로 생긴 alias와 native object의 lifetime을 분리한다.
`menu_accelerators.rs`, `runtime/menus.rs`는 WebView focus와 menu accelerator를
연결한다. menu item을 모두 닫아도 OS 부착이 남는 경우를 고려해야 한다.

## 새 메뉴 모델

```text
MenuNode(id, kind, text, enabled, checked, icon, shortcut)
  -> 여러 MenuAttachment(parent, root, native representation)
  -> root별 AcceleratorIndex
  -> activation -> node ID + owning session -> managed event
```

Rust의 refcount container를 C# class마다 재현하지 않는다.
단일 UI owner가 graph와 attachment를 변경하고 managed reference와 명시적 lease를 사용한다.
public 객체는 `Menu`, `MenuItem`, `CheckMenuItem`, `Submenu` 같은 타입으로 표현한다.
JSON의 `kind` 문자열과 unsafe downcast를 내부 API까지 전달하지 않는다.

삽입 알고리즘:

1. 같은 session인지, node kind가 허용되는지, parent cycle이 생기지 않는지 검증.
2. 영향받는 attachment/root 집합 계산.
3. 필요한 OS item과 accelerator 변경을 준비.
4. OS 적용이 성공하면 logical graph와 membership을 commit.
5. 중간 실패는 신규 native representation을 폐기하고 원래 graph 유지.

root membership은 단순 bool이 아니라 경로의 개수 또는 attachment별 관계로 표현한다.
공유 subtree를 두 번 붙인 뒤 한 번 떼어도 나머지 shortcut이 살아 있어야 한다.
root별 shortcut index는 lookup O(1)을 목표로 하고, 재구성 비용은 O(root의 accelerator 수).
bulk menu update는 한 transaction으로 묶어 root별 table을 한 번만 재생성한다.
이 최적화는 callback/OS 재진입 중 half-updated table을 노출하지 않는 방식으로 한다.

## 단축키·표시 문자열·기본 메뉴

- menu accelerator와 system global shortcut을 같은 서비스로 합치지 않는다.
- `Shortcut` 타입은 physical/logical key 선택과 modifiers를 명시하고,
  platform-primary modifier를 OS별로 해석한다.
- Windows WM_COMMAND의 ID 폭을 고려해 OS command ID를 guest/resource ID와 분리한다.
  allocator exhaustion·중복을 검사하고 live command에 ID를 재발급하지 않는다.
- text mnemonic의 `&`, GTK의 `_`, macOS title 처리와 accelerator 표시문자열을 분리한다.
  문자열 replace 한 번으로 모든 플랫폼을 같게 만들지 않는다.
- macOS Edit/Window/Help 메뉴는 native responder chain selector를 연결한다.
  webview에서 copy/paste를 재구현하는 guest script로 대체하지 않는다.
- disabled/checked 변경은 모든 attachment에서 관찰되어야 한다.
  activation callback 중 제거는 현재 event의 stable ID를 복사한 후 처리한다.

### 기본 역할과 About 수명

[채택한 adapter](../../native/netwiv-native/src/resources/menus.rs)는 About 메타데이터와
macOS의 Fullscreen·Services·BringAllToFront를 노출한다.
[새 공유 메뉴 계약](../../src/NetWiv.Desktop.Services/Menus.cs)은 이 역할들을
명시적으로 구분한다. enum의 존재와 각 플랫폼의 실행 지원은 별개이며,
지원 목록에 없는 역할은 native graph를 변경하기 전에 거부한다.

[AboutMetadata](../../src/NetWiv.Desktop.Services/AboutMetadata.cs)는 제한된 plain text,
방어적으로 복사한 Authors와 불변 RGBA icon을 보유한다. guest는 자기 문서의
opaque image token만 전달할 수 있다. HTML/RTF, 임의 native handle과 파일 경로를
받지 않는다. Windows TaskDialog와 GTK AboutDialog는 소유 부모 및 서비스 종료에
연결한다. AppKit은 정확한 패널 식별자와 종료 완료를 얻을 수 없는 process 기본
About 패널 대신, 공개 API로 만든 소유 NSPanel을 사용한다.

열린 popup은 mutable MenuNode의 현재 상태가 아니라 불변 snapshot을 보유한다.
About 선택 시 popup lease가 끝나기 전에 선택된 metadata의 별도 lease를 확보한다.
동일 node의 icon을 A에서 B로 바꿔도 native panel이 A를 보유하는 동안 둘 다 해당
root의 예산에 포함한다. graph 교체는 이전 root까지 추적하며, 다른 resource의
root를 한 서비스 전체 집합으로 합치지 않는다. guest resource close도 native
cleanup task가 끝날 때까지 pending byte charge를 유지한다. 단순 취소 요청이나
작업의 조기 완료를 실제 icon/dialog 해제로 취급하지 않는다.

Services 메뉴는 OS가 채우는 application 통합 객체다. AppKit의 `servicesMenu`
setter가 교체·해제 요청을 그대로 적용한다고 가정하지 않고 실제 getter를 확인한다.
프로세스 수명의 plain NSMenu 하나를 등록하고, 선택된 main-menu 항목만 이를 빌려
부착하는 방식으로 교체에 의존하지 않는다. 이 객체는 문서, managed callback,
사용자 icon이나 논리 MenuNode를 보유하지 않는다. 준비 단계의 항목은 빈 placeholder로
두고 commit에서만 기존 supermenu를 분리한 뒤 새 위치로 이동하며, 실패하면 이전
부착을 복원한다. 외부에서 먼저 등록한 Services slot은 빼앗지 않는다. 마지막
NetWiv 부착을 제거해도 OS 등록 객체는 프로세스 종료까지 남는 것이 이 설계의
명시적 수명이다. 플랫폼별 구현·실행 판정은 [고정 기능 목록](../desktop-replacement-coverage.md)에
별도로 유지한다.

Windows 편집 역할은 현재 지원 목록에서 제외한다. 메뉴의 실제 대상과 현재 소유
창을 검증하지 않은 전역 키 주입으로 대체하지 않는다. Windows EDIT/RichEdit의
문서화된 편집 메시지가 WebView2의 편집 계약을 뜻하지도 않는다.
GTK에서는 [채택한 Cargo 설정](../../native/netwiv-native/Cargo.toml)이 Muda의 기본
feature를 끄고 `gtk3`만 선택하므로, upstream의 선택적 `libxdo` 경로와 실제 baseline을
혼동하지 않는다. 새 GTK 구현의 WebKit 편집 명령도 해당 capability와 실제 대상에서
검증한다. 역할 이름의 존재, enabled 표시, 실제 편집 결과를 각각 확인해야 한다.

## Tray-icon 소스 관찰

### Windows

숨은 window와 Shell_NotifyIcon을 사용한다. 추가·수정·삭제에 NIM_ADD/MODIFY/DELETE를
사용하고 taskbar 재생성 메시지를 수신한다. 별도 메시지로 tooltip/icon/menu를 갱신하며
mouse button/move, double-click, leave timer를 이벤트로 바꾼다.
popup menu는 foreground 및 focus 동작을 함께 처리해야 정상적으로 닫힌다.

### macOS

NSStatusBar의 status item, button, retained target/view를 조립한다.
left/right click의 menu 표시 여부와 tracking area를 관리한다.
icon template 모드·title·tooltip 및 status item visibility가 각각 다르다.
창 좌표를 screen rect로 바꾸는 계산도 포함한다.

### Linux

현재 선택 feature는 libappindicator다. RGBA icon을 PNG 파일로 만들고,
counter가 포함된 새 경로를 지정하여 icon cache를 갱신한다.
visible은 indicator Active/Passive 상태다. tooltip은 이 경로에서 no-op이며
rect는 None이다. menu를 None으로 설정해도 이전 native menu가 제거되는 구조가 아니다.
crate에 ksni 구현도 있지만 NetWiv의 선택 경로와 혼동하면 안 된다.

## .NET tray 설계

| 플랫폼 | 선택 | 주의할 수명 / 실패 |
| --- | --- | --- |
| Windows | hidden top-level HWND + Shell_NotifyIconW | shell 재시작 후 재등록, callback message·icon handle lifetime |
| macOS | NSStatusItem + target/action | status bar retention, target cycle, main thread teardown |
| Linux | Ayatana AppIndicator C ABI를 초기 구현으로 사용 | tray host 존재 여부, image file cleanup, menu 제한 |

Linux에서 자체 StatusNotifierItem + DBusMenu를 구현하는 대안은 장기적으로
native shim 의존을 줄일 수 있지만 메뉴 직렬화·layout revision·property signal·
watcher 재등록까지 새로 소유하게 된다. 초기 최선의 선택은 검증된 C ABI 재사용이다.
Rust 제거를 위해 D-Bus protocol까지 직접 재개발할 필요는 없다.

GTK 메뉴는 새로 준비한 subtree의 각 행을 표시한 뒤 AppIndicator에 게시한다.
`app_indicator_set_menu`는 행을 자동으로 표시하지 않으므로 초기 생성뿐 아니라
전체 menu 교체와 graph mutation에도 이 순서가 필요하다. 현재 모델에는 별도
Visible 옵션이 없으며, 기존 application widget에 `show_all`을 적용하지 않는다.

소유한 private X11 panel/watcher를 재시작하는 회귀에서는 재등록 및 최신
menu/icon/Passive 상태를 읽은 뒤 Active로 되돌릴 때
`gdk_window_thaw_toplevel_updates` critical이 재현되었다. Desktop backend,
WebKit, dispatcher와 menu driver를 사용하지 않는 직접 GTK/Ayatana 경로에서도
재현되는 timing-dependent 실패다. fatal-critical을 끄거나 단순 재등록 응답을
복구 성공으로 세지 않는다. 이를 피하기 위해 지원되는 Ayatana 0.5.90 공개 ABI의
별도 GObject 하위 클래스를 등록하고, 그 클래스의 fallback slot만 NULL로 둔다.
부모 클래스와 전역 설정은 변경하지 않는다. GObject의 class size를 query하고
AppIndicator 공개 tail 크기를 검증한 뒤 slot에 접근한다. 별도 native fixture는
설치된 header의 offsetof와 이 계산이 같은지 검사한다. 알 수 없는 class 배치는
지원하지 않는다.

이 경로는 StatusNotifier host를 필요로 하며 legacy XEmbed-only panel은 지원하지
않는다. host가 사라졌을 때 가짜 Passive 상태를 게시하거나 새 polling timer를
추가하지 않고, Ayatana가 실제 Active/Passive 및 최신 menu/icon으로 재등록하도록
둔다. 소유 panel 재시작 후 실제 선택 검증과 수정 전 native 재현 경로는
[독립 실행 모드](../../tests/NetWiv.Desktop.Linux.Services.Tests/README.md)로 구분한다.

새 API는 `TrayCapabilities`로 tooltip/rect/click/remove-menu 지원을 알려준다.
지원되지 않는 mutation은 Unsupported로 끝낸다. Linux menu removal이 필요하면
새 indicator를 준비해 교체하는 방법과 unsupported를 비교하고, visible flicker와
host registration race를 검증하기 전 성공을 약속하지 않는다.

icon은 불변 RGBA source와 OS별 변환본을 분리한다.
Linux 파일은 runtime 전용 private directory에 원자적으로 생성하고 OS가
사용할 동안 유지한다. image 교체 후 이전 파일 해제와 teardown을 구분한다.
사용자 지정 임의 임시 경로와 기존 Tauri API 호환 setter는 새 SDK에 필요하지 않다.

## 검증

- 한 node의 두 메뉴 부착, 중복 부착, detach, alias dispose 후 남은 attachment.
- callback 중 menu/tray 폐기, submenu cycle, root 파괴 후 shortcut 잔존 0건.
- WebView focus 중 accelerator, IME 조합 중 충돌, disabled/check 상태 반영.
- Windows shell 재시작 메시지에 재등록하되 실제 Explorer를 자동 종료하지 않는 합성 회귀.
- macOS app/window/help menu 역할·status icon template·양쪽 클릭.
- Linux tray host 없음·재등장, image cache 갱신, 파일 cleanup, 실제 host 표시.

메뉴 생성 성공은 activation/keyboard/navigation의 interactive acceptance가 아니다.
