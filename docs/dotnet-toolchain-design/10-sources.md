# 고정 소스와 조사 위치

이 목록은 구현·설계의 provenance다. 사용자 장비 inventory나 실행 보고서가 아니다.
상류 최신 branch 대신 프로젝트가 선택한 package bytes와 commit을 기준으로 한다.
요약은 원문 코드를 대량 복사한 것이 아니라 동작과 대체 설계에 대한 분석이다.
실제 포팅 시에는 해당 코드의 license·copyright·NOTICE를 다시 적용해야 한다.

## 분석 기준

- NetWiv: `0ed4cc88b5b2391f13ed90c317ab5d4188539e9c`.
- 제품 native 의존: [Cargo.toml](../../native/netwiv-native/Cargo.toml),
  [Cargo.lock](../../native/Cargo.lock).
- 상류 참조: [upstream-lock.json](../../compatibility/upstream-lock.json).
- Tauri runtime archive: `7cd71369c00978a3783b6ae3e9972358abbe4ae6`,
  SHA-256 `ebb62a9a58aff337611bbc3b5a0764c067d57998312ea49bf799550052fff392`.
- Tauri CLI archive: `8909f221d1515955fc843808032bdc5d62209c96`,
  SHA-256 `1718a576b18e511979ac81f4d40813b74f2a129935260da6af7be1d3fed97d48`.
- build 2.6.3 / API 2.11.1 / utils 2.9.3 pin에는
  `6f6ab1207bb3923c2721fbc67d2fdb1c8deb0c7a`가 사용된다.
  build source archive SHA-256은
  `4f63eb62ceb1498c07c2de31b08ecf7d65ad40f236662e9237adbfa54da968ee`다.
  runtime archive 안의 build/codegen은 runtime reference 계열로 구분한다.

crate source의 기준은 registry archive와 Cargo.lock checksum이다.
`.cargo_vcs_info.json`의 commit은 탐색을 돕지만 Wry/Tao에는 packaging 시
`dirty: true` 표시가 있어 해당 commit checkout과 crate contents가 완전히 같다고
추정하면 안 된다. docs.rs의 versioned source 또는 checksum이 일치하는 .crate를 쓴다.

## Native package checksum

| package | registry archive SHA-256 |
| --- | --- |
| wry 0.55.1 | `186f9871daa55fd9c016578b810d149de58367113db7fb72b462d2323ce19514` |
| tao 0.36.0 | `e9fa4618f999c4249db1681cba0a19b890718f274de7fa93c445d46bd3a8a999` |
| muda 0.20.0 | `cca139e57da4383727f189e43e66e84fa372347027fc996f9f1a007ec0a37996` |
| tray-icon 0.25.1 | `b2b9c52859a94554803ccd4a24b98f74148ebc73b90676d783f3490b1bff9d72` |
| global-hotkey 0.8.0 | `8c386b0a4a70cb2d39fffd74480f985b6f0bfbcb934b6a6b6b7e630e448f242e` |
| tauri-utils 2.9.3 | `3e176a18e67764923c4f1ce66f25ae4abe5f688384d5eb1a0fa6c77f3d90f887` |
| window-vibrancy 0.6.0 | `d9bec5a31f3f9362f2258fd0e9c9dd61a9ca432e7306cc78c444258f0dce9a9c` |
| webview2-com 0.38.2 | `7130243a7a5b33c54a444e54842e6a9e133de08b5ad7b5861cd8ed9a6a5bc96a` |
| tao-macros 0.1.4 | `5f7eeb6d99155545da6150a1795945f16ac9c178deb2a5f2e74d776107bd5849` |
| tauri-winrt-notification 0.2.1 | `f89f5fb70d6f62381f5d9b2ba9008196150b40b75f3068eb24faeddf1c686871` |
| rfd 0.16.0 | `a15ad77d9e70a92437d8f74c35d99b4e4691128df018833e99f90bcd36152672` |
| arboard 3.6.1 | `0348a1c054491f4bfe6ab86a7b6ab1e44e45d899005de92f58b3df180b36ddaf` |
| notify-rust 4.11.0 | `5312f837191c317644f313f7b2b39f9cb1496570c74f7c17152dd3961219551f` |
| iota_stronghold 2.1.0 | `8c0d301c7edbc31494d183b7d24c1bb51d3fb10fce2f3793df1baf45b6988e10` |
| stronghold_engine 2.0.1 | `2fd7371c42e557dd71a7f860bb2ec6b6fdb32f97a97987ccc2435fdd1f3a8615` |
| stronghold-runtime 2.0.1 | `18db7cc51450cefdab5f4990e128dd02c98da6d2992b93ffef8992ac0d2f3ddf` |
| rust-argon2 2.1.0 | `9d9848531d60c9cbbcf9d166c885316c24bc0e2a9d3eba0956bb6cbbd79bc6e8` |

