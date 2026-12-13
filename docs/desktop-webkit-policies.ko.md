# Linux·macOS의 브라우저 실행 인수와 일반 자동 완성

## 설정할 수 있는 범위

NetWiv는 Linux의 WebKitGTK 4.1과 macOS의 WKWebView에서 **임의 실행 인수 전달과
브라우저 전체의 일반 자동 완성 정책을 지원하지 않는다.** 두 엔진의 공개 API에는
임의의 실행 인수를 전달하거나 프로필 전체의 일반 양식 정보 저장·자동 입력을
강제로 켜고 끄는 설정이 없다.

| [BrowserContextOptions](../src/NetWiv.Desktop/DesktopFeatures.cs) | Linux·macOS에서 허용하는 값 | 명시적으로 요청하면 |
| --- | --- | --- |
| `AdditionalBrowserArguments` | 빈 목록 | 토큰이 있으면 `NotSupportedException` |
| `GeneralAutofillEnabled` | `null`로 엔진 기본 동작 유지 | `true`와 `false` 모두 `NotSupportedException` |

[Linux](../src/NetWiv.Desktop.Linux/LinuxDesktopBackend.cs)와
[macOS](../src/NetWiv.Desktop.MacOS/MacBrowserContext.cs)는 기본 창과 자식 WebView를
만들 때 컨텍스트를 얻기 전에 이 두 요청을 검사한다. 이 표는 공통 입력 형식 검사를
통과한 값에 적용된다. 기본값을 사용하면 자동 완성 차단 여부는 보장되지 않는다.

## 실행 인수의 목적에 맞는 옵션

예를 들어 사용자 에이전트를 지정하려면 `--user-agent=...`를 넘기는 대신
[`WebViewOptions.UserAgent`](../src/NetWiv.Desktop/Contracts.cs)에 값을 지정한다.
기존 뷰에는 `SetUserAgentAsync`를 사용한다.

| 목적 | NetWiv 공개 옵션 | 적용 범위 |
| --- | --- | --- |
| 프록시 지정 | `BrowserContextOptions.Proxy` | [Linux](../src/NetWiv.Desktop.Linux/LinuxBrowserContext.cs)와 macOS 14 이상 |
| 브라우저 선호 언어 | `BrowserContextOptions.Language` | Linux에서 첫 컨텍스트가 프로세스 전체에 고정한다. macOS는 명시적 설정을 거부한다. |
| 페이지 스크립트, 확대 단축키 | `WebViewOptions.JavaScriptEnabled`, `ZoomHotkeysEnabled` | 뷰별로 설정한다. Linux의 스크립트 정책은 마크업 파싱에 적용되며 호스트의 스크립트 평가는 별도다. |

WebKitGTK의 [WebContext](https://webkitgtk.org/reference/webkit2gtk/stable/class.WebContext.html)와
[Settings](https://webkitgtk.org/reference/webkit2gtk/stable/class.Settings.html)는 개별 옵션을 제공한다.
[웹 확장 초기화 데이터](https://webkitgtk.org/reference/webkit2gtk/stable/method.WebContext.set_web_extensions_initialization_user_data.html)는
확장이 받는 값이다. 웹 프로세스의 실행 인수로 전달되지 않는다.
[런타임 기능 목록](https://webkitgtk.org/reference/webkit2gtk/stable/type_func.Settings.get_all_features.html)도
엔진이 열거한 기능만 설정할 수 있다. 프로세스 환경 변수를 변경하면 서로 다른
컨텍스트에 설정을 분리할 수 없다.

Apple의 [WKWebViewConfiguration](https://developer.apple.com/documentation/webkit/wkwebviewconfiguration),
[WKPreferences](https://developer.apple.com/documentation/webkit/wkpreferences),
[WKWebpagePreferences](https://developer.apple.com/documentation/webkit/wkwebpagepreferences)는
생성·렌더링 옵션을 제공한다. [WKProcessPool](https://developer.apple.com/documentation/webkit/wkprocesspool)은
웹 콘텐츠 프로세스를 관리하던 API이며 실행 인수 설정을 제공하지 않는다.

## 양식의 자동 입력과 저장

Windows의 [일반 자동 완성 정책](https://learn.microsoft.com/en-us/dotnet/api/microsoft.web.webview2.core.corewebview2settings.isgeneralautofillenabled)은
일반 양식 정보의 저장과 자동 입력을 함께 제어한다. 비밀번호 자동 저장은 별도 정책이다.
다음 기능은 목적과 범위가 서로 다르다.

- 앱이 작성한 HTML에서는 `<input name="search" autocomplete="off">`로 해당 필드에
  자동 입력을 원하지 않는다고 표시할 수 있다. [HTML 표준](https://html.spec.whatwg.org/multipage/form-control-infrastructure.html#autofilling-form-controls:-the-autocomplete-attribute)은
  사용자 설정으로 이를 재정의할 수 있도록 허용한다. 앱이 직접 관리하는 추천 목록은
  앱에서 끌 수 있지만 브라우저나 운영체제의 추천까지 차단할 수는 없다.
- WebKitGTK의 [WebFormManager](https://webkitgtk.org/reference/webkit2gtk-web-extension/stable/class.WebFormManager.html)는
  웹 프로세스 확장에서 지정한 입력 요소에 제공받은 값을 채울 수 있다.
  [영구 자격 증명 저장 설정](https://webkitgtk.org/reference/webkit2gtk/stable/method.WebsiteDataManager.set_persistent_credential_storage_enabled.html)은
  HTTP 인증 정보에 적용된다. 두 기능 모두 일반 양식의 프로필 정책을 제공하지 않는다.
- macOS의 [비영속 웹사이트 데이터 저장소](https://developer.apple.com/documentation/webkit/wkwebsitedatastore/nonpersistent%28%29)는
  웹사이트 데이터를 메모리에 유지한다. 이 설정으로 자동 완성 제안이나 입력 정보의 저장을
  일괄 차단했다고 판단할 수 없다.

## 검증 범위

[공통 검사](../tests/Shared/ScriptEvaluationSmoke.cs)를 Linux와 macOS의 각 Smoke 실행 파일에서
`--webview-policies`로 실행한다. 실행 인수 한 개, 자동 완성 켜기, 자동 완성 끄기를
각각 기본 창과 자식 뷰에 요청해 거부를 확인한다. 이후 같은 자식 ID로 정상 정책을
적용하고 기존 뷰와 새 뷰의 페이지 스크립트 허용 여부와 확대 배율을 각각 확인한다.
이 검사는 실제 사용자 입력 정보나 운영체제의 추천 UI를 사용하지 않는다.
