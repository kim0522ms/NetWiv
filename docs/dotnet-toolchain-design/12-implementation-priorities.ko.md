# 독립 .NET 엔진 구현 우선순위와 결과

NetWiv 0.4.0의 최초 점검 기준은 `main` 커밋 `554279c`다. 아래 표에는
후속 구현 결과도 반영한다. P0의 이전 WebView 저장소 이관은 대상에서 제외한다.

| 권장 순서 | 우선순위 | 작업 | 판정 |
| --- | --- | --- | --- |
| 1 | P0 | SQLite 마이그레이션 중복 실행 방지 | 수정, Windows 관리형·NativeAOT 검증 |
| 2 | P0 | 화이트라벨 전환 시 저장소·단일 인스턴스·OS 등록 연속성 | 수정, Windows에서 전환 검증 |
| 3 | P1 | 업데이트 결과·실패 복구·재실행 | 설치 상태와 다음 기동 확인, 형식별 복구 |
| 4 | P1 | 설치·업그레이드·복구·제거 | MSI·NSIS 두 설치 범위, DEB·RPM·AppImage·DMG별 검증 |
| 5 | P1 | 대용량 WebView 리소스 | 응답 직접 스트리밍, WKWebView의 대용량 요청 본문 |
| 6 | P2 | DTO와 TypeScript | 제네릭 초기화, 중첩 다형성, 임의 JSON, 명시적 변환기 |
| 7 | P2 | 업로드와 응답 동시 스트리밍 | 문서·백엔드·생성기·프런트엔드 구현 |
| 8 | P2 | 창 외형·제어 | OS별 오버레이와 지원 환경의 배경 효과·앱 표시기 |
| 9 | P2 | 메뉴·트레이 | 앱 메뉴와 역할 확대, 선택형 X11 트레이, AppKit 키보드 활성화 |
| 10 | P2 | WebView 정책·개발자 도구 | 스크립트·확대, Windows 로컬 확장, Safari 검사 허용, 선택 파일 경로 |
| 11 | P2 | CLI 중앙 패키지 관리 | 기존 선언 보존, 앱 프로젝트에만 새 버전 추가·제거 |
| 12 | P3 | 플랫폼별 지원 계약 | Wayland 비동기 커서 가두기, 기능 조회·거부 및 조사 항목 구분 |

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

[설치와 복구](../desktop-update-lifecycle.md)의 `LastInstallation`으로 설치 시도,
완료, 재부팅 필요, 수동 설치, 취소, 실패, 복구를 구분한다. 대상 버전에서 업데이터를
등록하고 시작 콜백까지 마치면 `Started`가 된다. `QuitAndInstall`로 지금 설치를
선택한 경우에만 다시 실행한다. 일반 종료로 설치하면 종료 상태를 유지한다.
외부 설치 프로그램이 남긴 OS 변경 전체를 되돌릴 수 없다. 실행 요청이 있고 기존
앱이 남아 있으면 실패 후에도 해당 앱을 다시 시작한다. 재부팅·수동 설치는 예외다.

### 4. 설치·업그레이드·복구·제거 — `PACKAGE-LIFECYCLE`

