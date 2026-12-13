# 독립 .NET 엔진의 남은 구현 우선순위

현재 독립 제품의 코드와 [고정 기능 목록](../desktop-replacement-coverage.md)을
대조한 작업 순서다. 일반적인 데스크톱 앱의 동작 일관성, 상주 앱의 접근성,
플랫폼 간 기능 차이를 우선한다. 지원 범위의 제외를 승인하는 문서는 아니다.
[기존 범위 검토안](11-remaining-scope-assessment.ko.md)의 권고도 확정된 제외로
취급하지 않는다.

목록의 부분 판정 11개는 구현 보완, OS별 지원 계약 결정, 실행 검증 보완으로
나뉜다. 아래 작업을 기록했다는 이유로 구현률이나 검증률을 올리지 않는다.
고정 baseline의 106개 사용 사례와 414개 플랫폼 조합은 유지한다.

## 현재 단계의 경계

- Windows의 `GeneralAutofillEnabled`와 `ZoomHotkeysEnabled`는 이미 typed 옵션과
  네이티브 적용 경로가 있다. 두 정책이 없다고 기술한 기존 목록의 설명은
  이후 정정 대상이며, 새 미구현 작업으로 다시 잡지 않는다.
  [옵션](../../src/NetWiv.Desktop/Contracts.cs),
  [컨텍스트](../../src/NetWiv.Desktop/DesktopFeatures.cs),
  [정책 적용](../../src/NetWiv.Desktop.Windows/WindowsWindow.BrowserPolicies.cs).
- Windows 포커스 검사의 클릭 주입은 소유 창 제목 표시줄의 버튼 해제를 확인한
  다음 커서를 복원한다. 포커스 획득 여부만으로 비동기 입력 전달을 완료로
  간주하지 않는다. 이는 [테스트 도우미](../../tests/NetWiv.Desktop.Windows.Smoke/FocusActivationSmoke.cs)의 수정이다.
- .NET 8 NativeAOT는 [저장소](../../Directory.Build.targets)와
  [생성한 앱 프로젝트](../../src/NetWiv.Toolchain/Starter.cs)에서 복원 단계부터
  기본 `RuntimeFrameworkVersion`을 `8.0.34`로 선택한다. .NET 9·10 기본값은
  저장소 내부에만 적용한다. 명시한 버전과 NuGet 보안 검사는 유지한다.
- Windows 포커스·커서·호스팅의 구현 공백과 실제 IME·터치·펜 입력의 검증
  공백은 구분한다. Windows 결과를 다른 OS의 실행 검증으로 전용하지 않는다.

## P0: 자동·수동 앱 업데이트

