#include "../../native/netwiv-apple/netwiv_apple.m"
#include <assert.h>

// Object-level scheduling regression; actual WK loading is tested by
// --navigation-failures and --history-zoom, not this stand-in view.
@interface NWNavigationTestView : NSObject
@property(nonatomic, strong) WKNavigation *next;
- (WKNavigation *)loadRequest:(NSURLRequest *)request;
- (void)stopLoading;
@end
@implementation NWNavigationTestView
- (WKNavigation *)loadRequest:(NSURLRequest *)request { (void)request; return self.next; }
- (void)stopLoading { }
@end

static uint64_t failedGeneration;
static int failures;
static void failed(void *context, int event, const char *value, const char *source, int provisional, void *task) {
    (void)context; (void)value; (void)source;
    assert(event == NW_NAVIGATION_FAILED && provisional);
    failedGeneration = (uint64_t)(uintptr_t)task;
    failures++;
}

int main(void) {
    @autoreleasepool {
        assert(nw_apple_abi_version() == 9);
        NWWindow *owner = [NWWindow new]; owner.callback = failed;
        NWNavigationTestView *view = [NWNavigationTestView new];
        owner.webView = (WKWebView *)(id)view;
        WKNavigation *first = (WKNavigation *)(id)[NSObject new];
        WKNavigation *second = (WKNavigation *)(id)[NSObject new];
        [owner webView:owner.webView didStartProvisionalNavigation:first];
        [owner webView:owner.webView didFailProvisionalNavigation:first withError:[NSError errorWithDomain:NSURLErrorDomain code:NSURLErrorCancelled userInfo:nil]];
        assert(failures == 1 && !owner.activeNavigation);
        void *handle = (__bridge void *)owner;
        uint64_t captured = failedGeneration;
        assert(nw_apple_window_navigation_generation(handle) == captured);
        view.next = second;
        assert(nw_apple_window_navigate(handle, "netwiv://app/second.html"));
        // Deferred A failure cleanup must reject the newly admitted B.
        assert(nw_apple_window_navigation_generation(handle) != captured);
        assert(owner.activeNavigation == second);
        [owner webView:owner.webView didFailProvisionalNavigation:first withError:[NSError errorWithDomain:NSURLErrorDomain code:NSURLErrorCancelled userInfo:nil]];
        assert(failures == 1 && owner.activeNavigation == second);
        [owner webView:owner.webView didFailProvisionalNavigation:second withError:[NSError errorWithDomain:NSURLErrorDomain code:NSURLErrorCancelled userInfo:nil]];
        captured = failedGeneration;
        [owner webView:owner.webView didStartProvisionalNavigation:first];
        assert(nw_apple_window_navigation_generation(handle) != captured);
        assert(nw_apple_webview_history(handle, 1));
        [owner webView:owner.webView didFailProvisionalNavigation:first withError:[NSError errorWithDomain:NSURLErrorDomain code:NSURLErrorCancelled userInfo:nil]];
        assert(failures == 2 && !owner.activeNavigation);
        owner.callback = NULL; owner.webView = nil;
        puts("PASS: exact navigation failure identity, queued failure supersession fence, guest start and explicit Stop cancellation");
    }
    return 0;
}