| 대상 | 구현·검증 범위 | 남은 검증 |
| --- | --- | --- |
| [Windows](../../tests/NetWiv.Toolchain.Windows.Integration.Tests/UpgradeRecoveryTests.cs) | 현재·전체 사용자 MSI와 NSIS 설치, 업그레이드, 실행, 복구, 제거, 비소유 파일 보존. MSI는 Windows Installer 트랜잭션을 사용한다. NSIS는 복구 설치본 한 개의 경로와 버전·해시를 확인한다. | 서로 다른 로그인 계정 사이의 데이터 보존, 실제 전원 중단 |
| [Linux](../../src/NetWiv.Desktop/DesktopUpdateInstaller.cs) | DEB·RPM은 `pkexec`로 apt·dnf를 호출하고 실행 파일의 소유 패키지·버전을 재확인한다. 직전 성공 패키지 한 개와 서명된 피드를 보관한다. 이전 파일이 없으면 자체 패키지에 한해 OS 재설치를 요청한다. 실제 AppImage 교체, 명시적 재실행, 일반 종료, 실행 실패 복구를 확인했다. | Ubuntu에서 패키지 DB와 설치 도구를 사용했다. Fedora 및 일반 사용자 인증 UI는 미확인이다. |
| [macOS](../../src/NetWiv.Desktop/DesktopUpdateInstaller.MacOS.cs) | DMG의 서명·번들 ID·실행 파일명·버전을 확인하고 복사 후 교체한다. 교체·기동 요청 실패 시 원본을 복구한다. 쓰기 권한이 없으면 DMG를 열어 수동 설치로 넘긴다. ARM64에서 관리형·NativeAOT 앱 교체와 재실행을 확인했다. | 임시 서명으로 검증했다. 배포 공증은 범위 밖이다. |

### 5. WebView 리소스 직접 스트리밍

`ResourceResponse.FromStream`은 지정한 길이만 전송하고 종료·실패·취소 시 스트림을
닫는다. [파일 자산](../../src/NetWiv.Desktop.Assets/README.md)의 `HandleStreamAsync`는
기존 문서·오리진 권한과 Range·HEAD 및 동시 요청 제한을 적용한다. 한 파일 전체의
기본 허용량은 16 MiB다. 더 큰 전체 파일은 `maximumWholeFileBytes`를 명시한다.
[Apple ABI 9](../../native/netwiv-apple/README.md)는 16 MiB 초과 요청도
`ResourceRequest.BodyStream`으로 전달한다. 핸들러가 반환하기 전에 읽어야 한다.
Windows, X11, Wayland, macOS의 관리형·NativeAOT에서 대용량 응답과 취소를
검사했다. macOS에서는 17 MiB가 넘는 요청 본문과 응답 바이트도 대조했다.

## P2 — SDK 및 데스크톱 기능

### 6. DTO와 TypeScript 계약 — `GEN-TYPESCRIPT`

[생성기](../../src/NetWiv.Desktop.Generators/README.md)의 독립 코덱은 생성자가
받지 않는 제네릭 `init` 속성 5개 이상과 `init` 확장 데이터도 처리한다. 생략한 값은
초기값을 유지한다. [다형성](../../src/NetWiv.Desktop.Generators/TaggedContracts.cs)은
단계별로 다른 키를 사용한다. 예를 들어 `{"종류":"새","세부종류":"참새"}`로
한 객체 안에 경로를 표현한다. 모호한 경로 및 중복되거나 누락된 태그는 거부한다.

`object` 입력은 `JsonElement`로 보관하고 TypeScript는 `unknown`으로 노출한다.
독립 코덱에서 사용자 변환기는 `DesktopWireConverter`로 JSON 자료형과 정적
`FromWire`·`ToWire`를 명시한다. 선언하지 않은 임의 CLR 객체의 직렬화 형태를
추측하지 않는다. 생성 TypeScript와 스키마, 관리형·NativeAOT 소비 앱을 확인했다.

### 7. 업로드와 응답 스트리밍 조합

[엔드포인트](../../src/NetWiv.Desktop/Endpoints.cs)는 스트림 입력에
`AddUploadStream`·`AddUploadBinary`, 제한된 버퍼 입력에 `AddBodyStream`·`AddBodyBinary`를
제공한다. [클라이언트](../../packages/desktop-api/README.md)는 `uploadStream`과
`uploadBinary`, [백엔드](../../src/NetWiv.Desktop/BackendInvocation.cs)는
`InvokeUploadItemsAsync`와 `InvokeUploadBinaryAsync`를 사용한다. 업로드가 끝나기 전에
응답을 받을 수 있다. 응답 처리까지 호출 범위를 유지하고 취소·조기 종료 시 정리한다.
백엔드 호출자가 넘긴 입출력 스트림의 소유권은 호출자에게 있다.