고정 목록 106개와 별도로 우선 진행한다. [사용법](../desktop-toolchain.md#p0-자동수동-업데이트)에
따라 서명한 피드를 발행하고 앱에서 자동 확인 주기, 다운로드, 종료 시 설치 여부를
각각 선택한다. 수동 확인·다운로드·종료 후 설치와 진행률·오류·취소도 지원한다.

실제 수용 기준은 대상 OS에서 이전 버전 설치 후 새 버전으로 교체하고 사용자 데이터와
기존 OS 통합이 유지되는지 확인하는 것이다. 설치 프로그램 실행이나 DMG 열기만으로
교체 완료를 판정하지 않는다. 기존 `PACKAGE-LIFECYCLE` 검증을 함께 적용한다.

## P1: 동작 일관성과 기본 상호작용

### 1. 네이티브 메뉴 — `MENU-NATIVE-ROLES`

`MenuItemOptions.CheckOnActivate`를 켜면 활성화 이벤트를 보내기 전에 공유 모델과
연결된 메뉴의 체크 상태를 함께 변경한다. 기본값은 꺼짐이며 `Checked`만 지정한
기존 앱은 직접 상태를 관리한다. Linux는 기존·새 창의 앱 메뉴 상속과 창별 재정의,
`ThemeIcon`을 지원한다. Windows의 편집 역할은 포커스가 있는 WebView2에 전달한다.

남은 검증은 네이티브 팝업이 열린 동안의 메뉴 교체와 해제, 창·트레이의 동일 항목
동시 표시, AppKit에서의 실제 선택과 재진입이다.

근거: [공유 메뉴](../../src/NetWiv.Desktop.Services/Menus.cs),
[Windows](../../src/NetWiv.Desktop.Services/WindowsMenus.cs),
[Linux](../../src/NetWiv.Desktop.Services/LinuxMenus.cs),
[AppKit 메뉴](../../native/netwiv-apple/netwiv_apple_services.m).

### 2. 입력·파일 드롭 — `WIN-FOCUS-INPUT`

Linux와 macOS의 `Next`와 `Previous`는 네이티브 포커스를 얻은 뒤 현재 최상위
문서의 탭 순서에서 첫 항목 또는 마지막 항목을 선택한다. iframe 내부와 shadow DOM은
탐색하지 않는다. macOS는 `Browser`, `NativeFiles`, `Disabled`를 지원하며 탐색과
재부모화 시 이전 드래그를 무효화한다.

완료 기준은 공개 OS API로 제공할 수 있는 입력·드롭 계약을 명확히 하고,
채택한 동작의 실제 키보드·포커스·드롭 순서와 탐색·재부모화·종료 시 정리를
대상 OS의 managed/AOT 실행으로 확인하는 것이다. 공개 API 제약에 따른 제한은
명시적으로 남기며 전체 사용 사례의 완료 점수로 바꾸지 않는다.

근거: [GTK 입력](../../src/NetWiv.Desktop.Linux/LinuxInput.cs),
[AppKit 포커스](../../src/NetWiv.Desktop.MacOS/MacOSFocus.cs),
[WKWebView 생성 제약](../../src/NetWiv.Desktop.MacOS/MacBrowserContext.cs).

### 3. macOS 트레이 복구 — `TRAY-LIFETIME`

AppKit 상태 항목은 실행 중인 앱 목록에서 SystemUIServer 또는 ControlCenter의
프로세스 교체를 감지한다. 교체 시 제목·아이콘·툴팁·메뉴·가시성과 입력 처리를
새 항목에 연결하고 해제 시 관찰을 중단한다.

완료 기준은 창 없는 상주 앱도 복구 후 다시 조작할 수 있고, 기존 콜백의 재전달,
중복 등록, 해제한 항목의 부활이 없음을 managed/AOT로 확인하는 것이다.

근거: [macOS 서비스](../../src/NetWiv.Desktop.Services/MacDesktopServices.cs),
[트레이 세대 관리](../../src/NetWiv.Desktop.Services/MacTrayEvents.cs),
[네이티브 상태 항목](../../native/netwiv-apple/netwiv_apple_services.m).

## P2: SDK 사용성과 채택할 옵션

| 순서 | 항목 | 남은 범위와 완료 기준 |
| --- | --- | --- |
| 4 | `GEN-TYPESCRIPT` | 일반·중첩 DTO의 미바인딩 generic `init`은 최대 4개까지 생성 분기로 처리한다. 선택적 `constructor`와 프리셋 없는 `UnmappedMemberHandling`을 지원한다. 더 큰 조합과 확장 데이터 제약은 [생성기 설명](../../src/NetWiv.Desktop.Generators/README.md)을 따른다. [방향별 계약](../../src/NetWiv.Desktop.Generators/DirectionalContracts.cs), [JSON 정책](../../src/NetWiv.Desktop.Generators/JsonPolicy.cs). |
| 5 | `WEB-ENGINE-OPTIONS` | Windows는 컨텍스트의 `BrowserExtensionsEnabled`·`FluentScrollbars`와 뷰의 `JavaScriptEnabled`를 제공한다. macOS 14 이상은 HTTP(S) CONNECT·SOCKS5 프록시를 지원한다. 언어와 임의 저장 경로는 거부한다. 실제 확장 로드·스크롤바 표시·프록시 경유 검증이 남았다. [옵션](../../src/NetWiv.Desktop/Contracts.cs), [macOS 컨텍스트](../../src/NetWiv.Desktop.MacOS/MacBrowserContext.cs). |
| 6 | `WIN-PLATFORM-OPTIONS` | Windows 10 2004 이상에서 `ExcludeFromCapture`를 제공한다. OS 캡처 제외 요청이며 모든 녹화를 방지하지 않는다. 작업 표시줄 배지는 UTF-16 세 단위까지 표시하고 null로 해제한다. 실제 캡처 결과와 배지 표시 검증이 남았다. 오버레이 제목 표시줄은 아직 미지원이다. [창 계약](../../src/NetWiv.Desktop/Contracts.cs), [Windows](../../src/NetWiv.Desktop.Windows/WindowsWindow.Interaction.cs), [Linux](../../src/NetWiv.Desktop.Linux/LinuxInteractions.cs), [macOS](../../src/NetWiv.Desktop.MacOS/MacOSInteraction.cs). |

## P3: 플랫폼 제약을 반영할 지원 계약

이 항목들은 공개 API나 compositor 제약을 포함한다. 단순히 구현 함수를 추가하는
작업으로 잡지 않고, 지원 결과·명시적 실패·대안·검증을 먼저 정한다. 제외 결정을
하더라도 고정 목록의 해당 사용 사례를 완료로 계산하지 않는다.

| 순서 | 항목 | 현재 코드의 경계 |
| --- | --- | --- |
| 7 | `TRAY-INTERACTION` | Linux는 원시 클릭·툴팁·정확한 위치·비기본 메뉴 정책을 거부한다. macOS는 포인터 전달 코드는 있으나 키보드 활성화 capability가 없다. [Linux 트레이](../../src/NetWiv.Desktop.Services/LinuxTray.cs), [macOS 트레이](../../src/NetWiv.Desktop.Services/MacDesktopServices.cs). |
| 8 | `WEB-DEVTOOLS` | Windows는 열기만 제공하며 닫기·열림 상태 조회를 제공하지 않는다. macOS도 공개 inspector 제어를 거부한다. GTK의 이미 구현된 제어·허용 정책은 유지한다. [Windows](../../src/NetWiv.Desktop.Windows/WindowsWindow.WebViewFeatures.cs), [macOS](../../src/NetWiv.Desktop.MacOS/MacOSWindowFeatures.cs), [GTK](../../src/NetWiv.Desktop.Linux/LinuxFeatures.cs). |
| 9 | `WIN-FLAGS` | native Wayland의 portable always-on-top 요청을 거부한다. 장식·크기 제약 등의 기존 구현과 OS 제약을 구분한다. [GTK 기능](../../src/NetWiv.Desktop.Linux/LinuxFeatures.cs). |
| 10 | `WIN-EFFECTS` | Windows는 지원 OS의 Mica/Acrylic, macOS는 자체 Blur를 제공하고 Linux는 compositor 효과를 거부한다. 과거 효과 전체와의 대응은 남아 있다. [Windows](../../src/NetWiv.Desktop.Windows/WindowsWindow.State.cs), [macOS](../../src/NetWiv.Desktop.MacOS/MacOSWindowFeatures.cs), [Linux](../../src/NetWiv.Desktop.Linux/LinuxFeatures.cs). |

## 별도의 P1 실행 검증

`PACKAGE-LIFECYCLE`은 구현과 검증의 경계가 섞인 부분 판정이다. Windows의
`PerMachine` 분기와 업그레이드·복구 처리는 이미 코드에 있으므로 전부 미구현으로
분류하지 않는다. 다음 수용성 검증은 기능 구현 순서와 별도로 우선한다.

- Windows: 전체 사용자 설치, 전체 사용자 데이터·OS 통합 보존, 설치 실패·복구.
- macOS: 사용자 설치·교체·복구와 데이터 보존.
- Linux: 일반 설치 환경의 의존성·전역 통합과 native Wayland GUI 수명주기.
- 입력과 서비스: 실제 IME·터치·펜, 메뉴·트레이 선택, 각 OS의 네이티브 상호작용.

근거: [Windows 번들 생성](../../src/NetWiv.Toolchain/DesktopBundler.Windows.cs),
[업그레이드·복구 검사](../../tests/NetWiv.Toolchain.Windows.Integration.Tests/UpgradeRecoveryTests.cs),
[플랫폼별 기존 검증 범위](../desktop-replacement-coverage.json).

이 문서는 코드 검토에서 확인한 작업 범위이며 새 실행 검증 결과나 검증 보고서가
아니다. 구현이 끝난 항목의 수용성은 각 플랫폼의 실제 검사로 따로 판단한다.
공식 managed renderer를 사용하는 Blazor의 NativeAOT는 이미 명시적 미지원이며
재구현 우선순위에 포함하지 않는다.
