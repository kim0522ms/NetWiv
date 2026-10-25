# 공통 런타임과 .NET API 재설계

## 관찰한 비용과 유지할 보장

이 절은 [원본 분석 기준](README.md)의 Rust 어댑터 경계를 설명한다.
아래 객체 경계와 의사 코드는 설계 의도이며 실제 공개 API 목록이 아니다.
현재 구현은 [툴체인 가이드](../desktop-toolchain.md)를 참조한다.

원본 `DesktopRuntime.InvokeResponseAsync`는 이미 해석된 command/context를 다시 JSON으로
만들고 request ID/TCS를 등록한다. Rust는 event proxy로 UI에 전달하고 다시 deserialize하여
문자열 command를 분기한다. 완료는 JSON 또는 별도 binary span으로 C#에 돌아온다.
이 왕복은 독립 native runtime의 ABI 경계 때문에 필요했다.
Rust 제거 후에도 이 구조를 유지할 이유는 없다.

반대로 승인, document generation 검사, 비동기 완료 소유권, exactly-once terminal state,
UI thread affinity는 언어와 관계없이 필요하다.
[`RuntimeJson`](../../src/NetWiv.Platform.Desktop/RuntimeJson.cs),
[`IDesktopRuntime`](../../src/NetWiv.Core/Runtime/IDesktopRuntime.cs),
[`commands.rs`](../../native/netwiv-native/src/runtime/commands.rs),
[`protocol.rs`](../../native/netwiv-native/src/runtime/protocol.rs)가 원본 경계다.

## 제안하는 객체 경계

```mermaid
flowchart TD
  JS["@netwiv/desktop"] --> Transport["OS WebView transport"]
  Transport --> Admission["Core: provenance / document / ACL"]
  Admission --> Decode["한 번의 command decoding"]
  CSharp["새 public C# SDK"] --> Typed
  Decode --> Typed["타입이 있는 내부 서비스"]
  Typed --> UI["UI dispatcher + object registry"]
  UI --> Windows["Win32 / WebView2"]
  UI --> Linux["GTK3 / WebKitGTK"]
  UI --> Mac["AppKit / WKWebView"]
  Admission --> Managed["기존 managed plugins"]
```

한 개의 거대한 `INativeEverything`이나 command별 class hierarchy를 만들지 않는다.
실제 수명이 다른 `DesktopSession`, `WindowHost`, `WebViewHost`,
`BrowserContext`, `MenuModel`, `TrayHost`, `ProtocolRequest`로 나눈다.
플랫폼 구현을 고르는 것은 composition root 한 곳이다. command model과
compatibility manifest에 OS 분기를 늘리지 않는다.

아래는 계약의 형태를 설명하는 의사 코드이며 그대로 추가할 public API가 아니다.

```csharp
internal interface IUiDispatcher
{
    bool CheckAccess();
    void Post(Action work); // 항상 큐에 넣음; stopped면 명시적으로 거절
    ValueTask<T> InvokeAsync<T>(Func<T> work, CancellationToken beforeAdmission);
}

internal readonly record struct DocumentLease(
    WebViewKey View, ulong Epoch, InvocationOrigin Origin);

internal interface IWebViewHost
{
    ValueTask NavigateAsync(Uri destination, CancellationToken beforeAdmission);
    void Evaluate(DocumentLease target, string script);
    ValueTask DisposeAsync(); // UI cleanup 완료까지
}
```

`InvocationOrigin`은 guest JSON으로 생성할 수 없는 내부 타입이다.
인증된 native ingress와 trusted backend 호출에서만 만든다.
정책 평가 결과를 private constructor를 가진 admission ticket으로 묶고,
backend operation이 이를 소비한다. 보안을 `isAuthorized: true`라는
외부 입력 가능한 bool 하나로 표현하지 않는다.
ticket은 요청·출처·세대에 묶이고 scope가 바뀌는 작업은 실행 시 재검사한다.
같은 프로세스의 신뢰된 C# 코드를 보안 sandbox로 격리한다는 뜻은 아니다.

과거 public `IDesktopRuntime`과 command string 입력을 보존하지 않는다.
새 backend contract는 typed service로 정의하고 기존 공개 SDK도 이 계약에 맞춰
재설계한다. 구형 interface 구현자용 adapter와 문자열 command forwarding을
유지할 필요가 없다. 브라우저의 외부 입력을 검사하는 ingress는 별도로 남긴다.

## UI dispatcher의 정확한 의미

세 OS 공통 규칙:

