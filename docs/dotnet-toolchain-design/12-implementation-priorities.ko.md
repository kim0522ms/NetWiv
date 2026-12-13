# 독립 .NET 엔진의 남은 구현 우선순위

NetWiv 0.4.0의 최초 점검 기준은 `main` 커밋 `554279c`다. 아래 표에는
후속 구현 결과도 반영한다. P0의 이전 WebView 저장소 이관은 대상에서 제외한다.

| 권장 순서 | 우선순위 | 작업 | 판정 |
| --- | --- | --- | --- |
| 1 | P0 | SQLite 마이그레이션 중복 실행 방지 | 수정, Windows 관리형·NativeAOT 검증 |
| 2 | P0 | 화이트라벨 전환 시 저장소·단일 인스턴스·OS 등록 연속성 | 수정, Windows에서 전환 검증 |
| 3 | P1 | 업데이트 설치 결과 확인·실패 복구·재실행 | 설치 프로그램 실행까지 구현 |
| 4 | P1 | 설치·업그레이드·복구·제거 | 플랫폼별 검증 범위가 다름 |
| 5 | P1 | 대용량 WebView 리소스 직접 스트리밍 | 버퍼 응답과 파일 범위 요청 지원 |
| 6 | P2 | DTO와 TypeScript 계약 자동 생성 확대 | 일부 형식은 수동 계약 필요 |
| 7 | P2 | 업로드와 응답 스트리밍을 같은 호출에서 사용 | 현재 조합 미지원 |
| 8 | P2 | 창 외형·제어 옵션 확대 | 백엔드별 부분 지원 |
| 9 | P2 | 메뉴·트레이 상호작용 보완 | 플랫폼별 제약과 실사용 검증 잔여 |
| 10 | P2 | WebView 정책·개발자 도구 제어 확대 | 백엔드별 부분 지원 |
| 11 | P2 | CLI 플러그인 설치 시 중앙 패키지 관리 지원 | 현재 자동 편집 거부 |
| 12 | P3 | Wayland 등 플랫폼별 지원 계약 결정 | 지원 제외 여부 미확정 |

## 고정 기능 목록의 해석

[고정 기능 목록](../desktop-replacement-coverage.md)은 106개 사용 사례를 대상별로
나눈 414개 조합을 집계한다. 적어도 한 대상에서 부분 구현인 사용 사례는 11개이고,
전면 미구현 판정은 0개다. 화이트라벨 전환과 업데이터 등 목록 밖 기능도 별도로
점검했다. 아래 숫자는 기존 목록의 기록이며 이번 점검으로 판정을 변경하지 않았다.

| 대상 | 구현 판정 | 실행 검증 판정 |
| --- | ---: | ---: |
| Windows x64 | 96/104 (92.3%) | 74/104 (71.2%) |
| Linux x64 X11 | 94/103 (91.3%) | 70/103 (68.0%) |
| Linux x64 Wayland | 91/103 (88.3%) | 67/103 (65.0%) |
| macOS ARM64 | 93/104 (89.4%) | 60/104 (57.7%) |
| 합계 | 374/414 (90.3%) | 271/414 (65.5%) |

## P0 — 화이트라벨과 영속 데이터

### 1. SQLite 마이그레이션 중복 실행

[게시용 어셈블리 변환](../../src/NetWiv.Desktop.Sdk/PrepareWhiteLabelAssemblies.cs)은
엔진의 문자열 상수도 치환한다. 수정 전에는 [SqliteDatabase](../../src/NetWiv.Desktop.Extensions/SqliteDatabase.cs)의
`History`가 `__netwiv_migrations`에서 `__appweb_migrations`로 바뀐다.
`ApplyMigrationsAsync`는 선택된 테이블의 이력만 읽어 기존 DB에서도
첫 마이그레이션부터 다시 실행할 수 있었다.

**수정 전 재현 조건** — 일반·화이트라벨 Windows x64 NativeAOT 앱이 같은 임시 DB를 연다.
두 앱 모두 아래 SQL을 버전 1로 한 번 등록하고 시작할 때마다 `ApplyMigrationsAsync`를 호출한다.