| 전송 방식 | [현재 한도](../../src/NetWiv.Desktop/Endpoints.cs) |
| --- | --- |
| 일반 JSON 요청·응답 | 각각 엔드포인트별 1바이트~64 MiB. 기본 요청은 1 MiB, 기본 응답은 1 MiB에서 1 KiB를 뺀 값 |
| 문서 요청 | 기본 1 MiB에 권한 필드 등 메시지 전체가 포함된다. 1 MiB보다 큰 요청 한도를 지정하면 [메시지 부가 정보에 1 KiB를 더 허용한다](../../src/NetWiv.Desktop/DocumentSession.cs). |
| 버퍼 업로드 | `AddBody`는 1 MiB까지 수집한다. 더 큰 본문은 `AddUpload`로 읽는다. |
| 항목 스트림 | JSON 항목당 256 KiB. 전체 전송량과 시간 제한은 호스트가 관리한다. |

### 8. 창 외형과 제어 — `WIN-PLATFORM-OPTIONS`, `WIN-EFFECTS`

| 대상 | 지원과 제약 |
| --- | --- |
| [Windows](../../src/NetWiv.Desktop.Windows/README.md) | 오버레이는 기본 제목 버튼을 숨기고 웹 콘텐츠를 제목 영역까지 확장한다. 앱이 HTML로 버튼과 드래그 영역을 배치하고 SDK의 창 제어를 호출한다. 기본 모드 복귀도 지원한다. 모든 가상 데스크톱 고정은 사용자가 Win+Tab에서 직접 선택한다. |
| [Linux](../desktop-linux-integration.md) | GTK 오버레이는 클라이언트 위에 창 컨트롤을 제공한다. X11에서 RGBA와 KDE 흐림 속성을 제공하는 컴포지터에 한해 Blur를 지원한다. Unity LauncherEntry를 제공하는 셸에는 앱 ID별 진행률과 배지를 보낸다. |
| [macOS](../../src/NetWiv.Desktop.Services/README.md) | `SetDockProgress`는 앱 전체의 Dock 아이콘을 사용한다. 창별 진행률, 커서 강제 가두기와 지정 모서리 크기 조절 요청은 거부한다. 사용자는 OS 창 테두리에서 크기를 조절할 수 있다. |

Windows VM에서 배지 표시, GDI 화면 복사 시 창 제외와 제목 표시줄 복귀를 확인했다.
다른 캡처 방식의 동작은 별도다. Linux의 흐림 속성 설정·해제와 앱 표시기 메시지는
테스트 수신자로 확인했다. 실제 KDE 효과와 런처 표시, macOS Dock 화면은 미확인이다.

### 9. 메뉴와 트레이 — `MENU-NATIVE-ROLES`, `TRAY-INTERACTION`

- [Windows](../../src/NetWiv.Desktop.Services/WindowsMenus.cs)에서도 기존·신규 창의
  앱 메뉴 상속과 창별 재정의를 제공한다. Windows와 GTK는 전체 화면 역할을,
  GTK는 정상 종료 역할을 지원한다. Windows와 X11의 `BringAllToFront`는 같은
  앱 소유의 표시 중인 최상위 창만 올리며 최소화한 창은 그대로 둔다.
- [Linux](../desktop-linux-integration.md)는 기본 AppIndicator에서 메뉴를 분리할 수 있다.
  X11에서 `IsX11TrayAvailable`을 확인하고 `CreateX11TrayIcon`을 선택하면 XEmbed
  패널의 버튼 이벤트, 툴팁, 영역과 클릭 정책을 사용할 수 있다.
- [AppKit](../../native/netwiv-apple/netwiv_apple_services.m) 상태 항목은 키보드
  활성화를 구분한다. 합성 키 입력과 상태 항목 재생성 후 콜백을 검사했다.

