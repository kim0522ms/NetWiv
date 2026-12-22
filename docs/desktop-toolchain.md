# 독립 .NET 데스크톱 툴체인

이 작업 경로는 `NetWiv.sln`과 `netwiv`이다. C#이 이벤트 수명,
디스패치, IPC 권한, 자산, 도구를 소유하며 Windows/GTK/AppKit ABI를 직접 사용한다.

이 구현이 저장소의 기본 제품 경로다. 루트의 유일한 `NetWiv.sln`은 독립 프로젝트만
빌드한다. 이전 솔루션과 workflow는 `compatibility/legacy`에 실행되지 않는 텍스트로
보존한다. 기존 Core/Platform/CLI, Rust 소스와 이전 frontend는 참조 자료이며 새
제품의 fallback이 아니다. 전환은 개발 preview이며 전체 플랫폼 acceptance 선언이 아니다.

[구현 우선순위와 결과](dotnet-toolchain-design/12-implementation-priorities.ko.md)에서
항목별 동작과 남은 검증을 확인한다. [플랫폼 계약](desktop-platform-contracts.ko.md)은
창·메뉴의 지원 범위, Windows와 Linux의 ‘연결 프로그램으로 열기’, X11의 트레이 입력과
Wayland의 비동기 커서 가두기를 설명한다. [Sway 창 이동](desktop-wayland-placement.ko.md)은
소유 창을 특정할 수 있는 .NET 호스트에서만 제공한다.

이것은 [대체 설계](dotnet-toolchain-design/README.md)를 구현하는 독립 개발 경로다.
기존 API·설정·프로필·Stronghold 파일 형식과 호환되지 않는다. 이전 데이터를
자동으로 열거나 변환하지 않는다. 미구현 기능을 기존 Rust 코드로 우회하지 않는다.

## P0 자동·수동 업데이트

앱별로 서명된 피드를 발행합니다. 설치 파일을 최종 서명한 뒤 피드를 생성하고,
설치 파일을 먼저 배포합니다. 개인 키는 배포 환경에만 보관하고 앱에는 공개 키만
포함합니다. 다음 키 생성은 최초 한 번만 실행합니다.

```sh
openssl genpkey -algorithm EC -pkeyopt ec_paramgen_curve:P-256 -out private.pem
openssl pkey -in private.pem -pubout -out public.pem
netwiv update-feed MyApp.msi --app org.example.myapp --rid win-x64 --version 1.2.0 --url https://downloads.example.org/1.2.0/MyApp.msi --key private.pem --output latest.json
```

출력은 새 파일이어야 합니다. 버전은 앱과 피드에 동일한 자리수의 숫자 버전
(`System.Version`)을 사용합니다. 시험판은 피드와 앱 ID를 분리합니다.
피드와 설치 파일은 HTTPS로 제공합니다. 피드 서명은 OS 코드 서명과 별개입니다.

```csharp
var updater = new DesktopUpdater("org.example.myapp", new Version(1, 1, 0),
    new Uri("https://downloads.example.org/latest.json"), publicKeyPem)
{
    CheckInterval = TimeSpan.FromHours(4),
    AutoDownload = true,
    AutoInstallOnQuit = true
};
builder.Updater = updater; // Build 이전
updater.StatusChanged += status => Console.WriteLine(status.State);
```

앱 실행 시 즉시 확인한 후 지정한 간격으로 반복합니다. 자동 확인에 실패하면
다음 주기에 재시도합니다. 이벤트는 작업 스레드에서도 발생하므로 UI 변경은
디스패처에 전달합니다. 상태 콜백 안에서 다른 업데이트 작업을 동기 대기하지 마세요.
진행률은 `BytesReceived`와 `Release.Size`로 계산합니다.

수동 모드는 위 설정에서 `CheckInterval = null`, `AutoDownload = false`,
`AutoInstallOnQuit = false`로 지정합니다. 아래 호출은 각각 확인, 다운로드,
종료 후 설치 버튼에서 실행합니다. 수동 호출의 실패와 취소는 호출자에게 전달됩니다.

```csharp
var release = await updater.CheckForUpdatesAsync(session.StoppingToken);
if (release is null) return;
await updater.DownloadUpdateAsync(session.StoppingToken);
updater.QuitAndInstall(session);
```

종료 시 서명된 피드와 대조한 설치 파일을 다시 검사합니다. `QuitAndInstall`로
지금 설치를 선택하면 설치 후 다시 실행하고, 일반 종료 시 자동 설치하면 종료 상태를
유지합니다. 재시작 요청은 설치보다 우선합니다. `Installing`은 시도 단계입니다.
다음 기동에서 `updater.LastInstallation`으로 설치 결과를 확인합니다.
`Installed`는 설치 도구의 성공 또는 파일 교체를, `Started`는 대상 버전의
앱 시작 콜백 완료를 뜻합니다.

Windows EXE·MSI, Linux DEB·RPM·AppImage, macOS DMG의 설치·복구 방식과
인증 취소·재부팅·수동 설치 시의 동작은 [업데이트 수명주기](desktop-update-lifecycle.md)를
참고합니다. 업데이트 제어는 C# 호스트가 수행하며 게스트에 자동으로 권한을 부여하지 않습니다.

## 앱 생성과 개발

`netwiv init Demo --framework net10.0`은 WinExe 앱을 만든다. `net8.0`,
`net9.0`, `net10.0` 중 선택한다. 터미널에서 버전을 생략하면 입력을 받고
`--yes` 또는 비대화형 실행은 기본값인 `net10.0`을 사용한다. .NET 8과 9는 Microsoft 지원이 종료되어 기존 앱 호환용으로만 명시적으로 선택한다.
`netwiv --version`은 CLI 버전을 표시하고 `init --version`은 참조할
NetWiv 패키지 버전을 정한다.

패키지 기반 앱은 루트의 `dotnet-tools.json`에 같은 버전의 `NetWiv.Toolchain`을
고정한다. 앱 루트에서 `dotnet tool restore` 후 `dotnet tool run netwiv -- dev`로
실행한다. `--integrate`는 루트나 `.config`에 기존 도구 매니페스트가 있으면
파일을 변경하기 전에 중단한다. `--framework-source`는 패키지 매니페스트를
생성하지 않으므로 소스 트리의 CLI를 사용한다.

기존 Rust 기반 앱은 `maintenance/rust`의 NetWiv Classic과 `NetWiv.Cli`,
`@netwiv/api`를 유지한다. 두 CLI가 같은 명령 이름을 쓰므로 프로젝트마다
하나만 등록한다. 신규 기능은 `main`의 .NET 엔진에서만 개발한다.

`netwiv init Demo --blazor --yes`는 Razor SDK와 내장 카운터 예제로
관리형 앱을 만든다. 별도 템플릿 설치가 필요 없다. Blazor는 NativeAOT
게시와 기존 프런트엔드 통합 모드(`--integrate`)를 지원하지 않는다.

## 개발 중 핫 리로드

`netwiv dev --directory Demo`는 관리형 Debug 앱에서 핫 리로드를 기본으로 켠다.
기존 `--hot-reload`도 같은 동작을 선택한다. 루프를 끝낼 때는 Ctrl+C를 누른다.

| 저장한 내용 | 적용 방식과 상태 유지 범위 |
| --- | --- |
| C# 메서드 본문, Blazor Hybrid의 Razor 마크업 | `dotnet watch`가 지원하는 편집은 실행 중에 반영한다. Razor 문법 오류를 고쳐 저장하면 기존 컴포넌트에서 계속 작업할 수 있다. |
| React 컴포넌트, TSX, CSS 등 개발 서버의 소스 | 개발 서버가 HMR을 처리한다. NetWiv는 창과 서버를 유지한다. React 상태 보존 여부는 Fast Refresh가 해당 변경을 처리할 수 있는지에 달려 있다. |
| 로컬 CSS, 기존 `.razor.css` | 로컬 문서의 스타일시트 링크를 갱신한다. 격리 CSS는 먼저 Razor SDK로 번들을 갱신한다. 입력값과 컴포넌트 인스턴스가 유지된다. |
| 앱의 ASP.NET Core 서버가 제공하는 CSS, `.razor.css` | `dotnet watch`가 브라우저 새로고침 기능으로 갱신한다. `WebViewOptions.Source`로 연 루프백 페이지가 해당한다. 개발 중 HTML 응답에 .NET SDK의 새로고침 스크립트가 추가된다. .NET SDK 8·9에서는 `wwwroot`의 CSS가 자동으로 반영되지 않으므로 페이지를 새로 고친다. |
| 로컬 HTML, JS 등 다른 자산 | 바뀐 자산을 사용하는 로컬 번들의 문서를 다시 연다. 호스트는 유지되고 문서 상태는 초기화된다. |
| IPC 엔드포인트 ID나 직렬화 형식 변경 | 호스트를 재시작해 엔드포인트를 다시 등록한다. SDK가 `endpoints.ts`와 `endpoints.schema.json`을 갱신한다. |
| 프로젝트·앱 설정, 격리 CSS 파일 추가·삭제, CLR에서 적용할 수 없는 편집 | 재빌드하고 앱을 재시작한다. 격리 CSS 파일 구성이 바뀌면 Razor가 요소의 범위 속성도 다시 생성해야 한다. |