```sql
CREATE TABLE IF NOT EXISTS sample(id INTEGER);
INSERT INTO sample VALUES(1);
```

Windows VM에서 일반 빌드를 두 번 실행하면 행 수는 1, 1이다. 화이트라벨로
전환해 두 번 실행하면 2, 2가 되고, 일반 빌드로 돌아가도 2다. 이력 테이블이
두 개 생겼다. 합성 데이터로 재현했으며 기존 사용자 DB에 대한 피해는 확인하지 않았다.

**수정 결과** — 동일 트랜잭션에서 두 이력을 등록 목록과 대조한다. 가장 긴
일치 구간까지는 짧은 쪽에 이력만 채우고, 이후 SQL은 한 번 실행한다. 두 이력을
모두 보호한다. 불일치나 SQL 실패 시 전체 트랜잭션을 취소한다. 이미 생긴 중복
데이터는 삭제하지 않는다. 일반 빌드와 화이트라벨 빌드 사이의 전환과 복귀,
새 버전 추가, 빈 DB 및 두 이력이 모두 존재하는 경우를 Windows에서 확인했다.
화이트라벨 NativeAOT 실행 파일의 평문 `NetWiv`도 0건이었다.

### 2. 기존 상태와 OS 통합

| 전환 대상 | 동작 |
| --- | --- |
| [WebView 오리진](../desktop-toolchain.md#배포-폴더-화이트라벨) | Windows는 `https://appweb.localhost`, Linux·macOS는 `appweb://app`으로 바뀐다. 이전 LocalStorage·IndexedDB 및 오리진별 권한을 이관하지 않는다. |
| [단일 인스턴스](../../src/NetWiv.Desktop.Integration/SingleInstanceSession.cs) | 이전 두 모드의 잠금을 획득하고 두 채널에서 활성화 요청을 받는다. Linux 프로필도 두 잠금을 사용한다. |
| [등록 상태](../../src/NetWiv.Desktop.Integration/RegistrationStore.cs) | 양쪽 경로를 잠그고 기존 소유권 기록을 사용한다. 두 경로의 기록이 충돌하면 중단한다. Windows에서 구버전 등록 후 전환·제거를 확인했다. |
| [업데이트 캐시](../../src/NetWiv.Desktop/DesktopUpdater.cs) | 이전 캐시의 복사본이 서명된 배포 정보의 크기와 SHA-256에 일치할 때만 사용한다. |

## P1 — 배포 수명주기와 대용량 전송

### 3. 업데이트 설치 결과와 복구

[자동·수동 업데이트](../desktop-toolchain.md#p0-자동수동-업데이트)의 첫 구현은
서명 검증, 주기적·수동 확인, 다운로드, 해시 검사, 진행률·취소, 종료 시 설치 요청을
지원한다. [InstallOnExit](../../src/NetWiv.Desktop/DesktopUpdater.cs)는 설치 파일을
다시 검증하고 실행한 뒤 다운로드 상태를 지운다. 이후 설치 성공·실패를 판정하거나
실패 시 복구하고 새 버전을 자동 실행하는 경로는 없다.

[허용 형식](../../src/NetWiv.Desktop/UpdateRelease.cs)은 Windows EXE·MSI,
Linux DEB·RPM, macOS DMG다. Linux는 `xdg-open`, macOS는 `open`으로 넘긴다.
DMG 내 앱 복사와 AppImage 자체 교체는 자동화되지 않았다.
완료 기준은 새 버전의 실제 기동 확인, 취소·실패 시 이전 버전의 실행 가능 여부,
사용자 데이터와 OS 등록 보존이다.

### 4. 설치·업그레이드·복구·제거 — `PACKAGE-LIFECYCLE`

| 대상 | 이미 있는 경로 | 남은 실행 검증 |
| --- | --- | --- |
| Windows | [전체 사용자 설치 분기](../../src/NetWiv.Toolchain/DesktopBundler.Windows.cs), [현재 사용자 MSI·NSIS 업그레이드 및 복구 검사](../../tests/NetWiv.Toolchain.Windows.Integration.Tests/UpgradeRecoveryTests.cs) | 전체 사용자 설치·제거, 여러 사용자의 데이터 보존, 설치 중단 후 복구와 OS 통합 유지 |
| Linux | [격리된 DEB·RPM 수명주기와 AppImage 교체 검사](../../tests/NetWiv.Toolchain.Tests/LinuxPackageLifecycleTests.cs) | 일반 설치 환경의 의존성, 전역 등록·제거, X11과 Wayland 각각의 GUI 기동 |
| macOS | [APP·DMG 생성](../../src/NetWiv.Toolchain/DesktopBundler.MacOS.cs) | 실제 사용자 설치·교체·복구·제거와 데이터 보존 |

### 5. WebView 리소스 직접 스트리밍

[파일 자산](../../src/NetWiv.Desktop.Assets/FileAssetRegistry.cs)은 Range 요청을
지원한다. 일반 리소스 응답은 메모리 버퍼를 사용하며 [macOS 스킴 처리](../../src/NetWiv.Desktop.MacOS/MacOSWindowHost.cs)는
스트림 요청 본문과 16 MiB를 넘는 요청·응답 본문을 거부한다. 엔드포인트 바이너리
스트리밍과 별개인 경로다. 큰 파일을 전부 메모리에 올리지 않고 전달하고, 탐색 취소와
창 종료 시 읽기 중단·자원 해제까지 검증하는 것이 목표다.

## P2 — SDK 및 데스크톱 기능

### 6. DTO와 TypeScript 계약 — `GEN-TYPESCRIPT`

선택적 `constructor` 속성과 프리셋 없는 `UnmappedMemberHandling`은 구현됐다.
생성자가 받지 않는 제네릭 `init` 속성은 최상위 `partial` 클래스에 생성자를
추가할 수 없는 경우 최대 4개까지 생성 분기로 처리한다. 이 경로에서 5개 이상이거나
`init` 확장 데이터가 있으면 생성자 바인딩이나 명시적인 정적 계약이 필요하다.
중첩 다형성, 임의의 사용자 정의 변환기와 `object` 자동 매핑에도 제약이 있다.
지원 범위를 늘릴 때 C# 직렬화 결과, TypeScript 타입, 스키마가 같은 입력을
허용하는지 관리형 및 NativeAOT 소비 앱에서 비교한다.

근거: [생성기 계약](../../src/NetWiv.Desktop.Generators/README.md),
[방향별 매핑](../../src/NetWiv.Desktop.Generators/DirectionalContracts.cs),
[다형성](../../src/NetWiv.Desktop.Generators/TaggedContracts.cs),
[JSON 정책](../../src/NetWiv.Desktop.Generators/JsonPolicy.cs).

### 7. 업로드와 응답 스트리밍 조합

문서와 [백엔드 호출](../../src/NetWiv.Desktop/BackendInvocation.cs) 모두 업로드,
바이너리 응답, 비동기 항목 응답을 지원한다. [생성기](../../src/NetWiv.Desktop.Generators/DesktopEndpointGenerator.cs)는
업로드와 스트림 응답을 결합한 시그니처를 거부한다. 이 조합을 추가할 때는 양방향
흐름 제어와 한쪽의 취소·조기 종료 시 스트림 및 DI 범위가 한 번만 해제되는지 확인한다.

| 전송 방식 | [현재 한도](../../src/NetWiv.Desktop/Endpoints.cs) |
| --- | --- |
| 일반 JSON 요청·응답 | 각각 엔드포인트별 1바이트~64 MiB. 기본 요청은 1 MiB, 기본 응답은 1 MiB에서 1 KiB를 뺀 값 |
| 문서 요청 | 기본 1 MiB에 권한 필드 등 메시지 전체가 포함된다. 1 MiB보다 큰 요청 한도를 지정하면 [메시지 부가 정보에 1 KiB를 더 허용한다](../../src/NetWiv.Desktop/DocumentSession.cs). |
| 버퍼 업로드 | `AddBody`는 1 MiB까지 수집한다. 더 큰 본문은 `AddUpload`로 읽는다. |
| 항목 스트림 | JSON 항목당 256 KiB. 전체 전송량과 시간 제한은 호스트가 관리한다. |

### 8. 창 외형과 제어 — `WIN-PLATFORM-OPTIONS`, `WIN-EFFECTS`

| 대상 | 사용 가능한 기능 | 제약과 검증할 동작 |
| --- | --- | --- |
| [Windows](../../src/NetWiv.Desktop.Windows/WindowsWindow.Interaction.cs) | Windows 10 2004 이상에서 캡처 제외 요청, [UTF-16 세 단위까지의 배지](../../src/NetWiv.Desktop.Windows/WindowsBadge.cs), 지원 OS의 [Mica·Acrylic](../../src/NetWiv.Desktop.Windows/WindowsWindow.State.cs) | 오버레이 제목 표시줄과 모든 가상 데스크톱 고정은 미지원이다. 실제 캡처 결과와 배지 표시·해제를 확인한다. |
| [Linux](../../src/NetWiv.Desktop.Linux/LinuxInteractions.cs) | 기본·숨김 제목 표시줄, 창 이동·크기 조절 드래그 | 오버레이 제목 표시줄, 작업 표시줄 진행률·배지, [배경 효과](../../src/NetWiv.Desktop.Linux/LinuxFeatures.cs)는 미지원이다. |
| [macOS](../../src/NetWiv.Desktop.MacOS/MacOSInteraction.cs) | 배지, 오버레이 제목 표시줄, [Blur](../../src/NetWiv.Desktop.MacOS/MacOSWindowFeatures.cs) | 창별 작업 표시줄 진행률, 커서를 창 영역에 가두기, 선택한 모서리에서 크기 조절 시작은 미지원이다. |

### 9. 메뉴·트레이 — `MENU-NATIVE-ROLES`, `TRAY-INTERACTION`

- [Windows](../../src/NetWiv.Desktop.Services/WindowsMenus.cs)는 창 메뉴 중심이며
  [GTK](../../src/NetWiv.Desktop.Services/LinuxMenus.cs)와 지원 역할이 다르다.
  예를 들어 GTK 메뉴의 기본 역할에는 `Quit`이 없다. 앱은 `SupportedActions`를 확인한다.
- [Linux AppIndicator](../../src/NetWiv.Desktop.Services/LinuxTray.cs)는 원시 클릭,
  툴팁, 정확한 영역 조회, 기존 메뉴 제거와 기본값 이외의 클릭 정책을 거부한다.
- [macOS](../../src/NetWiv.Desktop.Services/MacDesktopServices.cs)는 포인터 이벤트를
  제공하지만 키보드 활성화는 지원하지 않는다. 메뉴 교체와 트레이 복구 검증은 아래에 구분했다.

### 10. WebView 정책과 개발자 도구 — `WEB-ENGINE-OPTIONS`, `WEB-DEVTOOLS`

| 대상 | 현재 지원과 남은 범위 |
| --- | --- |
| [Windows](../../src/NetWiv.Desktop.Windows/WindowsWindow.cs) | 브라우저 확장 허용·Fluent 스크롤바·JavaScript 정책을 적용한다. 실제 확장 로드와 스크롤바 표시를 확인해야 한다. [DevTools](../../src/NetWiv.Desktop.Windows/WindowsWindow.WebViewFeatures.cs)는 열기만 지원한다. |
| [WebKitGTK](../../src/NetWiv.Desktop.Linux/LinuxDesktopBackend.cs) | [개발자 도구](../../src/NetWiv.Desktop.Linux/LinuxFeatures.cs)를 열고 닫을 수 있다. [언어](../../src/NetWiv.Desktop.Linux/LinuxBrowserContext.cs)는 프로세스 단위이며 컨텍스트별 임의 실행 인수를 거부한다. |
| [WKWebView](../../src/NetWiv.Desktop.MacOS/MacBrowserContext.cs) | macOS 14 이상에서 HTTP(S) CONNECT·SOCKS5 프록시를 지원한다. 실제 경유 여부를 검증해야 한다. 언어 재정의, 임의 저장 경로·실행 인수, [Inspector 직접 제어](../../src/NetWiv.Desktop.MacOS/MacOSWindowFeatures.cs)는 미지원이다. |

JavaScript 활성화·자동 완성·확대 단축키 정책과 브라우저 [File 객체의 실제 경로 조회](../../src/NetWiv.Desktop.Windows/WindowsWindow.FileDrop.cs)는
현재 Windows에서만 지원한다. 파일 드롭 이벤트와 File 객체 경로 조회는 별도 기능이다.

### 11. CLI 플러그인 설치

[플러그인 편집기](../../src/NetWiv.Toolchain/PluginCommands.cs)는 중앙 패키지 관리,
MSBuild 표현식이 포함된 프로젝트 참조, UTF-8 이외의 프로젝트 파일 자동 편집에
제약이 있다. 중앙 버전 관리 지원 시 기존 `Directory.Packages.props`의 버전과
조건을 보존하고 반복 설치로 참조가 중복되지 않는지 확인한다.

## P3 — 플랫폼 지원 계약

### 12. Wayland와 플랫폼별 지원 범위

[Wayland 창 기능](../../src/NetWiv.Desktop.Linux/LinuxFeatures.cs)은 전역 이동·중앙 배치
(`WIN-POSITION`), 항상 위 표시(`WIN-FLAGS`)를 거부한다. 전역 좌표가 필요한
[위치 지정](../../src/NetWiv.Desktop.Extensions/WindowPositioner.cs)(`EXT-POSITIONER`),
[비기본 포커스 정책](../../src/NetWiv.Desktop.Linux/LinuxWindow.Focus.cs),
워크스페이스 지정도 제약이 있다. X11에서 동작한 결과를 Wayland에 적용하지 않는다.

플랫폼별로 지원하는 동작, 명시적으로 거부할 요청, 앱에서 선택할 대안과 검증 방법을
결정한다. [기존 범위 검토안](11-remaining-scope-assessment.ko.md)의 권고는 확정된
제외 사항이 아니다. 공식 관리형 렌더러를 사용하는 [Blazor](../../src/NetWiv.Desktop.Blazor/README.md)의
NativeAOT와 트리밍은 이미 명시적 미지원이며 구현 순위에 포함하지 않는다.

## 구현이 확인된 항목과 남은 실행 검증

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

### 네이티브 메뉴 — `MENU-NATIVE-ROLES`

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

### 입력·파일 드롭 — `WIN-FOCUS-INPUT`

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

### macOS 트레이 복구 — `TRAY-LIFETIME`

AppKit 상태 항목은 실행 중인 앱 목록에서 SystemUIServer 또는 ControlCenter의
프로세스 교체를 감지한다. 교체 시 제목·아이콘·툴팁·메뉴·가시성과 입력 처리를
새 항목에 연결하고 해제 시 관찰을 중단한다.

완료 기준은 창 없는 상주 앱도 복구 후 다시 조작할 수 있고, 기존 콜백의 재전달,
중복 등록, 해제한 항목의 부활이 없음을 managed/AOT로 확인하는 것이다.

근거: [macOS 서비스](../../src/NetWiv.Desktop.Services/MacDesktopServices.cs),
[트레이 세대 관리](../../src/NetWiv.Desktop.Services/MacTrayEvents.cs),
[네이티브 상태 항목](../../native/netwiv-apple/netwiv_apple_services.m).

### 검증 범위

이번 점검에서는 고정 목록 무결성 검사와 관련 회귀 테스트 4건을 통과했고,
Windows VM에서 NativeAOT 앱으로 SQLite 중복 실행을 재현했다. 나머지 항목은
코드와 기존 테스트 범위를 대조했다. 전체 플랫폼의 관리형·NativeAOT 앱을 다시
검증하지 않았다. 실행 판정은 [플랫폼별 검증 기준](../desktop-replacement-coverage.json)을 따른다.
