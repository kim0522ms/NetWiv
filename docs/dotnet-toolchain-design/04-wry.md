# Wry: WebView host와 프로토콜

대상: Wry 0.55.1. [소스 위치](10-sources.md#wry).
Wry는 브라우저 구현 자체가 아니다. 세 브라우저 API의 생성·이벤트·resource request·
profile·window embedding 차이를 흡수한다. 교체의 단위는 이 어댑터와 수명 계약이다.

## Windows: WebView2

### 소스에서 관찰한 알고리즘

`src/webview2/mod.rs`의 생성 흐름은 container HWND 생성 →
`create_environment` → `create_controller` → settings/scripts/handlers 연결 →
URL 로드다. `webview2-com::wait_with_pump`는 callback을 기다리면서
GetMessage/TranslateMessage/DispatchMessage를 실행해 동기 생성 API를 제공한다.

`attach_ipc_handler`는 WebMessageReceived에서 `Source`와
`TryGetWebMessageAsString`을 받아 IPC handler에 전달한다.
`attach_custom_protocol_handler`는 custom URL을 HTTP(S) 형태로 바꾼 prefix에
request filter를 설치한다. 새 ICoreWebView2_22를 얻으면 source-kind 필터를 사용하고,
없으면 구형 필터로 내려간다.

request를 읽어 handler에 넘긴 후 responder는 deferral을 보관한다.
response 준비·SetResponse·Complete는 owner thread에서 실행하며 다른 thread에서
응답하면 HWND 기반 dispatcher를 거친다.
부모 subclass는 resize/focus 등 embedding 동작을 조율한다.
controller 재부착은 DOM을 새로 만드는 것과 다른 작업이다.

### .NET 대체

- 초기 pump를 시작한 뒤 `CreateEnvironmentAsync -> CreateControllerAsync ->
  InstallScriptsAsync -> Navigate`를 비동기로 진행한다.
  callback 안에서 별도 동기 pump를 도는 생성 패턴은 복제하지 않는다.
- 공식 SDK의 COM interface와 이벤트 handler를 source-generated projection으로 선언한다.
  사용하는 interface version은 QueryInterface로 확인하고 capability를 계산한다.
- environment를 profile path 하나만으로 cache하지 않는다.
  browser executable, profile identity, private mode, language, security-relevant options가
  같은 context key에만 공유를 허용한다. 같은 profile에 충돌하는 설정은 거절한다.
- 생성 취소 또는 parent 폐기 후 callback이 도착하면 controller를 닫고 root를 해제한다.
  TCS를 취소하는 것만으로 native callback이 취소됐다고 가정하지 않는다.
- handler token을 registration 객체에 모아 unsubscribe → controller.Close →
  COM release 순서를 지킨다. handler가 environment를 다시 참조하는 순환을 끊는다.
- deferral을 얻지 못하면 비동기 response를 계속 예약하지 않는다. 즉시 오류 응답으로
  끝내거나 요청 자체를 실패시킨다. managed buffer 기반 IStream도 native read가 끝날 때까지 소유한다.

WebView2의 STA, reentrancy, deferral 제약은
[공식 threading 문서](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/threading-model)에 따른다.
runtime process 종료와 profile release는
[process-related events](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/process-related-events)를 따른다.

## Linux: WebKitGTK

### 소스에서 관찰한 알고리즘

`webkitgtk/mod.rs::new_gtk`는 WebContext를 골라 WebView를 만들고 GTK container에
넣는다. script-message signal을 먼저 연결한 뒤 handler를 등록한다.
user script는 document-start에 main-frame/all-frame 구분을 넣어 설치한다.

`webkitgtk/web_context.rs::register_uri_scheme`는 scheme을 context에 한 번 등록하고
security manager에 secure scheme으로 등록한다.
request에서 method/headers/body를 읽고, request가 속한 WebView의 ID를 가져온다.
responder가 호출되면 MainContext에 전달해 MemoryInputStream과 URISchemeResponse를
생성하고 status/content-type/headers를 설정한 뒤 finish한다.
현재 `linux-body` 구현은 stream을 chunk로 읽어 Vec에 모은다.

문제는 **script-message에는 신뢰할 native sender-frame metadata가 없다는 것**이다.
Wry만으로 Core에 안전한 sender를 전달할 수 없다.
현행 NetWiv의 `runtime/ipc.rs`와 `ipc.js`는 이를 보강한다.

1. commit마다 native document ID와 random capability를 만든다.
2. main document script가 만든 nonce를 native evaluation으로 읽는다.
3. document/navigation 상태와 nonce를 확인한 후 capability를 해당 document에 활성화한다.
4. IPC envelope 또는 protocol header의 capability/epoch를 검증한다.
5. provisional navigation 중에는 이전 committed document의 출처를 고정한다.
6. 새 commit/close에서는 old capability와 늦은 callback을 무효화한다.

이 상태기계는 source URL 문자열 하나를 비교하는 것으로 대체할 수 없다.

### .NET 대체

GTK3/WebKitGTK 4.1의 C ABI를 직접 사용한다. context registration과 WebView별
요청 identity를 구분하고, scheme handler는 immutable routing table를 참조한다.
GObject signal ID, user-data root, ref/unref, floating reference 여부를
registration/host 객체에 기록한다.

request를 비동기로 넘길 때 ref를 유지하고, 응답 stream의 bytes도 finish 이후
OS가 소비할 기간에 맞춰 유지한다. async body read는 GIO cancellable 및 한도를
적용하고 native buffer를 callback 종료 후 그대로 보관하지 않는다.
libsoup response headers는 multimap으로 다루어 중복 header를 잃지 않는다.

새 계약은 **privileged IPC를 main-frame 전용**으로 한다.
GTK에서는 nonce/capability 방식의 보안 원리를 가져와 managed DocumentSession에 구현한다.
custom scheme과 WebKit의 opaque origin을 “trusted local”로 단순 판정하지 않는다.
동일 document의 신뢰된 script 실행 권한을 가진 XSS까지 capability가 막는다고 주장하지 않는다.
CSP·navigation policy와 command별 권한은 계속 필요하다.

### 바이너리 전달의 할당과 완료 계약

현재 바이너리 응답은 청크마다 nonce 검사를 포함한 JavaScript 문자열을 만든다.
48 KiB 청크는 base64만 65,536문자가 되므로 UTF-16 문자열이 .NET의 대형 객체
힙에 들어간다. UTF-8 버퍼로 직접 구성하면 이 managed 문자열 할당은 피할 수
있지만, 브라우저에 큰 소스를 전달하고 파싱하는 비용은 남는다. 버퍼 풀을 사용할
때에도 요청 크기가 더 큰 대형 배열로 반올림되는지 확인해야 한다.

WebKitGTK 2.40부터 제공하는
[`call_async_javascript_function`](https://webkitgtk.org/reference/webkit2gtk/2.40.0/method.WebView.call_async_javascript_function.html)은
고정 함수 본문과 `GVariant` 인자를 분리할 수 있다. 그러나 이 API를 기본 world의
바이너리 전달 경로로 바로 채택하지 않는다. WebKitGTK 2.52.6의
[`ScriptController`](https://github.com/WebKit/WebKit/blob/webkitgtk-2.52.6/Source/WebCore/bindings/js/ScriptController.cpp#L694-L750)는
결과 객체의 `then`을 읽어 완료 handler를 전달한다. 페이지가 이 함수를 바꾸어
handler를 보관하면 함수 본문이 끝나도 native 완료를 지연시킬 수 있다.
`GCancellable` 지정만으로 그 완료를 보장한다고 가정해서는 안 된다.

대체 전송은 큰 문자열의 생성 전부터 데이터 경로를 분리하면서 정확한 host identity,
캡처한 document nonce, 청크 순서와 소비 credit을 유지해야 한다. 취소·navigation·
종료 시 페이지의 Promise 구현에 의존하지 않고 native 작업의 소유권을 회수할 수
있어야 한다. 작은 함수 본문이나 managed 할당 감소만으로 채택을 결정하지 않는다.
페이지의 전역 Promise를 수정하거나 동결하는 방식도 이 문제의 해결책으로 사용하지 않는다.

후속 연구 후보는 브라우저가 청크를 요청하고 host가
[`register_script_message_handler_with_reply`](https://webkitgtk.org/reference/webkit2gtk/2.40.0/method.UserContentManager.register_script_message_handler_with_reply.html)의
reply에 데이터를 반환하는 경로다. reply는 전용 ref/unref가 있는 boxed 객체이며,
완료와 소유권 해제를 게스트의 Promise 소비와 분리해야 한다. 다만
[공개 signal 구현](https://github.com/WebKit/WebKit/blob/webkitgtk-2.52.6/Source/WebKit/UIProcess/API/glib/WebKitUserContentManager.cpp#L269-L397)은
native frame 정보를 전달하지 않는다. 공개 nonce만 비교해서 기존 main-frame 권한을
보존했다고 판단하지 않는다. host·epoch·capability 검증, 다른 프레임의 요청 차단,
중복 pull·대기 reply 한도와 종료 시 정확히 한 번의 완료를 먼저 설계해야 한다.
이는 구현·승인된 전송 경로가 아니다.

## macOS: WKWebView

### 소스에서 관찰한 알고리즘

`wkwebview/mod.rs`는 configuration, website data store, script controller,
navigation/UI delegate와 WKWebView를 조립한다.
`class/wry_web_view_delegate.rs`는 script message의 frameInfo request URL을 읽는다.
`class/url_scheme_handler.rs`는 scheme handler ObjC class와
`startURLSchemeTask:` / `stopURLSchemeTask:` callback을 등록한다.

task pointer만 identity로 쓰면 중지된 pointer 주소가 새 task에 재사용될 수 있다.
Wry는 task address와 UUID를 함께 기록하고, 응답의 각 단계에서
WebView 존재·task UUID 일치를 확인한다. NSData에는 body를 복사해 이중 free를 피한다.
stop은 active task key를 지워 이후 응답을 거부한다.
`didReceiveResponse -> didReceiveData -> didFinish` 사이에도 task가 종료될 수 있다.

[Apple stop 계약](https://developer.apple.com/documentation/webkit/wkurlschemehandler/webview(_:stop:)?language=objc)은
stop 이후 task의 progress method를 부르면 예외가 난다고 규정한다.
GC가 object wrapper를 살려 두는 것과 WebKit이 task를 받아들이는 것은 별개다.

### .NET 대체

- WKWebView·configuration·data store·delegate 소유권을 명시하고 main thread에서 접근한다.
- `TaskKey = (native pointer, monotonic generation)`을 등록한다.
  native callback이 빠져나간 뒤에도 필요한 task만 retain한다.
- stop은 cancellation + registry invalidation을 한 UI turn에서 실행한다.
  late managed response는 body를 dispose하고 어떤 `did*`도 부르지 않는다.
- ObjC shim은 protocol methods, completion blocks, 예외 containment만 제공한다.
  응답 policy와 task 상태는 C#이 소유한다. shim이 retain한 포인터와 managed registry의
  소유 포인터를 구분한다.
- WKScriptMessageHandler와 WKUserContentController 사이의 retain cycle은
  handler 제거·delegate nil 설정으로 끊는다.
- `NSURLRequest.HTTPBodyStream`을 읽을 때 음수(error)/0(EOF)/양수 길이를 구분한다.
  상류 코드의 unchecked cast 같은 구현 세부를 그대로 포팅하지 않는다.

macOS 12 baseline에 없는 API는 selector/API availability로 거절한다.
new data-store APIs의 존재를 baseline 전체에 투영하지 않는다.

## 새 document·IPC 계약

```text
Native document commit
  -> DocumentSession(ViewKey, Epoch, committed origin, navigation sequence)
  -> main-frame transport activation
  -> request validation + explicit capability policy
  -> typed operation
  -> completion queued to UI
  -> same ViewKey + Epoch + live document 확인
  -> JavaScript completion 또는 폐기
```

요청 body의 origin, window label, privileged flag를 믿지 않는다.
native ingress에서 owner/window를 찾고 authenticated document와 결합한다.
reparent는 OS move가 성공한 이후 registry의 parent를 갱신하고 그 후 completion한다.
실패 시 source parent를 유지하며, 반쯤 바뀐 native 상태는 rollback 또는 WebView close로 처리한다.

frame 지원을 OS별로 다르게 노출하던 기존 계약은 버린다.
iframe은 main-frame 앱이 선택한 데이터 메시지만 전달할 수 있으며 자동 native authority를 받지 않는다.
새 팝업도 초기에는 미인가 상태이며 host 정책이 지정한 별도 DocumentSession만 권한을 얻는다.
service worker/worker request를 top document의 IPC로 오인하지 않는다.

provisional load 실패, same-document history, BFCache 복귀, renderer crash는 각기 다르다.
history URL 변경은 epoch를 매번 바꾸지 않지만 allowed origin을 넘을 수 없다.
BFCache 복귀는 새 handshake로 살아 있는 document를 확인한다.
crash는 inflight request를 실패시키고 복구시 새 epoch를 부여한다.

### 바이너리 전달 버퍼와 네이티브 완료

바이너리 스트림의 48 KiB 청크를 매번 큰 UTF-16 문자열로 만드는 비용을 줄이기 위해,
Core는 선택적 `IGuardedUtf8DocumentHost` 경로를 제공한다. 지원하는 호스트에서만
스트림당 80 KiB 미만의 버퍼 하나를 만들고, nonce guard·순번·Base64를 UTF-8로
직접 기록한다. 지원하지 않는 호스트와 비정상적으로 긴 prefix는 기존 문자열 경로를
사용한다. 이는 전달 형식의 최적화이며 권한 검사나 스트림 credit을 생략하지 않는다.

`GuardedUtf8DocumentScript`는 Core만 생성할 수 있는 정확한 WebView 대상의 빌림이다.
한 스트림은 네이티브 전달 하나만 진행하며, 반환 작업이 실제 네이티브 종료·취소·오류
정리를 마친 뒤에만 빌림을 만료시키고 버퍼를 지운다. 취소 토큰만 먼저 완료시켜
버퍼를 재사용하면 네이티브 사용 중인 데이터를 덮어쓸 수 있다. 문서가 폐기되면
유휴 버퍼는 즉시 분리하고, 사용 중인 버퍼는 실제 전달 완료 후 분리한다. 문서별
요청 제한은 현재 문서의 버퍼 수를 제한하지만, 취소를 무시하는 과거 producer 전체의
수명이나 브라우저 프로세스의 메모리까지 제한한다는 뜻은 아니다.

Linux 호스트는 UI 큐 진입 전후의 대상과 탐색·활성화 generation을 검사한다.
같은 nonce를 유지하는 재부모화도 이전에 예약된 전달을 취소한다. 명시적 길이의
UTF-8 입력은 WebKitGTK 호출 동안만 pin하고, callback의 native finish·GObject 해제·
관리형 root 해제가 끝난 뒤 Core 작업을 완료한다. WebKit 내부 복사는 남으므로
zero-copy 경로로 표현하지 않는다. 할당량 개선과 처리량·지연·브라우저 메모리는
각각 같은 workload로 비교해야 하며, 이 경로의 존재만으로 성능 통과를 선언하지 않는다.

### WK 응답 채널의 통합 설계

Mac의 바이너리 전달은 큰 Base64 JavaScript 소스를 반복 평가하는 대신
`WKScriptMessageHandlerWithReply`의 문자열 응답을 이용하는 경로로 통합한다.
별도 실험의 기능·메모리 결과는 이 설계의 근거이며, 제품 통합의 검증 완료를
뜻하지 않는다. `NSData`나 `ArrayBuffer`를 응답 객체로 보내는 설계가 아니다.
Core의 원시 바이트를 네이티브 소유 메모리로 복사한 뒤 Base64 JSON 문자열로
반환한다. 네이티브·브라우저의 인코딩과 복사는 남지만 Core의 큰 문자열 생성과
브라우저의 큰 스크립트 평가를 피한다.
[공개 reply 계약](https://github.com/WebKit/WebKit/blob/main/Source/WebKit/UIProcess/API/Cocoa/WKScriptMessageHandlerWithReply.h)은
허용되는 Foundation 응답 타입과 reply block의 최대 한 번 호출을 명시한다.

Core만 생성하는 빌림은 정확한 WebView, 문서 nonce·epoch, 요청 ID, 문자열로
표현되는 순번, 요청 취소 토큰에 묶인다. 권한·요청 정책·스트림 credit을 통과한
producer만 이 빌림을 만들 수 있다. 네이티브 pull은 이미 준비된 데이터를 받을
뿐 endpoint를 열거나 producer를 읽거나 Core credit을 늘리지 않는다.

문서 시작 시 원래의 Promise 연산·호출·JSON 파싱 함수를 캡처하고, Core가 bridge를
만드는 순간 실제 수신 함수를 연결한다. 공개 ready 이벤트 뒤에 변경 가능한 전역
bridge를 다시 찾지 않는다. 활성화 메타데이터로 이 연결을 선택하므로, 초기 native
commit이 관리형 Host 연결보다 먼저 발생해도 Host를 동기 조회할 필요가 없다.
연결 함수에 Core capability를 전달하지 않는다.

각 WebView는 대기 중·전송 중·수신 확인 대기 중인 네이티브 원시 payload를 합쳐
두 슬롯만 보관한다. 복사 전에 현재 토큰을 한 번만 승인하고, 예측할 수 없는
pull ticket과 수신 확인 토큰을 사용한다. 스크립트 메시지의 frame 정보는 handler가
연결된 프레임을 나타낸다. 같은 origin의 코드가 부모 handler와 권한을 함께
위임받은 경우까지 호출 코드의 원래 iframe으로 구분한다고 주장하지 않는다.
[handler frame의 same-origin 검사](https://github.com/WebKit/WebKit/blob/main/Source/WebCore/page/UserMessageHandler.cpp)도
이 경계를 뒷받침한다. 이 upstream 참조는 설치된 WebKit 빌드의 정확한 소스라는
뜻이 아니며, 실제 대상 엔진 검증을 별도로 유지한다.

네이티브 reply block을 호출한 순간과 JS 수신 함수가 실행된 순간은 다르다.
일반 script 경로의 `stream-end`가 마지막 바이너리보다 먼저 도착하지 않도록,
캡처한 수신 함수의 동기 실행 뒤 내부 ACK를 보낸다. ACK는 정확한 전달에 대해
한 번만 처리하고 **전송 슬롯만** 해제한다. 사용자가 스트림 항목을 소비했다는
증거나 Core 스트림 credit으로 해석하지 않는다.

정상 전달에 고정 ACK 제한 시간을 두지 않는다. 백그라운드·일시 정지된 문서는
제한된 슬롯을 보유하며 대기할 수 있다. 요청 취소·문서 교체·재부모화·창 종료·앱
종료는 guest 실행이나 추가 pull·ACK 없이 대기 등록을 해제하고, 예약된 네이티브
독자와 callback이 끝난 뒤에만 관리형 작업을 완료해야 한다. 요청 취소를 앱 전체
실패로 바꾸지 않으며, 전달 가능성이 생긴 뒤 다른 전송 방식으로 재시도하지 않는다.
문서별 256개 요청 제한은 현재 문서 세대에 적용된다. 취소를 무시하는 과거 세대의
애플리케이션 producer까지 전역적으로 제한한다는 보장은 아니다.

## origin·assets·profiles의 새 설계

과거 `tauri://` URL이나 profile 위치의 호환을 유지하지 않는다.
NetWiv-owned URL policy를 한 곳에서 정의한다.

- Windows local assets: `https://netwiv.localhost/`를 engine request interception으로 제공.
  OS DNS/네트워크로 fallback하지 않도록 해당 namespace를 완전히 소유한다.
- GTK/WK: `netwiv://app/` custom scheme. secure scheme 여부와 fetch/CORS/cookie 의미는
  각 엔진에서 검증한다. 플랫폼 간 origin 문자열 일치를 강제하지 않는다.
- SDK는 native origin을 hard-code하지 않고 bootstrap의 local asset base를 사용한다.
- browser profile은 앱 identity + profile ID로 분리. ephemeral profile은 별도 타입.
- engine version을 넘어 data directory를 억지로 재사용하지 않고 profile lock 및
  context 옵션 충돌을 시작 시 진단한다. old profile 자동 탐색·이관은 하지 않는다.

단일 scheme를 모든 OS에 억지로 맞추거나 localhost HTTP server를 모든 앱에 기본
실행하는 대안은 채택하지 않는다. loopback port/token/CORS/single-instance 복잡도가
늘고 OS interception 기능이 이미 있기 때문이다.

WebKitGTK의 선호 언어는 컨텍스트별 옵션처럼 보여도 프로세스 전역에 저장되고 모든
network process에 전파된다. 서로 다른 언어를 설정하면 기존 창의 HTTP 요청과 새 창의
`navigator.language`가 달라질 수 있으므로, Linux는 처음 생성한 컨텍스트의 언어를
프로세스 수명 동안 고정한다. 이후 충돌은 할당 전에 `NotSupportedException`으로
거부한다. `null` 기본값과 명시적 언어는 구별하며, 모든 컨텍스트나 세션을 닫아도
선택을 초기화하지 않는다. 공개 네이티브 API로 원래 전역 기본값을 복원할 수 없기
때문이다. 언어 변경은 별도 프로세스로 격리하며 JS 속성을 덮어써 격리를 가장하지
않는다. 프록시·프로필 격리와 언어 범위는 별개 계약이다.

ProtocolResponse는 status, ordered/multi headers, MIME, body ownership을 갖는다.
작은 응답은 ReadOnlyMemory, 큰 응답은 owned stream으로 전달할 수 있지만,
엔진이 incremental delivery를 보장하지 않으면 bounded buffering으로 내려간다.
“zero-copy 지원”을 선언하지 않는다.
Core는 path normalization, allowlist, symlink escape, MIME, CSP, Range/HEAD 정책을 소유한다.
파일 경로를 URL로 바꾸는 API보다 허용된 asset handle을 발급하는 API를 우선한다.
WebKitGTK 응답의 최종 HTTP 헤더에는 생성된 `Content-Type`과 표현 길이를 직접 넣는다.
`set_http_headers`가 앞서 설정한 MIME 헤더까지 교체하기 때문이다. 호출자의 중복
MIME·길이 헤더는 무시하고 CSP 등 나머지 헤더를 보존한다. MIME만 네이티브 객체에
설정하고 HTTP 헤더에서 빠뜨리면 `nosniff`가 정상 classic script 실행도 차단한다.

## 위험 순위와 통과 기준

1. **최우선:** stale-document response, forged sender, subframe privilege,
   protocol stop/reuse, shutdown callback. 실패하면 backend 전환 금지.
2. **높음:** async create rollback, profile sharing, COM/GObject/ObjC leak,
   reparent 후 parent identity, data stream lifetime.
3. **플랫폼 기능:** cookies, download, print, devtools, drag/drop, permissions,
   background throttling, zoom, child resize. 실제 계약별 지원 상태로 관리.
4. **성능:** startup, first IPC, bulk response, sustained channels, idle CPU,
   create/close 후 private memory 안정화. Rust 제거 자체는 향상 근거가 아니다.

request 등록 수와 owner roots의 균형은 functional test assertion으로 검증한다.
별도 사용자 환경 inventory나 diagnostic archive를 제품에 추가하지 않는다.