로컬 문서는 기본 템플릿처럼 `AssetBundle.FromDirectory`에 실행 파일 옆
`wwwroot`를 전달한다. 개발 중에는 소스의 `assetsDirectory`를 읽는다.
`FromFiles`로 직접 만든 번들은 고정된 상태를 유지한다. Blazor 앱은
[격리 CSS 번들 연결 방법](../src/NetWiv.Desktop.Blazor/README.md#development-and-hot-reload)을 참고한다.

`[dev]` 로그는 호스트 시작, .NET 변경 적용, 스타일 갱신 또는 문서 새로고침
요청까지 걸린 시간과 재시작 이유를 구분한다. 화면 그리기 완료 시간은 측정하지 않는다.
개발 서버의 HMR 결과는 해당 서버 로그에서 확인한다.

### React와 Vite

기존 앱에 Vite와 React 플러그인이 설치돼 있으면 `netwiv.conf.json`에 다음
설정을 병합한다. 기존 `project`와 `assetsDirectory`는 유지한다.

```json
{
  "schemaVersion": 1,
  "frontendContractDirectory": "src/generated",
  "devServer": {
    "command": {
      "fileName": "node",
      "arguments": ["node_modules/vite/bin/vite.js", "--host", "127.0.0.1", "--port", "5173", "--strictPort"]
    },
    "readyUrl": "http://127.0.0.1:5173/"
  }
}
```

템플릿의 Debug 전용 개발 URL 검사 안에서 필요한 엔드포인트에만
`builder.Permissions.AllowOrigin("greet", new Uri("http://127.0.0.1:5173/"));`
처럼 정확한 오리진 권한을 부여한다. 계약 생성만으로는 권한이 생기지 않는다.
에디터나 생성기가 짧은 간격으로 파일을 교체해 마지막 저장을 놓칠 때는
`vite.config.ts`에서 파일 쓰기가 끝날 때까지 기다리도록 설정할 수 있다.

```ts
import { defineConfig } from 'vite'
import react from '@vitejs/plugin-react'

export default defineConfig({
  plugins: [react()],
  server: { watch: { awaitWriteFinish: { stabilityThreshold: 80, pollInterval: 15 } } }
})
```

개발 서버 없이 `beforeBuild`를 쓰면 프런트엔드 소스 변경 시 빌드 명령을
다시 실행하고 결과물의 변경에 따라 스타일을 갱신하거나 문서를 다시 연다.
`frontendContractDirectory`가 있으면 초기 빌드와 계약 변경 시 타입을 먼저 생성한다.

`--no-hot-reload`는 변경마다 재빌드와 재시작을 수행한다.
`--no-watch`는 한 번만 실행한다. `--aot`는 NativeAOT로 다시 게시한 후
실행하며 Blazor Hybrid에는 사용할 수 없다. 이 세 옵션은 각각
`--hot-reload`와 함께 사용할 수 없다.

## 읽기 전용 MCP

`netwiv mcp --directory Demo`는 지정한 폴더를 루트로 stdio 서버를 연다.
생략하면 현재 폴더를 사용한다. 프로젝트 도구의 `directory` 인수는 루트
아래의 상대 경로만 허용한다. 앱 코드나 빌드 훅을 실행하지 않는다.

- `netwiv_project_info`는 기본 설정 파일에서 프로젝트와 자산 위치를 읽는다.
- `netwiv_commands`는 지정된 계약 출력 폴더 또는 프로젝트의 `obj` 아래에서
  최근 생성된 `netwiv-frontend/endpoints.schema.json`을 읽는다.
  소스 변경 후에는 먼저 다시 빌드한다.
- `netwiv_capabilities`는 앱 폴더의 `permissions.json` 작성 규칙을 읽는다.
  런타임에 코드로 부여하는 권한은 포함되지 않는다.
- `netwiv_docs_read`와 `netwiv_docs_search`는 내장된 `toolchain`, `endpoints`,
  `bindings` 문서를 읽거나 검색한다.

## 구성

| 구성 | 책임 |
| --- | --- |
| `NetWiv.Desktop` | typed application/session/window, bounded UI dispatcher, 명시적 endpoint 권한, 문서 수명 |
| `NetWiv.Desktop.Windows` | Win32 메시지 루프, source-generated COM, WebView2, HTTPS local assets |
| `NetWiv.Desktop.Linux` | GTK3/GLib, WebKitGTK 4.1, local URI scheme, native callback 수명 |
| `NetWiv.Desktop.MacOS` | AppKit/WKWebView, `native/netwiv-apple`의 좁은 Objective-C ABI |
| `NetWiv.Desktop.Assets` | 신뢰하는 빌드 출력의 크기 제한 immutable snapshot, MIME/CSP/origin 경계 |
| `NetWiv.Desktop.Services` | 공유 메뉴·네이티브 attachment, 지원하는 OS 서비스 |
| `NetWiv.Desktop.Bindings` | 명시적으로 허용하는 데스크톱 endpoint, 문서 소유 resource와 typed guest API |
| `NetWiv.Desktop.Generators` | 정적 endpoint/plugin 등록, JSON codec, TypeScript·schema 생성 |
| `NetWiv.Desktop.Extensions` | 파일·네트워크·프로세스·저장소·SQLite와 명시적 plugin 수명 |
| `NetWiv.Desktop.Integration` | 단일 인스턴스, 프로토콜·파일 연결, 자동 시작과 재시작 |
| `NetWiv.Desktop.Blazor` | 공식 Razor renderer를 사용하는 managed·untrimmed WebView hosting |
| `NetWiv.Security.Vault` | libsodium C ABI를 사용하는 독립 비밀 저장소 |
| `NetWiv.Toolchain` / `NetWiv.Desktop.Sdk` | 앱 생성·개발 실행·publish·MSBuild 자산 배치 |
| `@netwiv/desktop` | C# 엔드포인트를 호출하는 TypeScript IPC 클라이언트 |

일반 .NET 빌드는 Node나 Cargo를 실행하지 않는다. TypeScript SDK 자체를 수정하는
유지보수 작업에는 Node/npm이 필요하다. 그 결과는 starter의 생성된 JavaScript
resource로 저장한다. macOS shim을 빌드하는 유지보수 작업에는 Apple compiler/SDK가
필요하며, 소비자 NuGet에는 빌드된 shim을 넣어야 한다.

## 로컬 개발

Linux의 `BrowserContextOptions.Language`는 프로세스 전체에서 같은 값을 사용해야 한다.
WebKitGTK는 선호 언어를 전역 상태와 모든 network process에 적용하므로 컨텍스트별
언어 격리를 제공하지 않는다. 처음 생성한 컨텍스트의 선택을 고정하고, 이후 다른 언어는
네이티브 컨텍스트를 할당하기 전에 거부한다. `null`인 엔진 기본값과 명시적 언어는
서로 다른 선택이다. 모든 창·컨텍스트·세션을 종료해도 선택은 유지되며, 다른 언어로
바꾸려면 새 프로세스가 필요하다. 프록시와 프로필 저장소는 계속 컨텍스트별로 적용한다.

.NET 8 이상을 사용한다. 플랫폼별 엔진과 NativeAOT compiler/linker 전제 조건은
계속 필요하다. Rust 제거가 WebView 엔진이나 OS toolkit을 제거하지는 않는다.

```sh
dotnet build NetWiv.sln -c Release
dotnet run --project src/NetWiv.Toolchain -- init artifacts/DesktopDemo --framework-source .
dotnet run --project src/NetWiv.Toolchain -- dev --directory artifacts/DesktopDemo
dotnet run --project src/NetWiv.Toolchain -- build --directory artifacts/DesktopDemo --aot
```

`init --framework-source`는 이 checkout의 새 프로젝트만 참조한다. NuGet 소비자는
`init --version <package-version> --source <feed>`로 package reference와 앱 범위의
`NuGet.Config`를 생성한다. 새 패키지를 배포하기 전에는 검증한 로컬 feed를 지정해야 한다. 이 문서가 공개 feed에 해당
버전이 게시되었다는 뜻은 아니다.

`build` 기본값은 managed self-contained publish다. `--aot`와
`--framework-dependent`는 함께 사용할 수 없다. RID는 `win-x64`, `linux-x64`,
`osx-arm64`다. NativeAOT와 네이티브 ABI shim은 대상 OS에서 빌드·실행하여 검증한다.

`init`과 `init --integrate`는 .NET 8·9·10 NativeAOT의 기본 런타임 버전을 앱 프로젝트에
지정한다. NuGet 복원과 게시가 같은 런타임 팩과 컴파일러를 사용하도록 하기 위해서다.
기존 앱은 `App.csproj`(통합 앱은 `src-netwiv/App.csproj`)의 `TargetFramework`와
`PublishAot` 선언 뒤에 다음 속성 그룹을 추가한 뒤 `netwiv build --aot`를 실행한다.

```xml
<PropertyGroup Condition="'$(PublishAot)' == 'true' and '$(RuntimeFrameworkVersion)' == ''">
  <RuntimeFrameworkVersion Condition="'$(TargetFramework)' == 'net8.0'">8.0.34</RuntimeFrameworkVersion>
  <RuntimeFrameworkVersion Condition="'$(TargetFramework)' == 'net9.0'">9.0.23</RuntimeFrameworkVersion>
  <RuntimeFrameworkVersion Condition="'$(TargetFramework)' == 'net10.0'">10.0.16</RuntimeFrameworkVersion>
</PropertyGroup>
```

명시한 버전은 덮어쓰지 않으며 NuGet 보안 검사는 유지한다.

`build`는 앱 publish다. `bundle`은 선언한 형식의 installer 또는 앱 번들을 만든다.
플랫폼별 외부 packaging/signing 도구가 필요하며, 생성 성공과 실제 설치·실행·제거
검증은 별개다. `bundle --publish-directory <directory>`는 이미 publish한 앱을 사용한다.
이 경로에는 `NetWiv.Desktop.Sdk`가 publish할 때 생성하는 `netwiv.deployment.json`이
필요하다. 화이트라벨 모드에서는 `app.deployment.json`을 사용한다.
schemaVersion 1의 파일은 `runtimeIdentifier`와 `backend`
(`none`, `windows`, `linux`, `macos`)만 선언하며 개인 경로를 포함하지 않는다.
일반 콘솔 앱은 `backend: "none"`으로 사용할 수 있다. SDK 외부에서 만든 게시물은
`DeploymentPayload.Write(directory, rid, backend)`로 실제 대상 정보를 선언한다.
누락되거나 RID와 맞지 않는 선언은 번들 출력 생성 전에 거부한다. `macos` 게시물은
`libnetwiv-apple.dylib`(화이트라벨은 `libdesktop-apple.dylib`)도 포함해야 하며 thin arm64 Mach-O dylib 헤더를 검사한다.
이 검사는 실제 Apple ABI 호출·서명·앱 실행 검증을 대신하지 않는다.

macOS 앱 번들의 실제 apphost/NativeAOT 실행 파일과 네이티브 라이브러리는
`Contents/MacOS`에 둔다. `CFBundleExecutable`이 이 실행 파일을 직접 가리키며
셸 launcher를 거치지 않는다. managed assembly, JSON, `wwwroot`, 선언한 `resources/`
및 자산·리소스 소유권 manifest는 `Contents/Resources`에 둔다. 이 경로는 `NSBundle`이 제공하는 리소스
기준 경로이기도 하다. 새 starter는 번들 안에서 이 기준 경로의 `wwwroot`를 읽고,
번들 밖에서는 기존 publish 폴더를 사용한다. 사용자 작성 시작 코드도 번들에서는
`AppContext.BaseDirectory`가 아닌 이 리소스 기준 경로를 사용해야 한다.
선언한 실행 가능한 리소스 파일은 `Contents/Resources/resources/<선언 경로>`에
있으며 상대 경로와 실행 권한을 유지한다. .NET apphost가 managed 진입점의 실제
경로를 기준으로 runtime을 찾으므로, `MacOS`에는 managed assembly/runtimeconfig/deps의
상대 심볼릭 링크를, `Resources`에는 네이티브 로드 파일의 상대 링크를 둔다.
물리 파일은 한 번만 저장하고, 링크도 번들 서명에 포함한다. SDK/도구만 읽는 배포
대상 manifest는 리소스 기준 경로에 둔다.
publish 폴더의 별도 `.dSYM` 디버그 심볼 번들은 앱 번들에 포함하지 않는다.
현재 검증한 로드 구성은 .NET apphost/CoreCLR, NetWiv Apple shim 및 해당 native
라이브러리다. 라이브러리가 `@loader_path` 기준으로 인접한 별도 데이터 파일을 찾는
동작은 자동으로 재작성하지 않는다. 그런 데이터는 선언한 리소스 기준 경로를 해당
라이브러리에 명시적으로 전달해야 한다. 선언한 `resources/` 안의 실행 파일과 데이터는
같은 상대 경로를 유지한다.

macOS의 실제 실행 검증은 ad-hoc 서명으로 수행했다. `deployment.macOS.signingIdentity`에
실제 identity를 지정하면 timestamp와 hardened runtime 옵션을 사용하며, 필요한 권한은
`deployment.macOS.entitlements` 파일로 제공한다. managed JIT 실행에는 hardened runtime의
[`com.apple.security.cs.allow-jit`](https://developer.apple.com/documentation/bundleresources/entitlements/com.apple.security.cs.allow-jit)
권한이 필요하다. .NET apphost를 다시 서명할 때 권한이 자동으로 유지된다고 가정하지
말아야 한다([.NET runtime 안내](https://github.com/dotnet/runtime/issues/113707)). 필요한
최소 권한과 라이브러리 검증 조건은 배포 앱별로 검토하고, 실제 배포 identity로 실행을
검증해야 한다. ad-hoc 실행 성공은 이 검증을 대신하지 않는다.

`plugin init`은 정적 등록과 명시적 권한 helper가 있는 .NET plugin을 생성한다.
`completions`는 shell completion을 출력하고 `info`는 프로젝트 설정을 확인한다.
`icon`은 설치된 ImageMagick 도구를 사용해 PNG/ICO/ICNS를 만든다. 소비자 앱의
실행에 이 개발 도구가 필요한 것은 아니다.

`plugin install <name> --entry Namespace.Registration` adds an explicit package
(`--package` and literal `--version`) or project (`--project`) reference to the
configured host. With central package management, omit `--version` to use
an existing central version, including conditional versions. A conflicting
explicit version fails. For a new package, supply `--version` and the CLI
adds a project-local `PackageVersion`. Shared `Directory.Packages.props`
files stay unchanged. `plugin remove <name>` removes only that CLI-owned
reference and its local version. The editor reads UTF-8 or BOM-marked UTF-16,
literal project references and paths rooted at `$(MSBuildProjectDirectory)`
or `$(MSBuildThisFileDirectory)`. It does not execute MSBuild expressions.
Registration is generated as direct C# calls; normal build/restore resolves the
reference. No guest permissions are granted. Generated starters call
`InstalledPlugins.Install(builder)` once and dispose its returned asynchronous
lifetime even if startup fails. Custom application entry points must wire that
generated call and lifetime explicitly; the command does not rewrite them.

로컬 feed는 PowerShell 7에서 `pwsh -File scripts/pack-desktop.ps1 -Platform windows`
처럼 만든다. `linux`, `macos`, `all`을 선택할 수 있다. macOS를 포함하면 실제
빌드된 Apple shim이 필요하며, 없으면 packing 전에 실패한다. 선택형 vault는
검증한 해당 RID의 `-SodiumLibraryPath`를 제공할 때만 포함한다. 이 스크립트는
native library를 다운로드하지 않으며 패키지를 공개 feed로 업로드하지 않는다.
기본 버전은 `Directory.Build.props`에서 읽는다. `-Version`을 지정하면 모든 패키지·assembly와 설치된 CLI의 기본 starter 버전에 적용된다.
all-RID vault는 `-SodiumNativeAssetsDirectory`의 완전한 `runtimes/` tree가 필요하다.

## WebView별 브라우저 정책

Windows에서는 [개발자 도구](../src/NetWiv.Desktop.Windows/README.md#developer-tools-permission)를
허용한 뷰에서 `SetDevToolsAsync(true)`로 열 수 있다. 닫기는 거부하며
`DevToolsOpen`은 열기를 요청한 뒤에도 `null`이다.
[Linux와 macOS의 WebKit 정책](desktop-webkit-policies.ko.md)은 임의 실행 인수와
브라우저 전체 자동 완성 정책을 거부한다. 개별 뷰의 설정과 HTML 양식 힌트를 사용한다.

`WebViewOptions.JavaScriptEnabled`는 페이지의 스크립트 정책이다. Linux는
[WebKitGTK의 스크립트 마크업 설정](https://webkitgtk.org/reference/webkit2gtk/stable/property.Settings.enable-javascript-markup.html)을
사용해 파싱 시 스크립트 요소와 이벤트 특성을 제거한다. macOS는 탐색 시
`allowsContentJavaScript`를 설정한다. 호스트가 명시적으로 실행하는 코드는
별도로 동작한다. 신뢰하지 않는 페이지에는 별도로 권한을 제한한다.

`ZoomHotkeysEnabled`는 Windows·Linux에서 Ctrl, macOS에서 Command와
`+`, `-`, `0` 조합을 제어한다. 생략하면 엔진 기본값을 사용한다.
`SetZoomAsync`는 키 설정과 별개다. macOS 13.3 이상은 `DevTools = true`로
검사를 허용한 뒤 Safari 개발자 메뉴에서 대상 WebView를 선택한다. WKWebView의
Inspector 직접 열기·닫기는 지원하지 않는다. macOS 14 이상에서 영속 프로필은
`BrowserContextOptions`의 `Ephemeral = false`와 앱별 `ProfileId`로 구분한다.
임의 저장 경로와 언어 재정의는 거부하며 시스템 언어를 사용한다.

Linux·macOS에서 파일 경로가 필요하면 `desktop.dialog.file` 권한으로
`api.dialog.selectFiles({ kind: 'OpenFiles' })`를 호출한 뒤 선택 항목을
같은 클라이언트의 `api.getFilePath`에 전달한다. 브라우저에서 임의 생성한
`File`은 허용하지 않는다. 파일 자체에 대한 읽기·쓰기 권한은 별도로 필요하다.

Windows에서 확장 로드를 허용하려면 컨텍스트에 `BrowserExtensionsEnabled = true`를
설정하고 .NET 호스트에서 `await view.AddBrowserExtensionAsync(folder)`를 호출한다.
`manifest.json`이 있는 신뢰하는 로컬 절대 경로만 지정한다. 영속 프로필은 설치한
확장을 유지한다. [Windows 창과 WebView 설정](../src/NetWiv.Desktop.Windows/README.md)을 참고한다.

## 배포용 IPC 식별자와 웹 자산

기본 IPC는 원래 이름을 쓴다. 아래 설정은 Release에서 생성된 명령, 이벤트와
명시적으로 선택한 DTO 필드의 이름을 바꾸고 웹 자산을 앱에 내장한다.
`whiteLabel`, `ipc.identifierMode`, `protectAssets`는 각각 독립적이다.
Debug에서는 기존 이름과 디렉터리 기반 개발 서버를 사용한다.

```json
{
  "schemaVersion": 1,
  "assetsDirectory": "dist",
  "frontendContractDirectory": "obj/contract",
  "beforeBuild": {
    "fileName": "node",
    "arguments": ["node_modules/vite/bin/vite.js", "build"]
  },
  "deployment": {
    "ipc": { "identifierMode": "opaque", "unresolvedReferences": "error" },
    "protectAssets": true
  }
}
```

1. 앱별로 암호학적 난수 32바이트를 Base64 한 줄로 인코딩해 프로젝트 밖의
   `ipc.seed`에 보관한다. 빌드 프로세스의 `NETWIV_IPC_SEED_FILE`을 해당 파일의
   절대 경로로 설정한다. 서로 호환되어야 하는 빌드는 같은 시드를 사용한다.
2. Vite와 TypeScript를 개발 의존성으로 설치한다. 아래 플러그인은 생성 파일과
   같은 디렉터리의 스키마와 내부 계약을 읽는다. 소스맵은 끈다.
3. 기존 앱에서는 등록, 권한, 정책, 한도, 직접 호출과 이벤트 송수신의 원문
   문자열을 생성 참조로 바꾼다. 보호 번들을 쓰는 기존 앱은 자산을
   `AssetBundle.FromApplication(typeof(Program).Assembly, resourceDirectory)`로 읽는다.
   웹 자산은 별도 Content나 EmbeddedResource로 중복 포함하지 않는다.
4. 앱 루트에서 `netwiv build --aot` 또는 `netwiv build`를 실행한다. CLI는
   호스트 계약 생성, Vite 빌드, 게시를 순서대로 실행한다. 직접 게시할 때는
   같은 RID와 Release 구성으로 `dotnet build -p:NetWivGenerateFrontendOnly=true`를
   실행한 뒤 Vite를 빌드하고 게시한다. opaque 관리형 앱에는 자체 포함 배포와
   `PublishTrimmed=true`가 필요하다. 트리밍을 지원하지 않는 Blazor Hybrid는
   named를 유지한다. 이전 일반 배포본과 다른 빈 출력 폴더를 사용한다.

```js
// vite.config.mjs
import { netwivIpc } from '@netwiv/desktop/vite'
export default { plugins: [netwivIpc({ contract: './obj/contract/ipc.contract.json' })] }
```

```csharp
using NetWiv.Desktop.Generated;
DesktopEndpoints.Register(builder.Endpoints);
builder.Permissions.AllowLocal(DesktopEndpoints.Commands.loadLibrary);
builder.Permissions.AllowBackend("session", DesktopEndpoints.Commands.loadLibrary);
builder.Endpoints.SetJsonLimits(DesktopEndpoints.Commands.loadLibrary, requestBytes: 1048576);
```

```ts
import { createCommands, eventIds, fieldIds, requireContract } from './obj/contract/endpoints'
requireContract(serverFingerprint)
const commands = createCommands(client)
await commands.loadLibrary({ [fieldIds.libraryKey]: key })
subscribe(eventIds.libraryChanged)
```

명령명에 점 등 C# 식별자에 쓸 수 없는 문자가 있으면 내부 계약의
`commandMembers`에서 생성 멤버를 찾는다. `permissions compile`에도
`--contract obj/contract/ipc.contract.json`을 주면 생성 상수를 사용한다.
정적 named import와 점 표기, 문자열 리터럴 인덱스만 지원한다. 명령 객체를
넘기거나 열거하거나 동적 키로 호출하면 빌드 오류가 발생한다. 직접 만든
라우터, 수동 등록, 정책 목록, 응답 검증기, 원격 API는 앱이 관리한다.
앱이 별도 공개 API를 제공할 때는 생성 명령과 구분해 등록한다.

공용 모듈에서 명령 객체를 내보낼 때는 Vite에 모듈 경로와 내보낸 이름을 지정한다.
경로는 빌드 작업 디렉터리 기준이거나 절대 경로다. named 빌드는 원본을 사용한다.

```js
netwivIpc({
  contract: './obj/contract/ipc.contract.json',
  sharedClient: {
    module: './src/backend.ts',
    name: 'backend',
    events: ['onBackendEvent']
  }
})
```

```ts
// src/backend.ts
import { createCommands } from '../obj/contract/endpoints'
import { transport } from './transport'
export const backend = createCommands(transport)
export function onBackendEvent(name: string, handler: (payload: unknown) => void) {
  return transport.listen(name, handler)
}

// src/view.ts
import { backend, onBackendEvent } from './backend'
await backend.loadLibrary({ key })
onBackendEvent('libraryChanged', refresh)
```

공용 객체는 `export const`와 생성된 `createCommands`로 선언한다. 호출부는 직접
named import하며 별칭, 정적 인덱스와 `Object.hasOwn(backend, 'loadLibrary')`도
지원한다. 전송 계층은 전달받은 endpoint.id와 이벤트 ID를 그대로 사용한다.
원격 HTTP·WebSocket 양쪽에도 같은 계약이 필요하다. 권한은 별도로 검사한다.

`events`에는 첫 인자가 이벤트명인 함수만 등록한다. `[assembly: EventPayload(...)]`로
선언한 이벤트를 문자열 리터럴, 같은 모듈의 문자열 리터럴 const 또는 생성된
`eventIds.libraryChanged`로 전달한다. 등록한 함수끼리 첫 인자를 그대로 전달할 수 있다.
v2에서 다른 등록 함수를 감싼 함수는 받은 처리기를 추적한 이벤트 데이터로만 호출해야 한다.
처리기를 저장하거나 앱이 만든 데이터로도 호출하면 빌드 오류다. 전송 계층을 직접 부르는
함수도 원래 멤버 이름을 적은 객체가 처리기에 닿으면 빌드 오류다. 클래스 인스턴스,
가져온 JSON 파일, 문자열로 적은 JSON, 외부 라이브러리를 거친 값처럼 추적하지 못하는 흐름도
있으므로 전송 계층에서 받은 값만 처리기에 넘겨야 한다.
등록되지 않은 이벤트명, 동적 키, 함수 자체를 다른 곳에 넘기는 코드는 빌드 오류다.
앱이 직접 이벤트 프레임을 만들 때는 `DesktopEndpoints.Events`를 사용한다.
일반 JSON 안의 name은 바뀌지 않는다.

`[IpcField]`는 IPC에서만 JSON 속성 이름을 바꾼다. 공유 JsonContext를 쓰는 경우에도
저장·내보내기·외부 API는 원래 키를 쓴다. 프리셋은 기존과 같이 Metadata 모드와
루트별 JsonSerializable 선언이 필요하다. 확장 데이터가 있는 DTO는 지원하지 않는다.
사전 키와 다형성 판별자는 유지한다. 기본 설정에서는 명명 인수도 유지한다.

저장 키를 실행 파일에 유지해야 한다면 `[IpcField("libraryLookup"), JsonPropertyName("library_key")]`처럼
별도 IPC 식별자를 선언한다. `fieldIds.libraryLookup`은 named 빌드에서 `library_key`,
opaque 빌드에서 생성된 ID다. 같은 식별자는 앱 전체에서 같은 저장 키를 가리켜야 한다.
기본 설정에서는 입력과 응답 모두 `fieldIds`로 접근한다. 별칭을 생략하면 저장 키 자체가
감사 대상이므로 실행 파일이나 웹 자산에 남아 있으면 엄격 감사가 실패한다.

### 명명 인수와 DTO 자동 변환

`deployment.ipc`에서 두 옵션을 독립적으로 선택한다. `argumentMode`의 기본값은
`named`, `fieldMode`의 기본값은 `explicit`이다. 자동 변환은 opaque 빌드에서만
적용한다. 일반 Debug 빌드는 원래 이름을 사용한다. 호스트, 생성기, SDK, Vite
플러그인을 함께 갱신하고 계약과 웹 자산을 다시 생성한다.

```json
{
  "deployment": {
    "ipc": {
      "identifierMode": "opaque",
      "argumentMode": "opaque",
      "fieldMode": "all",
      "unresolvedReferences": "error"
    }
  }
}
```

* `argumentMode: "opaque"`는 `NamedArguments = true`의 각 최상위 인수에 명령별
  전송 키를 할당한다. 서비스, 컨텍스트, 취소 토큰과 바이너리 본문은 제외한다.
  원문 키, 누락, 중복, 알 수 없는 인수는 거부한다. DTO의 null과 미등록 멤버
  처리, 64비트 정수 인코딩 등은 선택한 직렬화 계약을 따른다.
* `fieldMode: "all"`은 정적 DTO의 JSON 이름별로 키를 생성한다. 같은 이름은
  여러 DTO에서 같은 키를 쓴다. `[IpcField("alias")]`는 별도 식별자를 지정하며
  `[IpcFieldIgnore]`는 해당 멤버 이름을 유지한다. 둘을 함께 지정하면 NWD005다.
  사전은 값만 변환한다. `object`, `JsonElement` 내부와 확장 데이터 DTO의 직접
  멤버는 변환하지 않으며 NWD006으로 알린다. 확장 데이터 DTO에 선언된 중첩 DTO의
  내부는 변환하고, 선언하지 않은 추가 속성은 이름과 값을 그대로 전송한다.
  다형 응답의 한 변형이 확장 데이터 DTO이면 다른 변형의 변환된 멤버를 읽는 코드는
  모호하므로 빌드가 실패한다. 그 멤버와 하위 DTO의 변환된 멤버에
  `[IpcFieldIgnore]`를 지정한다.
  기존 프리셋의 확장 데이터 제한은 유지한다.

```ts
// sharedClient로 등록한 backend를 직접 import한 모듈
const hit = await backend.SEARCH({ filter: { keyword: 'abc' }, limit: 5 })
if (hit) show(hit.displayTitle)
onBackendEvent('changed', payload => show(payload.displayTitle))
```

두 옵션을 켜면 위의 `filter`, `keyword`, `limit`, `displayTitle` 모두 전송 시
바뀐다. 생성된 TypeScript는 원래 이름을 노출하며 Vite가 해당 호출과 연결된
속성 접근을 빌드 중 변환한다. 일반 객체와 저장용 JSON은 별도로 취급한다.
이벤트는 서버에서 `DesktopEndpoints.EventMetadata<T>(DesktopEndpoints.Events.changed)`로
직렬화한다. 프런트엔드는 두 번째 인자에 인라인 함수나 추적 가능한 핸들러를 넘긴다.

v2에서 `sharedClient`를 설정하면 Vite 플러그인이 공용 클라이언트에서 가장 가까운
`tsconfig.json`으로 앱 소스를 분석한다. `references`가 있으면 공용 클라이언트를
포함한 참조 프로젝트를 찾는다. 모듈 간 추적에는 호출부와 함수 정의가
같은 프로젝트에 포함되어야 하고, 경로 별칭이 Vite와 같은 파일을 가리켜야 한다.
프로젝트가 없으면 파일 안에서만 분석한다.
변환된 함수는 IPC 데이터에만 쓸 수 있다. 저장본처럼 앱이 만든 데이터가 같은 함수나 같은 접근에
닿으면 빌드 오류이므로 함수를 나눈다. 변환된 함수를 `import()`로 꺼내거나 네임스페이스 전체로
다루는 코드, 프로젝트에 없는 JS와 `.vue`·`.svelte` 파일에서 공용 클라이언트나 변환된 함수를
가져오는 코드도 빌드 오류다. 이런 파일에서는 프로젝트에 포함된 모듈이 만든 결과를 가져온다.
`*.test.*`, `*.spec.*`, `*.stories.*`, `__tests__`, `__mocks__`의 코드는 번들에 들어가지 않으므로 분석에서 뺀다.
DTO 배열은 `map`, `filter`, `find`, `at`, `slice`, `sort`와 `for...of` 등을 추적하며 `reduce`와 `concat`은 지원하지 않는다.
UI 컴포넌트에는 DTO 대신 화면에 쓸 값을 넘긴다. 재귀 함수는 DTO에서 읽은 값을 반환해야 한다. 예를 들어 아래 함수는 다른 모듈에서
이름을 지정해 가져와도 된다.

```ts
export function readTitle(hit: SearchHit) {
  return hit.displayTitle
}

// 호출부
const title = await backend.SEARCH({ filter: { keyword }, limit: 5 }).then(readTitle)
```

요청은 리터럴, IPC 전용 상수와 생성 함수, 정적으로 해석되는 스프레드, 배열,
판별자가 명확한 다형성 객체를 지원한다. 여러 호출에서 같은 요청을 쓰려면
각 속성의 전송 키가 일치해야 한다. 결과는 함수 인수·반환값, `await`, `.then`,
`Promise.all`과 `Promise.allSettled`의 배열 구조 분해, 정적 속성 접근, 배열 순회와
`for await`를 따라간다. 등록한 이벤트 함수가 프레임 안의 데이터를 다른 핸들러에
넘기면 프레임과 내부 데이터의 키를 따로 분석한다.

같은 함수로 일반 JSON과 IPC DTO를 함께 처리하거나, DTO 전체를 React 상태나
추적할 수 없는 콜백에 넘기거나, 동적 키로 읽거나, 다른 객체에 펼쳐 넣으면
빌드가 실패한다. 오류에는 추적이 끊긴 파일과 행·열이 표시된다. SDK는 속성별
복사 코드를 생성하지 않는다. 원시 전송 API의 인수와 임의의 JSON 문자열에는
변환이 적용되지 않는다. Vite는 출력에 원래 이름과 전송 키가 짝지어진 리터럴
대응표가 있는지 검사한다. 최종 배포물에는 기존 CLI 감사도 실행한다.

사용자 정의 검증기는 빌드 시 아래처럼 생성한다. 공용 클라이언트에서 요청을 전송하기
직전과 응답·이벤트·스트림 항목을 앱으로 전달하기 직전에 **전송 키 기준**으로
검증한다. 참조는 같은 스키마의 `definitions`에서 해석한다. 원격 HTTP와 WebSocket도
같은 규칙을 사용한다. 브라우저에 포함하는 검증 코드에는 전송 ID와 전송 키만 쓴다.

```js
// Node 빌드 스크립트
import { readIpcContract } from '@netwiv/desktop/vite'
const { contract, schema } = readIpcContract('./obj/contract/ipc.contract.json')
const search = schema.endpoints.find(e => e.id === contract.commands.SEARCH)
// search.request, search.result, schema.events[contract.events.changed]
```

자동 변환의 내부 계약은 v2다. `arguments`는 명령별 인수표이고 `logicalKeys`는
전송 키에서 원래 이름으로 가는 표다. 두 표와 시드는 빌드 전용이다. 전송 스키마와
키 대응의 해시가 지문에 반영된다. 플러그인과 `readIpcContract`는 생성 모듈,
스키마와 키 대응이 일치하는지 확인한다.

브라우저와 서버를 별도로 배포하면 앱이 첫 요청 전에
`DesktopEndpoints.ContractFingerprint`와 프런트엔드 `contractFingerprint`를 교환하고
`DesktopEndpoints.RequireContract` 및 `requireContract`로 검사한다. 불일치 시
호출을 차단하고 새로 고침 또는 맞는 버전을 안내한다. 자동 재전송하지 않는다.
지문은 호출 종류, ID, 입력·출력과 직렬화 규칙을 담은 생성 스키마를 기준으로 한다.
시드 교체나 롤백 때도 같은 검사를 한다. 인증과 권한 검사는 별도로 유지한다.

### 산출물 검사

```sh
netwiv audit --published ./published --contract obj/contract/ipc.contract.json --strict
```

일반 빌드에서 노출 기준을 측정할 때는 `--strict`를 생략한다. 기본 출력은
종류별 UTF-8·UTF-16LE 고유 수와 출현 수, 미검사 수다. `--details`는 원문과
경로, 위치를 출력하므로 비공개 로컬 터미널에서만 사용한다. 진단에 필요한
ID 역조회는 내부 계약의 commands, events, fields에서 한다. 시드, 계약표,
개발 스키마와 소스맵은 배포물에 포함하지 않는다. 설치 파일은 해제 후에도 검사한다.

자동 변환 대상의 원래 이름은 저장·외부 API에도 쓰일 수 있어 `logical-key`로
별도 집계한다. 해당 이름만으로는 엄격 감사가 실패하지 않는다. 전송 키와 원문을
직접 연결하는 리터럴 표(`key-map`), 알려진 명령의 JSON 요청에 남은 원문 인수
(`named-argument`)는 실패한다. 동적으로 조립한 대응표까지 식별하거나 실행 파일
전체의 원문 부재를 보장하지 않는다.

검사는 ZIP, gzip, Brotli와 내장 보호 번들을 열어 본다. 전체 512 MiB, 32,768개
항목, 중첩 5단계 한도를 넘거나 읽을 수 없는 영역, 인식한 미지원 압축 파일은
미검사로 처리한다. 엄격 모드는 누락, 미검사, 금지된 원문과 디버그 파일에서
실패한다. 짧은 부분 일치는 경고로 구분한다. 바이트 검색은 임의의 외부 포맷,
인코딩과 실행 중 생성되는 문자열을 모두 판별할 수 없다.
빌드 경로 검사에서 Emscripten의 UTF-8 `HOME:"/home/web_user"` 항목과
Windows Sandbox의 독립된 UTF-16LE `C:\Users\WDAGUtilityAccount\Desktop` 문자열은
제외한다. 두 경로의 하위 파일과 소스맵은 계속 검사한다. macOS용 .NET 런타임
바이너리에 들어 있는 `/Users/runner/work/1/s/src/` 아래 런타임 소스 위치도 제외한다.

보호 번들은 웹 파일별로 Brotli 압축과 AES-256-GCM 인증 암호화를 적용하고
요청 시 복호화한다. 앱이 로컬에서 읽을 수 있도록 번들 키도 함께 배포한다.
배포본 분석이나 WebView 관찰로 웹 코드와 전송 ID를 복원할 수 있다.
비밀값은 웹 자산에 넣지 않는다. IPC 빌드 시드는 번들 키와 독립적이다.

## 배포 폴더 화이트라벨

앱의 `netwiv.conf.json`에서 기존 설정을 유지한 채 아래 항목을 추가하거나 변경한다.
CLI와 앱의 SDK 및 런타임 패키지 모두 이 옵션을 지원하는 같은 버전을 사용한다.

```json
{
  "schemaVersion": 1,
  "application": {
    "name": "Example Desktop",
    "executableName": "ExampleApp",
    "identifier": "com.example.desktop"
  },
  "deployment": { "whiteLabel": true }
}
```

기본값은 `false`다. 활성화하면 다음과 같이 게시한다.

| 명령 | `artifacts/<rid>/` 아래 기본 출력 |
| --- | --- |
| `netwiv build` | `managed-white-label/` |
| `netwiv build --framework-dependent` | `framework-dependent-white-label/` |
| `netwiv build --aot` | `aot-white-label/` |

관리형 앱은 .NET 단일 파일 게시로 관리형 DLL을 실행 파일에 묶는다. 앱이
어셈블리 파일 경로나 별도 DLL에 의존한다면 실행을 확인한다. 직접 `dotnet publish`를
호출할 때는 관리형 앱에 `-p:PublishSingleFile=true`를 준다. NativeAOT와 Blazor의
기존 제약은 그대로 적용된다. 네이티브 라이브러리와 자산은 별도 파일로 남는다.

`bundle`도 같은 설정을 사용한다. `--publish-directory`에는 같은 모드로 게시한
디렉터리를 지정한다. 다른 모드의 출력과 섞지 않는다. 게시물 내부의 파일명과
디렉터리명에 대소문자 구분 없이 `netwiv`가 남으면 실패한다. 앱에서 직접 지정한
이름이나 리소스는 앱에서 변경해야 한다. 기본 제품명은 실행 파일명을 따른다.

`app.assets.json`, `app.deployment.json`, `resources/.app-resources.json`과
`wwwroot/_desktop-bridge.js`, `wwwroot/_desktop-bridge/`는 예약 경로다.
SDK는 게시용 어셈블리 복사본의 엔진 이름과 참조를 `AppWeb`으로 바꾼 뒤
NativeAOT 컴파일 또는 단일 파일 번들링을 실행한다. 소스와 NuGet 캐시는 그대로 둔다.
강력한 이름으로 서명한 엔진 참조 어셈블리는 변경하지 않고 게시를 거부한다.
디버그 심벌은 빌드 디렉터리에 보관한다. macOS 패키지를 만드는 경우
`native/netwiv-apple/build.sh`가 생성한 일반용과 화이트라벨용 dylib가 모두 필요하다.

| 게시된 런타임 | 화이트라벨 값 |
| --- | --- |
| Windows 로컬 오리진 | `https://appweb.localhost` |
| Linux 및 macOS 로컬 오리진 | `appweb://app` |
| IPC 브리지 및 준비 이벤트 | `__APPWEB_DESKTOP__`, `appweb:desktop-ready` |
| 모듈 URL | `appweb-desktop.js`, `appweb-desktop/` |

`AssetBundle.FromDirectory`가 모듈 URL을 예약 경로에 연결한다. 자체 자산 서버에서도
이 매핑을 제공한다. SDK는 배포할 HTML 및 JS에서 브리지, 오리진, 기본 템플릿 문구와
모듈 경로를 치환하고 실제 게시한 바이트로 자산 해시를 계산한다. 별도로 SRI나
CSP 해시를 사용하면 치환 후의 내용에 맞춰 생성해야 한다.

전환 시 WebView 오리진이 달라진다. 새 오리진은 이전 LocalStorage와 IndexedDB를
읽을 수 없으며 엔진은 이 데이터를 복사하거나 삭제하지 않는다. 로컬 문서 권한은
`AllowLocal`을 사용하고 앱이 직접 정의한 오리진 제한은 새 주소에 맞춰 설정한다.

같은 DB에서는 일반·화이트라벨 양쪽의 SQLite 이력을 검증하고 누락된 기록만 채운다.
이미 실행한 버전의 SQL은 다시 실행하지 않는다. 이력 충돌 시 전체 트랜잭션을
취소한다. 과거에 중복 생성된 사용자 데이터는 임의로 삭제하지 않는다.
단일 인스턴스와 Linux 프로필은 이전 두 모드의 잠금을 모두 사용한다. OS 등록
기록의 소유권을 확인하며, 이전 업데이트 캐시는 크기와 해시가 일치할 때만 재사용한다.
이 호환 처리 때문에 배포 폴더 밖의 사용자 상태에는 기존 식별자가 남을 수 있다.

게시와 번들 생성 시 실행 파일에 대소문자를 무시하고 `NetWiv`가 남으면 실패한다.
엔진 빌드는 버전 정보에서 Git 커밋 해시를 제외한다. SDK는 화이트라벨 게시 시
엔진 DLL의 제품 버전에 커밋 해시가 있거나 참조한 엔진 NuGet 패키지의
`repository commit` 값이 실행 파일에 남으면 게시를 거부한다. 같은 버전의 패키지를
교체했다면 앱에서 해당 패키지를 새로 복원한 뒤 다시 빌드한다.
검사 대상은 UTF-8과 UTF-16·32의 양쪽 바이트 순서로 기록한 평문이다. 앱 고유의
명령 ID, 이전 경로, 외부 리소스와 종속성은 앱에서 점검한다. 압축된 데이터의
내부까지 검사하지 않는다. 라이선스와 저작권 고지는 그대로 포함한다.

## Existing frontend integration and development

`netwiv init <existing-directory> --integrate --assets dist` adds a host under
`src-netwiv/` and a root `netwiv.conf.json`. The existing frontend files,
`package.json`, README, ignore rules and NuGet configuration remain intact.
Reserved-path conflicts fail before installing the host. Supplying `--source`
requires that no application `NuGet.Config` already exists.

The frontend directory remains the application root: project, assets, icons,
resources and selected config paths are relative to it. The generated host's
`frontend/` directory contains the SDK modules and an invocation example for the
existing frontend to bundle. Integration does not rewrite arbitrary application
source. Configure the frontend build command or a loopback dev server explicitly.

`netwiv dev --directory <application> --aot` publishes Debug NativeAOT and runs
the native executable. NativeAOT and managed `--no-hot-reload` use a full
rebuild and restart on input changes. If the build fails, the watcher waits for
a correction. Managed Hot Reload keeps supported edits in the running app.
All modes wait for a configured development server and stop their child
processes when cancelled.

## Platform configuration through MSBuild

The CLI evaluates the project's `NetWivConfigPath` for the requested
`RuntimeIdentifier`, using MSBuild property evaluation without running targets.
For example, a frontend-root `Directory.Build.props` can select a complete file:

```xml
<Project>
  <PropertyGroup>
    <NetWivApplicationRoot>$(MSBuildThisFileDirectory)</NetWivApplicationRoot>
    <NetWivConfigPath Condition="'$(RuntimeIdentifier)' == 'win-x64'">$(MSBuildThisFileDirectory)config/windows.json</NetWivConfigPath>
    <NetWivConfigPath Condition="'$(RuntimeIdentifier)' == 'linux-x64'">$(MSBuildThisFileDirectory)config/linux.json</NetWivConfigPath>
    <NetWivConfigPath Condition="'$(RuntimeIdentifier)' == 'osx-arm64'">$(MSBuildThisFileDirectory)config/macos.json</NetWivConfigPath>
  </PropertyGroup>
</Project>
```

`--config config/windows.json` explicitly selects a file for `build`, `bundle`,
`dev` or `info`. Every selected file is a full schema-1 configuration, uses the
same project as root `netwiv.conf.json`, and resolves paths against the explicit
application root. Files are not merged. Invalid, missing or escaping selections
fail rather than falling back. CLI publishing, SDK metadata/assets/resources and
bundling use the same exact file. MSBuild's evaluation interface is available in
[MSBuild 17.8 and later](https://learn.microsoft.com/en-us/visualstudio/msbuild/evaluate-items-and-properties),
including the .NET 8 SDK.

## 권한·문서 수명

endpoint 등록은 source-generated `JsonTypeInfo<T>`를 받는다. 등록 자체가 권한
부여는 아니다. `Permissions.AllowLocal("endpoint")`처럼 별도 허용이 필요하다.
설정 파일이 없어도 기본 거부이며, deny가 allow보다 우선한다.

네이티브 엔진이 보낸 source와 main-frame 정보, 문서마다 새로 생성한 nonce와
capability를 검증한다. 탐색은 이전 문서의 요청을 무효화한다. 응답은 UI queue
안의 상태 확인과 실제 JavaScript 실행 시점의 nonce guard를 모두 거친다.
동일 origin의 악성 앱 코드 자체를 격리하는 sandbox로 이해해서는 안 된다.
Linux의 script-message API에는 Windows/WK와 같은 frame provenance가 없으므로
main-frame에만 설치한 capability bootstrap에 의존한다.

추가 입력 검증이 필요한 앱은 [trusted host request policy](desktop-endpoint-policy.md)를
등록한다. 기존 endpoint 권한 검사를 통과한 요청의 인수만 .NET에서 거부하거나
변환한다. guest iframe의 payload hook을 host로 옮긴 설계이며, endpoint 권한을
넓히거나 동일 origin의 모든 JavaScript를 격리하는 기능은 아니다.

TypeScript client는 비동기 bridge 준비를 기다린 뒤 사용한다. cancellation은
요청 의사 전달이며 이미 수행한 native mutation을 되돌리지 않는다. 종료·탐색으로
버려진 응답을 다른 문서에 전달하지 않는다. credit 기반 JSON·바이너리 응답 스트림은
문서별 예산과 cancellation을 적용한다. JSON DTO에는 정적 serializer metadata를
사용한다. endpoint descriptor를 직접 선언하거나
[generator](../src/NetWiv.Desktop.Generators/README.md)로 C# 등록과 TypeScript 계약을
함께 생성할 수 있다. wire 크기와 buffering 제한은 SDK·protocol 테스트에서 확인한다.

### WebView 리소스 스트리밍

`ResourceResponse.FromStream`에는 읽을 수 있는 스트림과 남은 바이트 수를 전달한다.
백엔드가 완료·실패·취소 시 스트림을 닫는다. `HEAD`는 본문을 읽지 않는다.
[파일 자산](../src/NetWiv.Desktop.Assets/README.md)은 `HandleStreamAsync`를 사용하고
전체 파일 허용량을 `maximumWholeFileBytes`로 지정한다. macOS에서 큰 요청 본문이나
스트림 본문은 `ResourceRequest.BodyStream`으로 전달된다. 핸들러가 반환하기 전에 읽는다.

### 대용량 명령과 백엔드 호출

생성된 명령을 등록한 뒤 앱을 빌드하기 전에
`builder.Endpoints.SetJsonLimits("echo", requestBytes: 2 * 1024 * 1024, responseBytes: 2 * 1024 * 1024)`로
해당 명령의 JSON 한도를 지정한다. 각각 1바이트부터 64 MiB까지 허용한다.
기본 요청 한도는 백엔드 인수 또는 문서 메시지 전체 1 MiB이며, 기본 결과 한도는
1 MiB에서 1 KiB를 뺀 값이다. UTF-8로 직렬화한 키와 따옴표도 포함한다.

HTTP·WebSocket 서버는 창이나 메시지 루프 없이 `EndpointDispatcher`에 같은
등록과 요청 정책을 사용할 수 있다. 인증 결과에 따라 호스트가 발급한 권한만
사용하고 연결 종료 토큰을 전달한다. 백엔드는 `PayloadTooLargeException.Kind`로
요청 초과와 응답 초과를 구분한다. 문서에서는 `message_too_large`를 받는다.

큰 본문은 `InvokeUploadAsync`, 바이너리 응답은 `InvokeBinaryAsync`, JSON 항목은
`InvokeItemsAsync`를 사용한다. 전송량과 시간 제한은 호스트가 관리한다.
업로드 도중 응답을 받으려면 `AddUploadBinary` 또는 `AddUploadStream`으로 등록한다.
백엔드는 각각 `InvokeUploadBinaryAsync`, `InvokeUploadItemsAsync`를 호출한다.
프런트엔드는 [SDK](../packages/desktop-api/README.md)의 `uploadBinary`, `uploadStream`을
사용한다. DI 범위는 응답 스트림이나 열거자가 해제될 때까지 유지된다.
[등록 예제와 소유권 규칙](../src/NetWiv.Desktop.Generators/README.md#managed-callers)을 참고한다.

사용자의 창 닫기는 `DesktopWindow.Closing`에서 취소하거나 deferral로 보류할 수 있다.
보류 시간은 `WindowOptions.CloseDeferralTimeout`으로 제한하며, 시간 초과는 창을
강제로 닫는 대신 오류로 알린다. 앱의 명시적 `CloseAsync`와 session 종료는 이 정책을
우회하여 자원을 정리한다. `ExitOnLastWindowClose = false`는 tray 상주 앱을 지원한다.

Windows의 기본 프로필은 창마다 분리한 임시 디렉터리다. 창을 닫은 뒤 엔진의
프로세스 종료를 최대 5초 관찰하며, 종료가 확인된 경우에만 해당 디렉터리를 정리한다.
종료가 지연되면 앱 종료를 막지 않고 임시 파일을 남긴다. 이것은 데이터가 디스크에
남지 않는 private browsing 보장이 아니다. 명시적으로 지정한 프로필은 삭제하지 않는다.
[WebView2의 종료 이벤트](https://learn.microsoft.com/en-us/dotnet/api/microsoft.web.webview2.core.corewebview2environment.browserprocessexited)는
엔진 리소스 해제가 끝났음을 알리지만, 일정 시간 안의 종료를 보장하지 않는다.

## WebView에서 JavaScript 결과 받기

호스트 C# 코드에서는 기본 뷰와 자식 뷰 모두 `DesktopWebView.EvaluateScriptAsync`를
사용한다. 기존 `EvaluateAsync`는 결과가 필요 없는 문장 실행에 그대로 사용할 수 있다.

```csharp
var result = await window.WebView.EvaluateScriptAsync(
    "Promise.resolve({ title: document.title })", cancellationToken);
var title = result.GetProperty("title").GetString();
```

표현식 하나를 전달하며 여러 문장은 `(() => { return 42; })()` 형태로 감싼다.
반환된 Promise를 기다리고 JSON 값을 `JsonElement`로 돌려준다. `undefined`는
JSON `null`로 변환한다. 순환 참조·BigInt·예외·Promise 거부는
`NetWiv.Desktop.JavaScriptException`으로 전달하며 가능한 경우 `Name`, `Message`,
`JavaScriptStackTrace`를 보존한다. 엔진이 구문 오류를 보고하지 않고 시작 확인도
보내지 않으면 5초 후 `JavaScriptEvaluationError`로 처리한다.

문서가 아직 준비되지 않았거나 뷰가 닫힌 경우 `InvalidOperationException`이 발생한다.
첫 문서가 준비된 후 다시 호출한다. 한 문서에서 동시에 최대 64개를 처리하며
응답은 직렬화된 IPC 메시지 전체 기준 1 MiB, 결과 JSON 깊이는 64로 제한한다.
호출자 취소·문서 교체·뷰 닫기·앱 종료 시 대기를 취소한다. 이미 실행된 효과는
유지되며 Promise 자체의 완료 시간에는 제한이 없으므로 필요한 경우 호출자가
시간 제한을 지정한다.

호스트가 신뢰하는 코드만 전달한다. 문서 endpoint 실행 중에는 호출할 수 없다.
페이지의 CSP에 `unsafe-eval`을 추가할 필요가 없다. 결과는 해당 문서에서
보낸 데이터이므로 권한 판정에 사용하지 않는다.

## 자산

`AssetBundle.FromDirectory`는 신뢰하는 앱 빌드 폴더를 시작할 때 읽는다. 브라우저
요청 중 파일시스템을 읽지 않는다. 심볼릭 링크/reparse point, 잘못된 상대 경로,
과도한 파일 수·크기를 거부한다. 이것은 외부 공격자가 동시에 바꾸는 디렉터리를
안전하게 탐색하기 위한 OS sandbox가 아니다.

빌드 자산 staging은 전용 `wwwroot` 출력에서 이전 파일 이름과 비어 있는 이전
하위 폴더를 정리한 뒤 새 파일을 복사한다. 대소문자만 바꾼 이름도 같은 순서로
처리한다. staging이 실패하면 빌드를 다시 실행해 출력을 완성한다.
소스 폴더는 같은 경로에 서로 다른 대소문자 표기를 섞을 수 없다. 수동으로 추가한
빈 출력 폴더가 정확한 이름 변경을 막으면 해당 폴더를 삭제하지 않고 명시적으로 실패한다.

기본 origin은 Windows `https://netwiv.localhost/`, Linux/macOS `netwiv://app/`다.
알 수 없는 origin, 메서드, 파일은 명시적 오류로 응답한다. 기본 CSP는 same-origin
외부 script/style만 허용하므로 inline script가 필요하면 정책을 의도적으로 정해야 한다.

외부 선택 파일은 [FileAssetRegistry](../src/NetWiv.Desktop.Assets/README.md)로
문서에 한정된 opaque URL을 발급한다. 열린 파일 handle을 보유하며 bounded byte
range로 읽는다. 선택 파일의 HTML/SVG에는 sandbox CSP를 적용한다. guest가 전달한
임의 경로를 그대로 승인하는 파일 endpoint로 사용해서는 안 된다.

## 기능 경계

이 경로는 전체 기존 기능의 대체 완료나 GA 선언이 아니다. 각 플랫폼의 실제 실행과
패키지 설치 경로는 별도 검증 대상이다. 특히 macOS의 managed 코드 컴파일은
Objective-C shim의 native compile 또는 WKWebView 실장치 실행을 대신하지 않는다.
Linux X11/WSLg 결과는 physical Wayland acceptance를 대신하지 않는다.

Windows 데스크톱 서비스 구현을 Linux/macOS에서도 지원한다고 추정하지 않는다.
서비스의 capability 표시와 해당 component README를 확인한다. 기능별 구현 상태와
실행 검증은 [고정 기능 목록](desktop-replacement-coverage.md)에서 분리해서 집계한다.
일부 구현이나 선언만 있는 기능에는 완료 점수를 주지 않는다. 지원하지 않는 호출은
성공한 것처럼 반환하지 않는다. Blazor는 공식 renderer를 사용하는 managed·untrimmed
경로이며 NativeAOT와 trimming은 명시적으로 거부한다.

Windows에서 명시한 `WebViewOptions.ProfileDirectory`는 호출자가 소유한다.
앱 종료는 자신이 만든 컨트롤러와 콜백을 해제하며, 같은 프로필을 사용하는 다른
프로세스의 브라우저 종료를 기다리거나 프로필을 삭제하지 않는다. 이 경로를 별도로
삭제하려는 호출자는 브라우저가 사용을 끝낸 뒤 처리해야 한다. 프레임워크가 직접
만든 임시 프로필만 제한된 브라우저 종료 관찰 후 정리한다.

vault는 [component 안내](../src/NetWiv.Security.Vault/README.md)의 정확한 libsodium
버전과 native asset 준비가 필요하다. 기능 테스트와 알려진 벡터 통과는 독립적인
암호 보안 감사의 대체가 아니다. Stronghold reader나 자동 migration은 제공하지 않는다.

## 검사 명령

```sh
dotnet run --project tests/NetWiv.Desktop.Tests -c Release
dotnet run --project tests/NetWiv.Desktop.Protocol.Tests -c Release
dotnet run --project tests/NetWiv.Desktop.Assets.Tests -c Release
dotnet run --project tests/NetWiv.Toolchain.Tests -c Release
node tests/desktop-api/run.mjs
node tests/desktop-api/bootstrap.test.mjs
node tests/desktop-api/raw-bootstrap.test.mjs
node scripts/sync-desktop-sdk.mjs --check
node tests/desktop-api/dependency-closure.mjs
node scripts/desktop-replacement-coverage.mjs --check
node --test tests/desktop-coverage/inventory.test.mjs
```

두 bootstrap 검사는 위에서 빌드한 실제 Core·Protocol 스크립트를 JavaScript VM에서
실행한다. 별도 `--artifacts-path`로 .NET을 빌드했다면 각 Node 명령에도 같은
`--artifacts-path <directory>`를 지정한다. 이 검사는 네이티브 브라우저의 frame·origin
검증이나 앱 종료 검사를 대신하지 않는다.

Toolchain 테스트의 `--headless-consumers-only`는 선택한 `--permissions-consumer`,
`--plugin-install-consumer`, `--dev-managed` 또는 `--dev-aot`를 기존 fixture로 실행한다.
권한·플러그인에 `--aot-consumer`를 함께 주면 NativeAOT 실행도 검사한다.
선택한 consumer가 없거나 GUI·게시 gate 플래그를 섞으면 실패하며, `--workflow-only`는 별도로 실행한다.

Windows의 `dotnet run --project tests/NetWiv.Toolchain.Windows.Integration.Tests -c Release -- --upgrade-recovery`는
managed self-contained·NativeAOT 앱을 각각 게시하고, 현재 사용자 범위의 MSI 업그레이드·파일 복구·다운그레이드 거부와
NSIS 업그레이드·동일 버전 재설치 복구를 검사한다. 설치한 앱의 실제 IPC와 런타임 모드, 사용자 파일 보존 및 제거를 확인한다.
관리자 권한을 허용한 격리 환경에서 `--machine-upgrade-recovery`로 전체 사용자 설치도 검사한다.
두 검사에는 WiX와 NSIS가 필요하다. 별도 계정 간 데이터 보존과 배포 서명 검증은 포함하지 않는다.
새 package feed를 소비하려면 같은 명령에 `--package-feed <새-feed> --package-version <정확한-version>`을 추가한다.
이 경우 프로젝트 참조 없이 fixture 전용 NuGet cache에서 해당 버전의 desktop·SDK·generator 패키지를 복원했는지도 확인한다.

Linux에서는 Toolchain 테스트에 `--consumer --desktop-packages --linux-packages --linux-upgrade-recovery --appimage-runtime <검증한-runtime>`을
주면 managed·AOT 앱의 격리 DEB/RPM 설치·업그레이드·재설치 복구·제거를 검사한다. AppImage는 테스트 소유 파일의 교체와
재추출 복구를 검사하며 OS 설치기로 취급하지 않는다. 패키지 DB와 metadata cache는 테스트 root 안에 두고,
dependency 검사를 우회하므로 clean-OS dependency 해결 검증은 아니다. 실제 GTK 실행을 위한 display가 필요하다.

마지막 검사는 새 솔루션의 **restore된** project graph와 npm 의존성을 검사한다.
선택적으로 publish 폴더를 인수로 주면 교체 대상 runtime 파일도 검사한다.
이는 모든 native binary의 import를 분석하는 검사와 동일하지 않다.

성능은 [비교 fixture](../benchmarks/README.md)로 측정한다. 고정한 기존 구현과
같은 OS·디스플레이 백엔드·WebView 엔진 버전·배포 모드·작업량을 사용하고
warmup을 버린 뒤 순서를 교차한다.
최소 다섯 번의 측정에서 latency·throughput·startup·창 수명·host 자원 사용량을
비교한다. host 수치에는 브라우저 자식 프로세스와 Rust heap이 포함되지 않는다.
반복되는 큰 저하는 fixture 오류인지 구현 비용인지 구분해 수정한 뒤 재측정한다.
단일 워밍업이나 진단 실행은 완료 판정에 사용하지 않는다.

플랫폼 smoke는 `tests/NetWiv.Desktop.Windows.Smoke`,
`tests/NetWiv.Desktop.Linux.Smoke`, `tests/NetWiv.Desktop.MacOS.Smoke`다.
각 대상 OS에서 managed 실행과 `dotnet publish -r <rid> -p:PublishAot=true` 후
생성된 실행파일의 실행을 모두 수행한다. 서비스·vault 테스트는 해당 native dependency와
선택한 테스트 옵션을 확인하고 실행한다. 로그/환경 inventory를 저장소에 남기지 않는다.