## Tao

기준 repository: [tauri-apps/tao](https://github.com/tauri-apps/tao).
package metadata commit: `e2885f78b5003bbe46e88f01eadb817b8bc5644f`.

| 파일 / symbol | 조사할 핵심 |
| --- | --- |
| [Windows event_loop.rs](https://docs.rs/crate/tao/0.36.0/source/src/platform_impl/windows/event_loop.rs), run_return / EventLoopProxy::send_event | message pump, worker wake, wait deadline, window procedure |
| [Windows runner.rs](https://docs.rs/crate/tao/0.36.0/source/src/platform_impl/windows/event_loop/runner.rs), send_event / dispatch_buffered_events / move_state_to | 재진입 buffering과 phase 순서 |
| [Linux event_loop.rs](https://docs.rs/crate/tao/0.36.0/source/src/platform_impl/linux/event_loop.rs), new_gtk / run_return | GTK signals, event/draw queue, remote GIO activation |
| [macOS event_loop.rs](https://docs.rs/crate/tao/0.36.0/source/src/platform_impl/macos/event_loop.rs), run_return / Proxy | NSApplication, callback retention, CF wake |
| [macOS observer.rs](https://docs.rs/crate/tao/0.36.0/source/src/platform_impl/macos/observer.rs) | run-loop modes, before/after wait, timer |

## Wry

기준 repository: [tauri-apps/wry](https://github.com/tauri-apps/wry).
package metadata commit: `a5bf203a1c8dbb3583588382538d6521655222a8`.

| 파일 / symbol | 조사할 핵심 |
| --- | --- |
| [webview2/mod.rs](https://docs.rs/crate/wry/0.55.1/source/src/webview2/mod.rs), create_environment / create_controller / attach_handlers | 비동기 OS 생성, focus·handler·controller ownership |
| 같은 파일의 attach_ipc_handler / attach_custom_protocol_handler | native Source, custom scheme remap, filters, deferral, UI delivery |
| [webkitgtk/mod.rs](https://docs.rs/crate/wry/0.55.1/source/src/webkitgtk/mod.rs), new_gtk / attach_ipc_handler / reparent | GTK embedding, script registration, 이동 |
| [webkitgtk/web_context.rs](https://docs.rs/crate/wry/0.55.1/source/src/webkitgtk/web_context.rs), register_uri_scheme | context별 등록, request body, WebView ID, response stream |
| [wkwebview/class/url_scheme_handler.rs](https://docs.rs/crate/wry/0.55.1/source/src/wkwebview/class/url_scheme_handler.rs), start_task / stop_task | task pointer+UUID, stop 뒤 response 차단, NSData |
| [wkwebview/class/wry_web_view_delegate.rs](https://docs.rs/crate/wry/0.55.1/source/src/wkwebview/class/wry_web_view_delegate.rs), did_receive | frameInfo/request URL |
| [webview2-com lib.rs](https://docs.rs/crate/webview2-com/0.38.2/source/src/lib.rs), wait_with_pump | 동기 API를 위해 message loop를 중첩하는 이유와 비용 |

## Menus and tray

| 고정 source | 분석 위치 |
| --- | --- |
| [Muda Windows](https://docs.rs/crate/muda/0.20.0/source/src/platform_impl/windows/mod.rs) | AcceleratorTable, AcceleratorTableRef, ParentMenu, MenuChild, subtree membership |
| [Muda GTK](https://docs.rs/crate/muda/0.20.0/source/src/platform_impl/gtk/mod.rs) | menu/widget attachment, accelerator group |
| [Muda macOS](https://docs.rs/crate/muda/0.20.0/source/src/platform_impl/macos/mod.rs) | NSMenu/NSMenuItem, roles, target/action |
| [Muda state_cell](https://docs.rs/crate/muda/0.20.0/source/src/state_cell.rs) | logical shared state와 snapshot feature의 차이 |
| [Tray Windows](https://docs.rs/crate/tray-icon/0.25.1/source/src/platform_impl/windows/mod.rs) | Shell_NotifyIcon, hidden HWND, TaskbarCreated, click/leave |
| [Tray macOS](https://docs.rs/crate/tray-icon/0.25.1/source/src/platform_impl/macos/mod.rs) | NSStatusItem, retained target, template image |
| [Tray GTK](https://docs.rs/crate/tray-icon/0.25.1/source/src/platform_impl/gtk/mod.rs) | AppIndicator, PNG temp icon, menu·tooltip·rect 한계 |

Muda package metadata commit: `87a3560b386243b50812cf0fa2836f3d07062a57`.
Tray-icon: `b09ceda9f7357b4a1f6bc361fd912a7dfca077cc`.

## Support libraries

| 고정 source | 분석 위치 / 주의 |
| --- | --- |
| [Global-hotkey](https://docs.rs/crate/global-hotkey/0.8.0/source/src/platform_impl/) | windows global_hotkey_proc, x11 ignored_mods/register_hotkey, macOS RegisterEventHotKey |
| [Rfd](https://docs.rs/crate/rfd/0.16.0/source/src/backend/) | win_cid file_dialog/dialog_ffi, macOS panel_ffi, GTK gtk_future |
| [Arboard](https://docs.rs/crate/arboard/3.6.1/source/src/platform/) | Windows CF_HTML offset, Linux x11 selection/INCR, Wayland fallback |
| [Notify-rust](https://docs.rs/crate/notify-rust/4.11.0/source/src/) | OS backend 선택; NetWiv adapter가 show 오류를 처리하는 방식은 별도 |
| [WinRT notification](https://docs.rs/crate/tauri-winrt-notification/0.2.1/source/src/lib.rs) | XML/WinRT toast, app identity |
| [Window-vibrancy](https://docs.rs/crate/window-vibrancy/0.6.0/source/src/) | DWM/undocumented Windows 효과, NSVisualEffectView |
| [Tao macros](https://docs.rs/crate/tao-macros/0.1.4/source/src/lib.rs) | Android/JNI 함수 생성; 데스크톱 대체 범위와 구분 |

## Stronghold

| 고정 source | 핵심 |
| --- | --- |
| [iota_stronghold stronghold.rs](https://docs.rs/crate/iota_stronghold/2.1.0/source/src/types/stronghold.rs) | client/snapshot/keystore lock 및 commit/load |
| [snapshot.rs](https://docs.rs/crate/iota_stronghold/2.1.0/source/src/types/snapshot.rs) | bincode state, per-client encrypted state, snapshot write |
| [engine snapshot logic.rs](https://docs.rs/crate/stronghold_engine/2.0.1/source/src/snapshot/logic.rs) | PARTI/version, age envelope, work-factor, sync/rename |
| [engine compression.rs](https://docs.rs/crate/stronghold_engine/2.0.1/source/src/snapshot/compression.rs) | LZ4 encoding/decoding 경계 |
| [rust-argon2 config.rs](https://docs.rs/crate/rust-argon2/2.1.0/source/src/config.rs) | Config::default -> owasp2의 정확한 parameter |

독립 vault는 이 binary format을 구현하는 제안이 아니다.
libsodium 선택의 1차 자료:
[password hashing](https://doc.libsodium.org/password_hashing/default_phf),
[secure memory](https://doc.libsodium.org/memory_management),
[secretstream](https://doc.libsodium.org/secret-key_cryptography/secretstream).
algorithm default가 버전별로 달라질 수 있으므로 명시적 algorithm ID와 parameter를 저장한다.

## Tauri core and tooling

| 고정 source | 핵심 |
| --- | --- |
| [runtime-wry](https://github.com/tauri-apps/tauri/blob/7cd71369c00978a3783b6ae3e9972358abbe4ae6/crates/tauri-runtime-wry/src/lib.rs) | send_user_message, runtime object coordination |
| [ACL resolved](https://github.com/tauri-apps/tauri/blob/7cd71369c00978a3783b6ae3e9972358abbe4ae6/crates/tauri-utils/src/acl/resolved.rs) | Resolved::resolve, get_permissions, recursive permission sets |
| [runtime authority](https://github.com/tauri-apps/tauri/blob/7cd71369c00978a3783b6ae3e9972358abbe4ae6/crates/tauri/src/ipc/authority.rs) | allow/deny/context/scope 판정 |
| [Rust channel](https://github.com/tauri-apps/tauri/blob/7cd71369c00978a3783b6ae3e9972358abbe4ae6/crates/tauri/src/ipc/channel.rs) | direct eval vs fetch queue, sequence/end |
| [API core](https://github.com/tauri-apps/tauri/blob/6f6ab1207bb3923c2721fbc67d2fdb1c8deb0c7a/packages/api/src/core.ts) | transformCallback, Channel ordering, Resource |
| [embedded assets](https://github.com/tauri-apps/tauri/blob/7cd71369c00978a3783b6ae3e9972358abbe4ae6/crates/tauri-codegen/src/embedded_assets.rs) | path traversal, CSP hash normalization, asset generation |
| [macros](https://github.com/tauri-apps/tauri/blob/7cd71369c00978a3783b6ae3e9972358abbe4ae6/crates/tauri-macros/src/lib.rs) | command, generate_handler/context |
| [build](https://github.com/tauri-apps/tauri/blob/6f6ab1207bb3923c2721fbc67d2fdb1c8deb0c7a/crates/tauri-build/src/lib.rs) | build-time config/resources/manifest |
| [CLI build](https://github.com/tauri-apps/tauri/blob/8909f221d1515955fc843808032bdc5d62209c96/crates/tauri-cli/src/build.rs) | setup, hooks, frontend validation |
| [bundler](https://github.com/tauri-apps/tauri/blob/8909f221d1515955fc843808032bdc5d62209c96/crates/tauri-bundler/src/bundle.rs) | bundle_project, package artifact dependency |

## NetWiv의 실제 변경 연결점

| 위치 | 새 설계에서의 역할 |
| --- | --- |
| [DesktopRuntime](../../src/NetWiv.Platform.Desktop/DesktopRuntime.cs) / [RuntimeJson](../../src/NetWiv.Platform.Desktop/RuntimeJson.cs) | C ABI adapter 제거, typed service로 교체 |
| [native runtime](../../native/netwiv-native/src/runtime.rs) / [protocol](../../native/netwiv-native/src/runtime/protocol.rs) | lifetime·queue·document 개념을 managed로 이동 |
| [native IPC](../../native/netwiv-native/src/runtime/ipc.rs) / [script](../../native/netwiv-native/src/runtime/ipc.js) | Linux document 인증 원리 |
| [native resources](../../native/netwiv-native/src/resources.rs) | alias·menu/tray ownership 연구 |
| [Core runtime boundary](../../src/NetWiv.Core/Runtime/IDesktopRuntime.cs) | 과거 public interface도 제거 가능 |
| [Core ACL](../../src/NetWiv.Core/Security/Acl.cs) | 새 explicit guest capability 정책의 출발점 |
| [Core assets](../../src/NetWiv.Core/Assets/FileAssetProtocol.cs) | file scope·Range·MIME 정책 재사용 후보 |
| [API source](../../packages/api/src/core.ts) / [package](../../packages/api/package.json) | upstream guest implementation 의존 제거 |
| [NativeBundler](../../src/NetWiv.Cli/Commands/NativeBundler.cs) | 이미 .NET인 package orchestration 유지·개선 |
| [archival Windows](../../src/NetWiv.Platform.Windows/WebView2/WebView2Interfaces.cs) / [Linux](../../src/NetWiv.Platform.Linux/Native/LinuxNative.cs) | binding 참고; production 완료 증거 아님 |

## OS 및 .NET 1차 문서

- [NativeAOT interop](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/interop):
  static native entry points, native call의 배포 경계.
- [Generated COM](https://learn.microsoft.com/en-us/dotnet/standard/native-interop/comwrappers-source-generation):
  .NET 8+ generated interface/class, runtime IL stub 제거.
- [WebView2 threading](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/threading-model):
  STA·callback·reentrancy·deferral.
- [WebView2 process lifecycle](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/process-related-events):
  browser process exit 및 profile 사용 종료.
- [GTK3](https://docs.gtk.org/gtk3/) / [GLib main loop](https://docs.gtk.org/glib/main-loop.html):
  toolkit event source·context ownership.
- [GLib invoke_full](https://docs.gtk.org/glib/method.MainContext.invoke_full.html):
  inline 가능성과 destroy-notify thread 제약.
- [WebKitGTK URI request](https://webkitgtk.org/reference/webkit2gtk/2.42.4/class.URISchemeRequest.html):
  request/response 소유권 경계.
- [WKURLSchemeHandler stop](https://developer.apple.com/documentation/webkit/wkurlschemehandler/webview(_:stop:)?language=objc):
  stop 이후 task methods 금지.
- [GlobalShortcuts portal](https://flatpak.github.io/xdg-desktop-portal/docs/doc-org.freedesktop.portal.GlobalShortcuts.html):
  session/request, activation/deactivation, user-selected shortcuts.

## 재현 가능한 조사 방법

저장소 밖 임시 폴더에 pinned archive를 내려받아 checksum을 확인하고 source를 푼다.
Cargo registry source가 있으면 cache의 .crate checksum을 lock과 대조하고
source 파일이 archive member와 같은지도 확인한다.
실행 소스와 inactive target/feature source를 구분한다.
조사 과정의 임시 fork·POC·다운로드 archive를 product repo에 추가하지 않는다.

각 분석은 핵심 runtime path에 집중한다. 전체 dependency의 모든 줄을 감사하거나
OS API의 보안 검토를 완료했다는 주장은 아니다. 새 구현에서는 해당 component의
실제 기능을 확장하기 전에 관련 source와 OS minimum-version을 다시 확인한다.
