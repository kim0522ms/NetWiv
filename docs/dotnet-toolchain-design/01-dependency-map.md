# 의존성 경계와 교체 지도

이 페이지는 [원본 분석 기준](README.md)의 의존성을 기록한다.
현재 제품 경로와 검증 상태는 [툴체인 가이드](../desktop-toolchain.md)와
[기능 목록](../desktop-replacement-coverage.md)을 따른다.

## 원본 구현의 실행 경로

```text
@netwiv/api (현재 private upstream TS 구현 포함)
  -> OS WebView transport
  -> native runtime: sender/document 식별
  -> NetWiv.Core: IPC / ACL / scope / command / resource 정책
  -> Platform.Desktop: JSON + binary, request ID, C ABI v3
  -> netwiv-native: UI queue, LocalRuntime, native resource table
  -> Wry / Tao / Muda / Tray-icon / native plugins
  -> OS
```

근거: [현재 아키텍처](../native-architecture.md),
[`DesktopRuntime`](../../src/NetWiv.Platform.Desktop/DesktopRuntime.cs),
[`runtime.rs`](../../native/netwiv-native/src/runtime.rs),
[`commands.rs`](../../native/netwiv-native/src/runtime/commands.rs).
Rust의 `tauri` 런타임 전체를 현재 제품이 실행하는 구조가 아니다.
기존 C# 보안·command dispatch를 새로 Tauri에서 포팅하는 것은 중복 작업이다.

## Tauri 계열 및 직접 연결 도구

| 구성요소 / 고정 버전 | 현재 역할 | 최종 대체 / 제거 조건 |
| --- | --- | --- |
| wry 0.55.1 | WebView, script, custom protocol, profile/context | OS별 C# WebView host; 생성부터 shutdown까지 동등한 계약 |
| tao 0.36.0 | 창, UI loop, OS event translation | 단일 C# UI dispatcher + OS window adapter |
| muda 0.20.0 | 메뉴 객체, 다중 부착, accelerators | C# 메뉴 graph + OS projection |
| tray-icon 0.25.1 | 셸 tray/status item/AppIndicator | C# tray service + OS ABI |
| global-hotkey 0.8.0 | OS 전역 키 등록·pressed/released | OS별 shortcut service; native Wayland 지원 여부 별도 판정 |
| window-vibrancy 0.6.0 | Windows effects / macOS visual effect view | DWM 및 AppKit 바인딩, 명시적 지원 상태 |
| tauri-utils 2.9.3 | 실제 native 코드의 WindowConfig, Color, effects, enum decoding | 기존 managed config에서 타입이 있는 backend options 생성 |
| tauri-winrt-notification 0.2.1 | notify-rust의 Windows WinRT toast 경로 | C# WinRT ABI projection 및 앱 identity |
| webview2-com / -sys 0.38.2, -macros 0.8.1 | WebView2 ABI 정의·COM closure·동기 pump helper | 공식 SDK metadata에 근거한 정적 COM projection; 비동기 생성 |
| libappindicator / -sys 0.9.0 | GTK tray C 라이브러리 Rust binding | 동일 C ABI 직접 호출; Rust wrapper만 제거 |
| tao-macros 0.1.4 | JNI 함수 등 proc-macro | 데스크톱 새 graph에서 제거; 모바일 대체 구현을 만들지 않음 |
| Tauri runtime 2.11.5 / runtime-wry | 비교 host, 이벤트/IPC/asset 참고 | 기존 .NET Core 유지; 참조 lane 격리 |
| tauri-build 2.6.3 / codegen / macros | 비교 host와 생성 규칙 참고 | Roslyn incremental generator + MSBuild 기존 경로 |
| Tauri CLI 2.11.4 / bundler | 비교·schema·패키징 규칙 참고 | NetWiv.Cli / NetWiv.Build 기존 경로 |
| @tauri-apps/api 2.11.1 + pinned plugin guests | @netwiv/api의 private 구현 | 자체 TS SDK·bootstrap, 새 계약으로 export 재설계 |
| create-tauri-app 계열 | 이 제품의 실행 의존 아님 | 기존 netwiv new / .NET templates 유지; 새 CLI 복제 불필요 |

버전은 최신 릴리스를 추정한 것이 아니라 분석 대상 lock에서 읽은 값이다.
상류 runtime archive 안의 개별 crate 버전과 제품 native lock의 버전은 다를 수 있다.
상류 소스는 알고리즘 참조이며 현재 제품 의존의 증거는 native lock이다.
정확한 소스 식별은 [소스 목록](10-sources.md) 참조.

