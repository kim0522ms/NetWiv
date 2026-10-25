# Tauri core·frontend·생성기·빌드 툴체인

이 페이지의 기존 NetWiv 경로는 [원본 분석 스냅샷](README.md)을 가리킨다.
후속 독립 SDK·생성기·CLI의 실제 구성은 [툴체인 가이드](../desktop-toolchain.md),
남은 기능은 [고정 기능 목록](../desktop-replacement-coverage.md)에서 확인한다.

대상은 pinned runtime 2.11.5, API 2.11.1, CLI 2.11.4,
build 2.6.3의 소스다. 이 영역은 상당 부분 이미 NetWiv의 C# 코드가 소유한다.
새 설계는 **과거 Tauri/NetWiv 계약의 호환층을 제거하고 실제 .NET 경로를 정리**한다.
[소스 위치](10-sources.md#tauri-core-and-tooling).

## Tauri runtime / runtime-wry / utils

상류 runtime-wry는 runtime trait의 message를 Tao loop에 전달하고
window/webview/menu/tray 객체를 연결한다. NetWiv는 이미 자체
`LocalRuntime`과 C ABI를 쓰므로 runtime-wry 전체를 별도로 이식하지 않는다.
그 기능은 [공통 런타임](02-runtime-architecture.md)과 세 native backend로 흡수한다.

Tauri core의 중요한 알고리즘은 다음과 같다.

| 알고리즘 | 상류 관찰 | 새 설계 |
| --- | --- | --- |
| capability resolution | 활성 platform 필터 → permission/default/set 확장 → command allow/deny와 scope ID | 기존 managed ACL을 기반으로 typed immutable policy compile |
| permission set | 다른 plugin prefix를 포함해 재귀적으로 확장 | graph DFS에 cycle 진단·depth/size 한도, build-time 오류 |
| runtime authority | command와 window/webview/local/remote origin에 맞는 allowed/denied 항목 판정 | DocumentSession identity와 명시적 endpoint 권한; deny 우선 |
| channel | 작은 값은 eval, 큰 값은 data queue와 fetch, index로 순서 복구, end index | 명시적 stream subscription·sequence·credit flow control |
| assets | asset key lookup, MIME, CSP nonce/hash, file range·scope | NetWiv AssetService 한 곳; OS backend는 transport만 |
| resources | RID table와 type별 ownership | .NET typed object + guest opaque lease token |
| managed state / plugin | Rust state/plugin registration | .NET DI와 static/generated registration |

상류의 app-manifest 존재 여부에 따른 custom-command default 차이는 새 계약에서
제거한다. **guest endpoint는 항상 명시적인 권한이 필요하다.**
starter가 필요한 local document 권한을 생성하되 remote URL은 자동 포함하지 않는다.
trusted backend 직접 호출과 guest 호출의 경로를 구분한다.
권한 누락·알 수 없는 permission·cycle은 build 진단으로 나타내고,
dynamic grant도 document/session 범위와 expiry를 가진다.

현재 native의 tauri-utils 사용은 WindowConfig/Color/effects 등 값 해석이 중심이다.
새 backend는 이미 검증된 `WindowOptions`를 받으므로 native에서 config JSON을
다시 deserialize하거나 tauri-utils 설정 타입을 재현할 필요가 없다.
URL pattern·Rust debug escaping·upstream numeric coercion 같은 기존 호환 코드는
새 계약이 요구하지 않으면 제거 후보다. 일반 URL 보안 규칙과 입력 검증은 남긴다.

## .NET SDK의 새 중심

앱 구성은 .NET Host/DI·options와 조화시키되 OS main thread 조건을 숨기지 않는다.
desktop Run은 main thread에서 pump를 소유하며 IHostedService는 그 전후 수명에
참여한다. desktop을 무조건 `Task.Run`에서 실행하는 hosted-service 패턴을 쓰지 않는다.

제안하는 예시 형태:

```csharp
[STAThread]
static void Main(string[] args)
{
    var builder = DesktopApplication.CreateBuilder(args);
    builder.Services.AddSingleton<WorkspaceService>();
    builder.Commands.AddGenerated<ApplicationCommands>();
    builder.Windows.Add("main", options => options.LoadLocal("index.html"));
    using var app = builder.Build();
    app.Run();
}
```

이는 설계 예시다. 기존 AppBuilder 등을 병렬로 영구 유지하는 두 번째 API가 아니다.
namespaces와 package 이름은 구현 issue에서 확정하되 다음 원칙을 적용한다.

- C# 창/WebView/menu/tray는 typed object로 직접 접근한다.
- mutation은 async 완료·실패·취소를 명시. property getter는 immutable snapshot 또는
  명확히 구분한 async query를 사용한다.
- UI dispatcher의 `Post`와 `InvokeAsync`를 구분한다.
- `IAsyncDisposable` 객체와 disposable event registration을 제공한다.
  handler 등록만 하고 owner를 잃는 global callback ID API를 C#에 노출하지 않는다.
- binary는 byte array JSON 숫자 목록이 아니라 Memory/Stream 계약을 사용한다.
- plugin registration은 compile-time/static이며 assembly scanning과 Reflection.Emit은 없다.
- platform-specific capability는 API 결과 또는 query로 드러낸다.
  아무 일도 하지 않은 mutation을 성공으로 만들지 않는다.

## 프런트엔드 독립

현재 `packages/api/src/core.ts` 등의 facade는 upstream export를 재사용하고,
`scripts/prepare-upstream.mjs`가 private 구현을 준비한다.
consumer가 upstream npm을 직접 설치하지 않아도 source/build는 아직 이를 의존한다.
새 SDK는 직접 구현하며 dependency와 copied private runtime을 제거한다.
Rust 구현을 TypeScript로 옮기는 것이 아니라 browser-facing contract를 새로 정한다.

새 bootstrap은 `__TAURI_INTERNALS__`, Rust plugin command 문자열,
`__CHANNEL__:` sentinel, runtime identity detection을 요구하지 않는다.
한 document에 설치된 NetWiv bridge가 protocol version과 feature를 handshake한다.
module export는 browser 밖에서 import할 수 있어도 invocation은 명확한 unavailable
오류를 반환한다. 앱의 권한 여부를 단순 bridge 존재로 판단하지 않는다.

### IPC envelope

최소 envelope는 protocol major/minor, request ID, endpoint ID, args,
선택적인 binary metadata와 cancellation/stream control message다.
request ID와 resource token은 문자열 또는 명시적 byte encoding을 써 JS의
53-bit integer 정밀도와 포인터 크기에 의존하지 않는다.
source/window/document authority는 guest가 결정하지 않는다.
native transport가 authenticated context로 붙인다.

endpoint schema는 source generator가 C# contract에서 생성한다.
DTO의 nullable, discriminated result, enum, integer/date/binary 의미를 한 번 정의하고
TS client와 STJ context를 같이 생성한다. 64-bit integer는 decimal-string 또는
명시적 bigint codec을 사용한다. JSON number로 조용히 바꾸지 않는다.
arbitrary reflection serializer, 문자열 type name 기반 invocation은 없다.

binary transport는 엔진 capability에 따라 native message 또는 authenticated
protocol body로 전달한다. 작은 JSON과 binary의 전송 경로가 달라도 request state는 같다.
프로토콜 request에는 문서 lease와 one-use payload token을 묶는다.
token만 알면 다른 window의 payload를 읽을 수 있는 전역 data map은 두지 않는다.

### channel → stream

상류 Channel의 `index -> pendingMessages -> end index`는 out-of-order delivery를
복구하지만 소비자가 느릴 때 memory가 계속 늘 수 있다.
새 API는 `AsyncIterable<T>` / C# `IAsyncEnumerable<T>` 또는 명시적 subscription으로
표현하고, sequence와 bounded credit를 사용한다.

consumer는 처리한 batch만큼 credit를 반환한다. producer는 credit 없이 payload를
무제한 축적하지 않는다. subscription cancel, EOF, failure는 각각 terminal message다.
sequence gap·duplicate·지나치게 먼 index는 bounded validation으로 처리한다.
document navigation은 subscription과 buffered payload를 함께 정리한다.
credit frame도 native ingress에서 같은 document/session에 묶어 검증한다.

## tauri-macros / codegen / build 대체

상류 `command`와 `generate_handler`는 Rust 함수 signature를 해석해 argument
추출·dispatch glue를 만든다. `generate_context`와 codegen은 config·assets·ACL을
정적으로 포함한다. embedded_assets는 파일을 수집하고 JS 및 inline script/style의
CSP hash/nonce 처리와 compression metadata를 구성한다.

NetWiv는 기존 Roslyn incremental generator와 Build task를 발전시킨다.

1. C# symbol에서 endpoint/DTO/plugin metadata를 읽는다.
2. duplicate endpoint, unsupported type, async lifetime, DI scope 등을 진단한다.
3. static dispatch table, typed invocation, STJ context를 생성한다.
4. 동일 모델에서 TS client/schema를 출력한다.
5. MSBuild는 asset manifest와 capability 정책을 생성해 assembly resource로 포함한다.
6. runtime은 생성 자료를 읽으며 dynamic load 또는 runtime serializer discovery를 하지 않는다.

source generator는 파일 쓰기·네트워크·native compile을 수행하지 않는다.
MSBuild task가 생성 frontend artifact를 소유하고 incremental Inputs/Outputs를 명시한다.
NativeAOT 바이너리에서 reflection으로 frontend metadata를 추출하지 않는다.
기존 build metadata extraction 또는 compiler-generated schema를 사용한다.

asset pipeline은 정렬된 relative key, 중복/case collision 검사, symlink 정책,
정규화된 CSP 입력 byte, MIME table, content hash를 정의한다.
증분 cache key에는 입력 내용·options·generator version을 포함한다.
timestamp만 같다고 asset을 재사용하지 않는다.
큰 literal C# array를 생성해 컴파일러 메모리를 낭비하지 않고 resource blob과 index로 만든다.

## CLI / bundler

상류 `tauri-cli/build.rs::setup`는 config/identifier/package version을 검증하고,
beforeBuild hook, frontendDist 검사, Rust interface의 build로 이어진다.
bundler의 `bundle_project`는 package type별 backend를 선택하며,
DMG 전에 .app을 준비하는 등 artifact dependency를 처리한다.

현재 NetWiv의 BuildCommand/DevCommand/NativeBundler는 이미 C#에서
dotnet publish와 OS packaging tool을 조율한다.
Cargo를 대체하기 위해 별도의 .NET compiler를 만들 필요는 없다.

```text
config parse + validation
  -> frontend build (명시된 hook)
  -> asset/schema generation
  -> dotnet build/publish (managed | framework-dependent | NativeAOT)
  -> RID asset staging
  -> package resource staging
  -> inner binaries signing
  -> installer/app bundle construction
  -> outer artifact signing + verification
```

새 구성은 `netwiv.conf.json`의 단일 schema version만 받는다.
`src-tauri/tauri.conf.json`, TOML/JSON5 legacy lookup과 Rust runner 옵션은 제거한다.
app options와 deployment options는 분리하고 validation은 package 생성 전에 한다.
default managed, opt-in AOT 및 framework-dependent 선택은 실사용 가치가 있어 유지한다.

dev loop는 frontend readiness → backend launch → file change debounce →
자신이 시작한 process tree 종료 → build → 새 launch 상태기계로 관리한다.
서로 다른 build generation의 결과를 섞지 않고 오래된 결과는 publish하지 않는다.
서브프로세스 시작은 ArgumentList와 명시적 cwd/environment를 사용한다.
실패한 hook/compile/sign을 무시하고 다음 단계로 진행하지 않는다.

Windows manifest/version/icon은 PE 최종 링크 입력으로 넣는다.
MSI/NSIS/AppImage/DEB/RPM/.app/DMG와 기존 App Store packaging 경로의 코드 중
필요한 부분은 유지하지만 Tauri 식 magic-marker patching 같은 방식은
새 build metadata/resource로 교체할 수 있다.
서명 전에 payload가 확정되어야 하며 서명한 바이너리를 나중에 patch하지 않는다.

OS packaging/signing 도구는 계속 사용할 수 있다.
모바일/updater runtime/notarization 확장은 이 전환의 범위가 아니다.

## 의존 제거 판정

새 framework/SDK/template/package consumer graph에서 Tauri npm package,
native Rust binary, Cargo/rustc invocation이 0이어야 한다.
upstream comparison fixtures가 남아 있어도 기본 .NET build와 release가 참조하지 않아야 한다.
기존 generated compatibility inventory는 역사적 자료로 보존하며 새 API를 숨기기 위해
수정하지 않는다. 새 API는 독립 contract tests로 평가한다.