### 10. WebView 정책과 개발자 도구 — `WEB-ENGINE-OPTIONS`, `WEB-DEVTOOLS`

[WebView 정책](../desktop-toolchain.md#webview별-브라우저-정책)은 주 창과 자식 뷰별로
스크립트와 확대 단축키를 설정한다. Windows와 Linux는 Ctrl, macOS는 Command를
조합한다. Windows·X11 및 AppKit에서 합성 키 입력으로 정책을 검사했다.
Linux는 파싱 단계의 스크립트 마크업을 제어한다. 호스트의 스크립트 평가와
브리지 권한은 별개다. 임의 웹 콘텐츠를 격리하는 수단으로 사용하지 않는다.

| 대상 | 지원과 확인 범위 |
| --- | --- |
| [Windows](../../src/NetWiv.Desktop.Windows/WindowsBrowserExtensions.cs) | 확장을 허용한 프로필에서 .NET 호스트만 `AddBrowserExtensionAsync`로 신뢰하는 로컬 폴더를 지정한다. 콘텐츠 스크립트 실행과 비허용 프로필의 거부, Fluent 스크롤바 표시를 확인했다. 개발자 도구는 열기만 제공한다. 자동 완성 정책 설정을 검사했으며 실제 제안 UI는 확인하지 않았다. |
| [WebKitGTK](../../src/NetWiv.Desktop.Linux/LinuxBrowserPolicies.cs) | 개발자 도구 열기·닫기를 지원한다. 선호 언어는 프로세스 단위다. |
| [WKWebView](../../src/NetWiv.Desktop.MacOS/MacBrowserContext.cs) | macOS 13.3 이상은 검사를 허용한 뒤 Safari 개발자 메뉴를 사용한다. macOS 14 이상에서 영속 프로필 ID를 제공한다. 임의 저장 경로와 언어 재정의는 거부한다. HTTP CONNECT·SOCKS5는 실제 페이지 로드, HTTPS 프록시는 TLS 연결 시작까지 확인했다. |

Linux·macOS에서 실제 경로가 필요하면 네이티브 선택기 `api.dialog.selectFiles`의
결과를 같은 클라이언트의 `api.getFilePath`에 넘긴다. 임의의 브라우저 File로는
경로를 얻을 수 없다. 선택 권한은 파일 자체에 대한 읽기·쓰기 권한과 별개다.

### 11. CLI 플러그인 설치

[플러그인 편집기](../../src/NetWiv.Toolchain/PluginCommands.cs)는 중앙 패키지 관리에서
기존 버전과 조건이 있으면 `--version`을 생략해 사용한다. 새 버전은 해당 앱의
프로젝트에만 `PackageVersion`으로 추가하고 제거 시 CLI가 소유한 항목만 지운다.
공용 파일은 변경하지 않는다. UTF-8 및 BOM이 있는 UTF-16, 리터럴 경로와
`$(MSBuildProjectDirectory)`·`$(MSBuildThisFileDirectory)`를 처리한다.
임의 MSBuild 표현식은 실행하지 않는다. 조건부 기존 버전과 새 버전을 함께 설치하고
.NET 10에서 복원·제거한 뒤 공용 파일의 바이트가 유지되는 것을 확인했다.

## P3 — 플랫폼 지원 계약

### 12. Wayland와 플랫폼별 지원 범위

[플랫폼 계약](../desktop-platform-contracts.ko.md)에 따라 `GetCapabilitiesAsync`,
`GetInteractionCapabilitiesAsync`, `SupportedActions`를 확인한다. Wayland에서
전역 이동·중앙 배치(`WIN-POSITION`), 항상 위(`WIN-FLAGS`), 기본과 다른 포커스 정책,
커서 강제 이동, 주의 요청은 지원하지 않으며 명시적으로 거부한다.
[위치 지정 확장](../../src/NetWiv.Desktop.Extensions/WindowPositioner.cs)(`EXT-POSITIONER`)도
같은 제한을 따른다. X11 실행 결과를 Wayland에 적용하지 않는다.

Wayland의 [비동기 커서 가두기](../../src/NetWiv.Desktop/CursorConfinement.cs)는
`SupportsCursorConfinement`가 참일 때 호스트가 창 생성 시 `EnableCursorConfinement`를
켠 경우에만 제공한다. 이 창에서만 WebKit 포인터 잠금을 차단한다. 호스트의
`RequestCursorConfinementAsync`와 [SDK](../../packages/desktop-api/README.md#wayland-cursor-confinement)의
`requestCursorConfinement`는 대기·활성·해제를 구분한다. 승인을 받기 전에 취소될 수 있다.
게스트는 별도의 `desktop.window.cursorConfinement` 권한을 받아야 한다.
취소·문서 교체·창 종료 시 해당 요청을 해제한다. 기존 즉시 가두기 요청은 거부한다.
Weston에서 직접 호출과 WebKitGTK 페이지를 통한 요청·취소·재요청·해제를 확인했다.
물리 포인터 분리나 실행 중 프로토콜 제거는 재현하지 않았다.

### 0.4.1 별도 조사 결과

| 항목 | 구현 및 지원 범위 |
| --- | --- |
| [WebView2 개발자 도구](../../src/NetWiv.Desktop.Windows/README.md#developer-tools-permission) | 허용한 뷰에서 열기만 지원한다. 닫기는 거부하고 열기 요청 성공 후에도 `DevToolsOpen`은 `null`이다. |
| [WebKitGTK·WKWebView](../desktop-webkit-policies.ko.md) | 임의 실행 인수와 일반 자동 완성 정책을 거부한다. 개별 브라우저 설정과 앱 소유 양식의 HTML `autocomplete` 힌트를 사용한다. |
| [Wayland 작업 공간과 트레이](../desktop-wayland-placement.ko.md) | Sway에서 소유 창을 하나로 특정할 때만 .NET 호스트가 작업 공간 번호로 이동을 요청할 수 있다. 트레이 전역 좌표 지정은 거부하며 패널 메뉴를 유지한다. |
| [Windows·Linux 메뉴](../desktop-platform-contracts.ko.md) | 다른 앱 숨기기·모두 다시 보기·서비스는 미지원이다. 파일 하나의 ‘연결 프로그램으로 열기’는 별도 .NET API `IOpenWithDialog`로 지원한다. |
| [Linux 트레이](../desktop-linux-integration.md) | 선택형 X11 백엔드에서 아이콘 진입·이동·이탈, 실제 키 입력과 마우스 입력을 구분한다. 키보드 입력은 패널의 포커스 전달이 필요하다. 기본 AppIndicator에는 적용되지 않는다. |

[Blazor](../../src/NetWiv.Desktop.Blazor/README.md)의
NativeAOT와 트리밍은 명시적 미지원이며 이번 구현 범위에 포함하지 않는다.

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

관리형과 NativeAOT의 기능별 검증 범위는 위 항목에 구분했다. Linux X11은 전용 창
관리자에서, 네이티브 Wayland는 Weston에서 검사했다. Sway 창 이동·복귀와 Waybar의
패널 메뉴 선택은 Sway에서 관리형·NativeAOT로 검사했다. X11 트레이의 키보드 검사는
아이콘에 직접 포커스를 전달했다. 패널 자체의 키보드 탐색과 패널 재시작은 검증하지 않았다.
AppKit 트레이 호스트 교체는
합성 이벤트 기반으로 검사했으며 실제 SystemUIServer 재시작은 확인하지 않았다.
[고정 실행 판정](../desktop-replacement-coverage.json)은 전체 기준을 충족한 경우에만 변경한다.