1. UI queue는 다중 생산자, 단일 소비자다. OS 객체 table의 writer는 UI 하나다.
2. `Post`는 UI 스레드에서 호출해도 inline 실행하지 않는다.
   `InvokeAsync`의 inline fast path는 dispatcher가 통제하는 안전 구간에만 허용한다.
3. WebView callback 안에서 modal UI나 await의 동기 대기를 시작하지 않는다.
   callback은 최소 데이터 capture 후 반환하고 다음 turn에서 일을 시작한다.
4. 한 drain은 작업 수 또는 시간 예산으로 제한한다. 큰 batch 후 다시 OS에 제어를
   넘긴다. 요청마다 wakeup을 보내는 대신 coalescing한다.
5. resize/mouse-move처럼 상태 값인 이벤트만 coalesce한다.
   close, command completion, channel 메시지는 버리지 않는다.
6. native 콜백 경계에서 예외를 잡아 요청 또는 session failure로 옮긴다.
   C/COM/ObjC 호출 프레임 밖으로 managed 예외를 전파하지 않는다.

Lost-wakeup 방지의 최소 알고리즘:

```text
enqueue:
  admission lock에서 Running 확인, work 소유권을 queue에 이전
  pendingWake 0->1 전이에 성공하면 OS wake
  wake 실패 시 session fault로 queued work를 완료; 성공으로 숨기지 않음
drain on UI:
  budget만큼 dequeue + execute
  pendingWake = 0
  queue가 비지 않았으면 CAS 0->1 후 다시 wake
```

생산자가 pendingWake를 읽는 시점과 소비자가 0으로 바꾸는 시점 사이에 들어오는
요청도 마지막 queue 검사 또는 생산자의 CAS가 깨운다.
admission/stop의 직렬화와 OS wake 대상의 수명은 별도 보장이 필요하다.
wake HWND/GSource/CFRunLoopSource를 제거하기 전에 생산자 입구를 닫는다.
전역 `lock`을 잡고 COM, AppKit, GTK 또는 사용자 callback을 호출하지 않는다.

pending 작업 수와 binary byte budget을 둔다. 한도를 넘은 요청은 enqueue 전에
명시적으로 실패시키고, 이미 받은 요청은 반드시 종료 결과를 준다.
프로토콜 request-body read도 한도·취소를 적용하며 UI에서 큰 stream을 끝까지 읽지 않는다.
구체적 기본 한도는 새 계약과 대표 workload를 측정해 정한다. 임의 숫자를
새 public 제한으로 선언하지 않는다.

## 수명 상태기계

### Session

`Created -> Starting -> Running -> Stopping -> Stopped`.
startup 실패도 `Stopping`의 cleanup 경로를 거친다. 한 session은 재시작하지 않는다.
새 session 생성 가능 여부와 프로세스 전역 AppKit/GTK 초기화는 분리한다.

### Window / WebView

`Allocated -> Creating -> Ready -> Closing -> Closed`.
생성 중 parent가 닫히면 generation을 폐기한다. 뒤늦게 받은 COM controller 또는
WK/GObject는 UI에서 해제하고 registry에 publish하지 않는다.
label 재사용과 OS pointer 재사용에 대비해 `(slot, generation)` key를 쓴다.
guest 숫자 RID와 internal key는 별도다.

### Request

`Admitted -> Executing -> Completed | Failed | Cancelled`.
queued cancellation과 executing cancellation을 구분한다.
완료 결과를 확정하는 소유자는 UI operation 또는 request completion registry 하나다.
`TaskCompletionSource`에는 `RunContinuationsAsynchronously`를 사용한다.
완료 전에 cancellation registration을 lock 밖에서 dispose한다.

**취소는 요청의 상태를 바꾸는 연산이다. 성공한 UI mutation을 되돌렸다는 뜻이 아니다.**
이미 창/메뉴를 만든 뒤 caller token이 취소됐다는 이유로 결과 핸들을 버리지 않는다.
before-admission 취소는 실행하지 않음, 지원되는 dialog의 중간 취소는 OS 종료 확인 후
취소 완료, 그 외 accepted mutation은 실제 결과를 반환한다.
이 취소 의미를 새 public 계약으로 명확히 정의한다.

### Protocol request