## Rust 제거를 위해 함께 해소할 구성요소

| 현재 dependency | 대체 방향 | 빠뜨리면 생기는 문제 |
| --- | --- | --- |
| rfd 0.16.0 | IFileDialog / NSOpenPanel·NSSavePanel / GTK dialog | core 교체 후 dialog만 Rust 호출 |
| arboard 3.6.1 | Win32 clipboard / NSPasteboard / GTK selection | ownership·image·HTML 의미 차이 |
| notify-rust 4.11.0 | WinRT / UserNotifications / D-Bus | background task 성공과 표시 성공 혼동 |
| iota_stronghold 2.1.0, stronghold_engine/runtime 2.0.1 | 독립 vault; legacy snapshot codec 제외 | 숨은 Rust runtime 및 암호 보장 누락 |
| iota-crypto 0.23.2, rust-argon2 2.1.0 | 검증된 비-Rust 암호 primitive + 정적 .NET 조합 | 키·서명·KDF의 보안·정확성 누락 |
| image 0.25.10 (PNG/ICO) | OS decoder adapters + 공통 RGBA 계약 | alpha·stride·ICO frame 선택 차이 |
| dirs 6.0.0 | OS known folders / XDG / Foundation | 앱별 저장 위치 변화 |
| serde / serde_json | STJ source generation 또는 명시적 reader/writer | NativeAOT 및 숫자 의미 차이 |
| http / url | 현재 Core 정책 + 명시적 HTTP metadata / URL normalizer | duplicate header, origin, escaping 차이 |
| gtk / webkit2gtk / glib / gio / soup Rust wrappers | C ABI bindings | C#에서 Rust wrapper를 재호출하면 독립 실패 |
| windows / windows-sys / objc2 / block2 / dispatch2 | 정적 COM/PInvoke/ObjC 및 제한 shim | 런타임 코드 생성, retain/release 오류 |
| embed-resource | MSBuild의 Windows manifest/icon/version 리소스 경로 | DLL 제거 후 manifest/DPI/common-controls 유실 |
| getrandom / zeroize / sync·collections 계열 | RNG / zeroing / .NET collections·threading | 보안과 수명 계약 누락 |
| Rust dev-dependencies / oracle crates | 참조 전용 graph로 격리 | 정상 .NET build가 여전히 Rust 설치 요구 |

이 표는 top-level 변경 단위를 정한다. Cargo.lock의 target별 또는 비활성 feature
전이 항목 전부에 C# 프로젝트를 하나씩 만들지 않는다. 최종 검증은 **실제로
선택된 제품 runtime/build graph의 폐쇄성**으로 한다. lock에 이름만 있거나
macOS용 package가 Windows restore에 나타난다는 사실과 실행 의존은 구분한다.

## 무엇을 남기는가

- OS의 WebView2/WKWebView/WebKitGTK, GTK3, GLib, libsoup, AppKit 및 시스템 라이브러리.
- 공식 WebView2Loader 같은 OS 공급자 loader와 .NET NativeAOT의 지원 C/C++ linker.
- 현재 packaging에 필요한 WiX/NSIS 및 해당 OS packaging/signing 도구.
- 현재 SQLite C ABI. 검증된 비-Rust 암호 라이브러리가 필요하면 ABI로 사용할 수 있다.
- TypeScript/frontend bundler. 프런트엔드를 C#으로 바꾸는 요청은 아니다.

따라서 “.NET 툴체인”은 모든 바이너리가 IL이라는 뜻이 아니다.
NetWiv 구현·생성·조율을 .NET이 소유하고, 외부 네이티브 의존은 OS 서비스 또는
제한된 검증 라이브러리로 명시한다. C/ObjC compiler조차 제거하는 것은 이 설계의 목표가 아니다.

## 이미 있는 직접 .NET backend의 재사용 기준

[`Platform.Windows`](../../src/NetWiv.Platform.Windows/WindowsDesktopRuntime.cs)에는
직접 WebView2 선언·callback·COM stream이 있고,
[`Platform.Linux`](../../src/NetWiv.Platform.Linux/README.md)에는
GTK/WebKitGTK LibraryImport가 있다. production 경로는 둘 다 아니다.

재사용 순서는 ABI 선언 검증 → ownership 검증 → 현재 보안 계약 비교 →
작은 단위 추출이다. 과거 smoke의 성공을 현행 document epoch, reparent,
menu alias, child-frame isolation, async cancellation 지원의 증거로 사용하지 않는다.
기존 프로젝트를 새 production backend로 바로 지정하는 단축 경로는 채택하지 않는다.