`Pending -> Responding -> Finished` 또는 `Pending -> Stopped`.
OS stop notification이 오면 task methods를 다시 부르지 않는다.
response는 UI에서 atomic take로 request registry에서 꺼내고,
slot generation 및 WebView/문서 수명을 검사한다.
실제 OS가 응답 중 reentrant stop을 허용하면 각 후속 호출 전에 상태를 재검사한다.
response buffer는 OS가 다 읽을 때까지 살아 있어야 한다.

## 자원 소유권

| 자원 | 소유자 | 해제 규칙 |
| --- | --- | --- |
| HWND, NSWindow, GtkWidget | WindowHost | UI thread, child WebView 이후 |
| COM controller / WKWebView / WebKitWebView | WebViewHost | 이벤트 해제 → request 정리 → engine object |
| environment / data store / WebContext | BrowserContext | 마지막 WebView 이후; profile 종료와 파일 삭제는 별개 |
| native event handler / GCHandle | callback registration | native unsubscribe와 inflight callback 종료 이후 |
| borrowed native UTF-8/UTF-16 | 해당 native callback | callback 안에서 managed 값으로 복사 |
| response stream / byte owner | ProtocolRequest | 완료·stop까지 retain; 이후 정확히 한 번 dispose |
| 메뉴 부착 및 alias | MenuModel + attachment | alias close는 lease 감소; attachment 수명은 독립 |
| UI-affine native handle | UI host | SafeHandle finalizer에서 무조건 destroy 금지 |

`SafeHandle`은 임의 스레드 close가 허용된 OS handle에 쓴다.
UI-affine 객체는 명시적 `DisposeAsync` 및 session의 마지막 sweep이 주 정리 경로다.
finalizer가 이미 종료한 dispatcher에 일을 보내도록 설계하지 않는다.

## 종료 알고리즘

1. admission을 닫고 session epoch를 바꾼다. 새 요청은 즉시 실패.
2. document lease, guest event/channel listener를 무효화한다.
3. dialog 취소·native ingress unsubscribe를 시작한다.
4. pending protocol은 OS가 아직 유효하면 종료 응답/오류로 완료한다.
   stop된 WK task에는 어떤 `did*` 호출도 하지 않는다.
5. accepted managed 요청을 실패/취소/실제 완료 중 정확히 하나로 종결한다.
6. tray 및 window menu attachment를 떼고 alias/resource를 정리한다.
7. WebView → browser context → window 순서로 UI native 객체를 정리한다.
8. 잔여 callback을 막고 wake source를 폐기, event loop 반환 후 managed roots를 해제한다.

OS가 계속 사용하는 객체를 timeout만으로 free하지 않는다. bounded shutdown
deadline을 넘으면 session fault로 보고하고 안전한 OS teardown 경로를 선택한다.
hard process 종료는 제품 정책이며 일반 dispose 구현에 숨기지 않는다.

## interop 구현 선택

- Windows: `LibraryImport`, `GeneratedComInterface`, `GeneratedComClass`.
  vtable slot, inherited interface, HRESULT, string allocator를 공식 SDK로 검증한다.
  RCW 기반 임의 COM import, dynamic activation과 runtime IL generation은 채택하지 않는다.
- Linux: GI metadata에서 검토 가능한 정적 C# binding을 생성하거나 필요한 선언만
  관리한다. runtime GI discovery는 하지 않는다. transfer-full/none,
  floating ref, callback destroy-notify를 생성 정보에 포함한다.
- macOS: scalar ObjC message는 고정 signature P/Invoke 또는 정적 binding,
  구조체 반환·block·exception은 검증된 signature별 entry point로 제한한다.
  `objc_msgSend` 하나를 모든 타입에 cast하는 generic marshaller는 만들지 않는다.

macOS **선택안은 작은 ObjC shim**이다. AppKit delegate forwarding, blocks 및
`@try/@catch`를 처리하되 policy·JSON command switch·resource table는 넣지 않는다.
직접 C# reverse P/Invoke + ObjC class 등록도 NativeAOT와 원리적으로 양립하지만,
Apple runtime ABI와 예외를 끝까지 떠안는 유지보수 비용이 크다.
shim은 framework maintainer가 clang으로 build하고 NuGet에 전달한다.
사용자는 clang이나 Rust가 필요 없어야 한다. ABI 버전은 shim의 작은 경계에만 남긴다.

관련 1차 자료:
[.NET generated COM](https://learn.microsoft.com/en-us/dotnet/standard/native-interop/comwrappers-source-generation),
[NativeAOT interop](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/interop),
[WebView2 threading](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/threading-model),
[GLib invoke_full](https://docs.gtk.org/glib/method.MainContext.invoke_full.html).
