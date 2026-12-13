#import <AppKit/AppKit.h>
#import <WebKit/WebKit.h>
#import <Network/Network.h>
#include <stdlib.h>
#include <string.h>
#import "netwiv_apple.h"

static void emit_active_window_focus(void);

@interface NWApplication : NSObject <NSApplicationDelegate>
@property(nonatomic, assign) CFRunLoopSourceRef source;
@property(nonatomic, assign) nw_wake_callback callback;
@property(nonatomic, assign) void *context;
@property(nonatomic, assign) nw_application_callback events;
@end
@implementation NWApplication
- (void)applicationDidBecomeActive:(NSNotification *)notification {
    (void)notification;
    emit_active_window_focus();
}
- (BOOL)applicationShouldTerminateAfterLastWindowClosed:(NSApplication *)application { (void)application; return NO; }
- (NSApplicationTerminateReply)applicationShouldTerminate:(NSApplication *)application {
    (void)application;
    if (_events) _events(_context, 3, 0, NULL);
    return NSTerminateCancel;
}
- (BOOL)applicationShouldHandleReopen:(NSApplication *)application hasVisibleWindows:(BOOL)visible {
    (void)application; (void)visible;
    if (_events) _events(_context, 1, 0, NULL);
    return YES;
}
- (void)application:(NSApplication *)application openURLs:(NSArray<NSURL *> *)urls {
    (void)application;
    const char **values = NULL;
    @try {
        if (urls.count > NW_ACTIVATION_MAX_URLS) { if (_events) _events(_context, 4, 0, NULL); return; }
        NSUInteger remaining = NW_ACTIVATION_MAX_UTF8_BYTES;
        for (NSURL *url in urls) {
            NSUInteger length = [url.absoluteString lengthOfBytesUsingEncoding:NSUTF8StringEncoding];
            if (length > remaining) { if (_events) _events(_context, 4, 0, NULL); return; }
            remaining -= length;
        }
        values = calloc(MAX((NSUInteger)1, urls.count), sizeof(char *));
        if (!values) { if (_events) _events(_context, 4, 0, NULL); return; }
        for (NSUInteger index = 0; index < urls.count; index++) values[index] = urls[index].absoluteString.UTF8String;
        if (_events) _events(_context, 2, urls.count, values);
    } @catch (NSException *exception) { (void)exception; if (_events) _events(_context, 4, 0, NULL); }
    @finally { free(values); }
}
- (void)dealloc {
    if (_source) {
        CFRunLoopRemoveSource(CFRunLoopGetMain(), _source, kCFRunLoopCommonModes);
        CFRelease(_source);
    }
}
@end

static void wake_source(void *info) {
    @autoreleasepool {
        NWApplication *application = (__bridge NWApplication *)info;
        if (application.callback) application.callback(application.context);
    }
}

@class NWBinarySink;
@interface NWWindow : NSObject <WKNavigationDelegate, WKScriptMessageHandler,
                                WKURLSchemeHandler, NSWindowDelegate>
@property(nonatomic, strong) NSWindow *window;
@property(nonatomic, strong) WKWebView *webView;
@property(nonatomic, assign) BOOL disablePageScripts;
@property(nonatomic, strong) NWBinarySink *binary;
@property(nonatomic, strong) WKNavigation *activeNavigation;
@property(nonatomic, assign) uint64_t navigationGeneration;
@property(nonatomic, assign) nw_window_callback callback;
@property(nonatomic, assign) void *context;
@property(nonatomic, assign) BOOL ownsWindow;
@property(nonatomic, strong) NSVisualEffectView *effect;
@property(nonatomic, assign) BOOL cursorHidden;
@property(nonatomic, assign) BOOL cursorHiddenApplied;
@property(nonatomic, assign) BOOL cursorLocked;
@property(nonatomic, assign) BOOL cursorLockApplied;
@property(nonatomic, assign) BOOL hitTestVisible;
@property(nonatomic, assign) NSInteger attention;
- (void)emit:(int)event value:(const char *)value source:(const char *)source
    mainFrame:(int)mainFrame task:(void *)task;
- (void)updateCursorState;
@end

#include "netwiv_apple_binary.inc"

@implementation NWWindow
- (void)webView:(WKWebView *)view decidePolicyForNavigationAction:(WKNavigationAction *)action
    preferences:(WKWebpagePreferences *)preferences
    decisionHandler:(void (^)(WKNavigationActionPolicy, WKWebpagePreferences *))decisionHandler {
    (void)view;
    if (action.targetFrame.mainFrame) preferences.allowsContentJavaScript = !_disablePageScripts;
    decisionHandler(WKNavigationActionPolicyAllow, preferences);
}
- (void)updateCursorState {
    BOOL hide = _cursorHidden && _window.keyWindow;
    if (hide != _cursorHiddenApplied) { if (hide) [NSCursor hide]; else [NSCursor unhide]; _cursorHiddenApplied = hide; }
    BOOL lock = _cursorLocked && _window.keyWindow;
    if (lock != _cursorLockApplied && CGAssociateMouseAndMouseCursorPosition(!lock) == kCGErrorSuccess) _cursorLockApplied = lock;
}
- (void)emit:(int)event value:(const char *)value source:(const char *)source
    mainFrame:(int)mainFrame task:(void *)task {
    if (self.callback) self.callback(self.context, event, value, source, mainFrame, task);
}
- (void)webView:(WKWebView *)webView didStartProvisionalNavigation:(WKNavigation *)navigation {
    (void)webView;
    self.navigationGeneration++;
    self.activeNavigation = navigation;
}
- (void)webView:(WKWebView *)webView didCommitNavigation:(WKNavigation *)navigation {
    if (!navigation || self.activeNavigation != navigation) return;
    [self emit:NW_COMMIT value:webView.URL.absoluteString.UTF8String
        source:NULL mainFrame:1 task:NULL];
}
- (void)webView:(WKWebView *)webView didFinishNavigation:(WKNavigation *)navigation {
    (void)webView;
    if (self.activeNavigation == navigation) self.activeNavigation = nil;
}
- (void)navigationFailed:(WKNavigation *)navigation provisional:(BOOL)provisional {
    __attribute__((objc_precise_lifetime)) NWWindow *owner = self;
    if (!navigation || owner.activeNavigation != navigation) return;
    owner.activeNavigation = nil;
    /* Clear the exact token before managed cleanup can close this owner. A late
       cancellation for a superseded navigation cannot revoke its replacement. */
    [owner emit:NW_NAVIGATION_FAILED value:NULL source:NULL mainFrame:provisional ? 1 : 0
        task:(void *)(uintptr_t)owner.navigationGeneration];
}
- (void)webView:(WKWebView *)webView didFailProvisionalNavigation:(WKNavigation *)navigation withError:(NSError *)error {
    (void)webView; (void)error;
    [self navigationFailed:navigation provisional:YES];
}
- (void)webView:(WKWebView *)webView didFailNavigation:(WKNavigation *)navigation withError:(NSError *)error {
    (void)webView; (void)error;
    [self navigationFailed:navigation provisional:NO];
}
- (void)userContentController:(WKUserContentController *)controller
      didReceiveScriptMessage:(WKScriptMessage *)message {
    (void)controller;
    if (![message.body isKindOfClass:NSString.class]) return;
    [self emit:NW_MESSAGE value:[(NSString *)message.body UTF8String]
        source:message.frameInfo.request.URL.absoluteString.UTF8String
        mainFrame:message.frameInfo.mainFrame ? 1 : 0 task:NULL];
}
- (void)webView:(WKWebView *)webView startURLSchemeTask:(id<WKURLSchemeTask>)task {
    (void)webView;
    [self emit:NW_SCHEME_START value:task.request.URL.absoluteString.UTF8String
        source:NULL mainFrame:0 task:(__bridge void *)task];
}
- (void)webView:(WKWebView *)webView stopURLSchemeTask:(id<WKURLSchemeTask>)task {
    (void)webView;
    [self emit:NW_SCHEME_STOP value:NULL source:NULL mainFrame:0 task:(__bridge void *)task];
}
- (void)webViewWebContentProcessDidTerminate:(WKWebView *)webView {
    (void)webView;
    [self emit:NW_CRASH value:NULL source:NULL mainFrame:0 task:NULL];
}
- (void)windowWillClose:(NSNotification *)notification {
    (void)notification;
    [self emit:NW_CLOSED value:NULL source:NULL mainFrame:0 task:NULL];
}
- (BOOL)windowShouldClose:(NSWindow *)window {
    (void)window;
    [self emit:NW_CLOSE_REQUEST value:NULL source:NULL mainFrame:0 task:NULL];
    return NO;
}
- (void)windowDidResize:(NSNotification *)notification { (void)notification; [self emit:NW_WINDOW_CHANGED value:NULL source:NULL mainFrame:0 task:NULL]; }
- (void)windowDidMove:(NSNotification *)notification { (void)notification; [self emit:NW_WINDOW_CHANGED value:NULL source:NULL mainFrame:0 task:NULL]; }
- (void)windowDidChangeBackingProperties:(NSNotification *)notification { (void)notification; [self emit:NW_WINDOW_CHANGED value:NULL source:NULL mainFrame:1 task:NULL]; }
- (void)windowDidMiniaturize:(NSNotification *)notification { (void)notification; [self emit:NW_WINDOW_CHANGED value:NULL source:NULL mainFrame:2 task:NULL]; }
- (void)windowDidDeminiaturize:(NSNotification *)notification { (void)notification; [self emit:NW_WINDOW_CHANGED value:NULL source:NULL mainFrame:2 task:NULL]; }
- (void)windowDidEnterFullScreen:(NSNotification *)notification { (void)notification; [self emit:NW_WINDOW_CHANGED value:NULL source:NULL mainFrame:2 task:NULL]; }
- (void)windowDidExitFullScreen:(NSNotification *)notification { (void)notification; [self emit:NW_WINDOW_CHANGED value:NULL source:NULL mainFrame:2 task:NULL]; }
- (void)windowDidFailToEnterFullScreen:(NSWindow *)window { (void)window; [self emit:NW_WINDOW_STATE_FAILED value:"enter" source:NULL mainFrame:0 task:NULL]; }
- (void)windowDidFailToExitFullScreen:(NSWindow *)window { (void)window; [self emit:NW_WINDOW_STATE_FAILED value:"exit" source:NULL mainFrame:0 task:NULL]; }
- (void)windowDidBecomeKey:(NSNotification *)notification { (void)notification; [self updateCursorState]; [self emit:NW_WINDOW_CHANGED value:NULL source:NULL mainFrame:3 task:NULL]; }
- (void)windowDidResignKey:(NSNotification *)notification { (void)notification; [self updateCursorState]; [self emit:NW_WINDOW_CHANGED value:NULL source:NULL mainFrame:3 task:NULL]; }
@end

static void emit_active_window_focus(void) {
    NSWindow *window = NSApp.keyWindow;
    NWWindow *owner = [window.delegate isKindOfClass:NWWindow.class] ? (NWWindow *)window.delegate : nil;
    if (owner && owner.ownsWindow && owner.window == window && owner.webView && owner.callback)
        [owner emit:NW_WINDOW_CHANGED value:NULL source:NULL mainFrame:3 task:NULL];
}

@interface NWWebView : WKWebView
@property(nonatomic, strong) NSCursor *forcedCursor;
@property(nonatomic, weak) NWWindow *dropOwner;
@property(nonatomic, assign) int dropMode;
@property(nonatomic, assign) int zoomKeys;
@property(nonatomic, copy) NSArray<NSString *> *dropPaths;
@property(nonatomic, assign) uint64_t dropNavigation;
@property(nonatomic, assign) NSInteger dropSequence;
@end
@implementation NWWebView
- (BOOL)performKeyEquivalent:(NSEvent *)event {
    if (_zoomKeys >= 0 && (event.modifierFlags & (NSEventModifierFlagCommand | NSEventModifierFlagOption | NSEventModifierFlagControl)) == NSEventModifierFlagCommand) {
        NSString *key = event.charactersIgnoringModifiers;
        if ([key isEqualToString:@"0"] || [key isEqualToString:@"+"] || [key isEqualToString:@"="] || [key isEqualToString:@"-"]) {
            if (_zoomKeys) self.pageZoom = [key isEqualToString:@"0"] ? 1.0 :
                fmin(5.0, fmax(0.25, self.pageZoom * ([key isEqualToString:@"-"] ? 1.0 / 1.1 : 1.1)));
            return YES;
        }
    }
    return [super performKeyEquivalent:event];
}
- (BOOL)emitDrop:(id<NSDraggingInfo>)sender kind:(int)kind {
    NWWindow *owner = _dropOwner;
    if (!owner || !owner.callback || !_dropPaths || _dropMode != 2 || _dropSequence != sender.draggingSequenceNumber ||
        _dropNavigation != owner.navigationGeneration || self.window != owner.window) return NO;
    NSView *content = owner.window.contentView;
    NSPoint local = [self convertPoint:sender.draggingLocation fromView:nil];
    NSPoint client = [content convertPoint:sender.draggingLocation fromView:nil];
    if (!self.flipped) local.y = self.bounds.size.height - local.y;
    if (!content.flipped) client.y = content.bounds.size.height - client.y;
    NSData *data = [NSJSONSerialization dataWithJSONObject:@[@(local.x), @(local.y), @(client.x), @(client.y), _dropPaths]
        options:0 error:nil];
    if (!data) return NO;
    NSString *payload = [[NSString alloc] initWithData:data encoding:NSUTF8StringEncoding];
    [owner emit:NW_EXTERNAL_DROP value:payload.UTF8String source:NULL mainFrame:kind task:NULL];
    return YES;
}
- (NSDragOperation)draggingEntered:(id<NSDraggingInfo>)sender {
    _dropPaths = nil;
    if (!_dropMode) return [super draggingEntered:sender];
    if (_dropMode != 2 || !(sender.draggingSourceOperationMask & NSDragOperationCopy)) return NSDragOperationNone;
    NSArray *urls = [sender.draggingPasteboard readObjectsForClasses:@[NSURL.class]
        options:@{NSPasteboardURLReadingFileURLsOnlyKey: @YES}];
    if (!urls.count || urls.count > 1024) return NSDragOperationNone;
    NSMutableArray *paths = [NSMutableArray arrayWithCapacity:urls.count];
    for (NSURL *url in urls) {
        if (!url.isFileURL || !url.path.isAbsolutePath) return NSDragOperationNone;
        [paths addObject:url.path];
    }
    _dropPaths = paths;
    _dropSequence = sender.draggingSequenceNumber;
    _dropNavigation = _dropOwner.navigationGeneration;
    return [self emitDrop:sender kind:0] ? NSDragOperationCopy : NSDragOperationNone;
}
- (NSDragOperation)draggingUpdated:(id<NSDraggingInfo>)sender {
    if (!_dropMode) return [super draggingUpdated:sender];
    return [self emitDrop:sender kind:1] ? NSDragOperationCopy : NSDragOperationNone;
}
- (void)draggingExited:(id<NSDraggingInfo>)sender {
    if (!_dropMode) { [super draggingExited:sender]; return; }
    [self emitDrop:sender kind:2];
    _dropPaths = nil;
}
- (BOOL)prepareForDragOperation:(id<NSDraggingInfo>)sender {
    if (!_dropMode) return [super prepareForDragOperation:sender];
    return _dropPaths && _dropSequence == sender.draggingSequenceNumber && _dropNavigation == _dropOwner.navigationGeneration;
}
- (BOOL)performDragOperation:(id<NSDraggingInfo>)sender {
    if (!_dropMode) return [super performDragOperation:sender];
    BOOL accepted = [self emitDrop:sender kind:3];
    _dropPaths = nil;
    return accepted;
}
- (void)concludeDragOperation:(id<NSDraggingInfo>)sender {
    if (!_dropMode) [super concludeDragOperation:sender];
}
- (void)resetCursorRects {
    [super resetCursorRects];
    if (_forcedCursor) [self addCursorRect:self.bounds cursor:_forcedCursor];
}
- (void)cursorUpdate:(NSEvent *)event { if (_forcedCursor) [_forcedCursor set]; else [super cursorUpdate:event]; }
@end

@interface NWNativeWindow : NSWindow
@property(nonatomic, assign) BOOL inputEnabled;
@property(nonatomic, assign) BOOL allowsFocus;
@end
@implementation NWNativeWindow
- (BOOL)canBecomeKeyWindow { return _inputEnabled && _allowsFocus; }
- (BOOL)canBecomeMainWindow { return _inputEnabled && _allowsFocus; }
- (void)sendEvent:(NSEvent *)event { if (_inputEnabled) [super sendEvent:event]; }
@end

static int release_window(NWWindow *owner) {
    /* WebKit can retain its scheme delegate after the WKWebView closes. */
    int success = 1;
    @try { [owner.binary clear]; } @catch (NSException *exception) { (void)exception; success = 0; }
    owner.callback = NULL;
    owner.context = NULL;
    owner.activeNavigation = nil;
    owner.navigationGeneration++;
    owner.cursorHidden = NO; owner.cursorLocked = NO;
    [owner updateCursorState];
    if (owner.attention) [NSApp cancelUserAttentionRequest:owner.attention];
    WKWebView *webView = owner.webView;
    NSWindow *window = owner.window;
    owner.webView = nil;
    owner.window = nil;
    /* Continue cleanup if one framework operation raises. Strong local owners
       keep each object alive while the managed/native retain cycle is broken. */
#define NW_CLEANUP(operation) @try { operation; } @catch (NSException *exception) { (void)exception; success = 0; }
    NW_CLEANUP(webView.navigationDelegate = nil)
    NW_CLEANUP([webView.configuration.userContentController removeScriptMessageHandlerForName:@NW_SCHEME])
    NW_CLEANUP([webView.configuration.userContentController removeScriptMessageHandlerForName:@NW_SCHEME "_binary" contentWorld:WKContentWorld.pageWorld])
    owner.binary = nil;
    NW_CLEANUP([webView stopLoading])
    NW_CLEANUP([webView removeFromSuperview])
    if (owner.ownsWindow) {
        NW_CLEANUP(window.delegate = nil)
        NW_CLEANUP([window close])
    }
    owner.effect = nil;
#undef NW_CLEANUP
    return success;
}

_Static_assert(sizeof(nw_apple_window_snapshot) == 88, "Window snapshot ABI layout");
_Static_assert(offsetof(nw_apple_window_snapshot, focusable) == 84, "Window focus policy ABI offset");
_Static_assert(sizeof(nw_apple_webview_snapshot) == 24, "WebView snapshot ABI layout");
_Static_assert(sizeof(nw_apple_monitor) == 80, "Monitor ABI layout");
uint32_t nw_apple_abi_version(void) { return 9; }
int nw_apple_is_main_thread(void) { return NSThread.isMainThread ? 1 : 0; }
void *nw_apple_application_create(nw_wake_callback callback, nw_application_callback events, void *context) {
    if (!NSThread.isMainThread) return NULL;
    @autoreleasepool {
    NWApplication *application = [NWApplication new];
    @try {
        [NSApplication sharedApplication];
        [NSApp setActivationPolicy:NSApplicationActivationPolicyRegular];
        application.callback = callback;
        application.context = context;
        application.events = events;
        CFRunLoopSourceContext sourceContext = {0};
        sourceContext.info = (__bridge void *)application;
        sourceContext.perform = wake_source;
        application.source = CFRunLoopSourceCreate(kCFAllocatorDefault, 0, &sourceContext);
        if (!application.source) return NULL;
        CFRunLoopAddSource(CFRunLoopGetMain(), application.source, kCFRunLoopCommonModes);
        NSApp.delegate = application;
        [NSApp finishLaunching];
        return (__bridge_retained void *)application;
    } @catch (NSException *exception) {
        (void)exception;
        application.callback = NULL; application.events = NULL; application.context = NULL;
        if (NSApp.delegate == application) NSApp.delegate = nil;
        return NULL;
    }
    }
}
int nw_apple_application_run(void *application) {
    (void)application;
    @autoreleasepool {
        @try { [NSApp run]; return 1; }
        @catch (NSException *exception) { (void)exception; return 0; }
    }
}
void nw_apple_application_wake(void *handle) {
    NWApplication *application = (__bridge NWApplication *)handle;
    CFRunLoopSourceSignal(application.source);
    CFRunLoopWakeUp(CFRunLoopGetMain());
}
void nw_apple_application_stop(void *application) {
    (void)application;
    [NSApp stop:nil];
    NSEvent *event = [NSEvent otherEventWithType:NSEventTypeApplicationDefined
        location:NSZeroPoint modifierFlags:0 timestamp:0 windowNumber:0
        context:nil subtype:0 data1:0 data2:0];
    [NSApp postEvent:event atStart:YES];
}
void nw_apple_application_release(void *application) {
    NWApplication *owner = (__bridge_transfer NWApplication *)application;
    owner.callback = NULL; owner.events = NULL; owner.context = NULL;
    if (NSApp.delegate == owner) NSApp.delegate = nil;
}

void *nw_apple_window_create(const char *title, int width, int height, int visible,
                            const char *script, void *browser_context, nw_window_callback callback, void *context) {
    NWWindow *owner = [NWWindow new];
    @try {
        owner.callback = callback;
        owner.context = context;
        owner.ownsWindow = YES;
        owner.hitTestVisible = YES;
        WKWebViewConfiguration *configuration = [WKWebViewConfiguration new];
        configuration.websiteDataStore = browser_context ? (__bridge WKWebsiteDataStore *)browser_context : WKWebsiteDataStore.nonPersistentDataStore;
        [configuration setURLSchemeHandler:owner forURLScheme:@NW_SCHEME];
        [configuration.userContentController addScriptMessageHandler:owner name:@NW_SCHEME];
        owner.binary = [[NWBinarySink alloc] initWithOwner:owner];
        [configuration.userContentController addScriptMessageHandlerWithReply:owner.binary contentWorld:WKContentWorld.pageWorld name:@NW_SCHEME "_binary"];
        WKUserScript *userScript = [[WKUserScript alloc]
            initWithSource:[NSString stringWithUTF8String:script]
            injectionTime:WKUserScriptInjectionTimeAtDocumentStart forMainFrameOnly:YES];
        [configuration.userContentController addUserScript:userScript];
        owner.window = [[NWNativeWindow alloc] initWithContentRect:NSMakeRect(0, 0, width, height)
            styleMask:NSWindowStyleMaskTitled | NSWindowStyleMaskClosable |
                NSWindowStyleMaskMiniaturizable | NSWindowStyleMaskResizable
            backing:NSBackingStoreBuffered defer:NO];
        owner.window.releasedWhenClosed = NO;
        ((NWNativeWindow *)owner.window).inputEnabled = YES;
        ((NWNativeWindow *)owner.window).allowsFocus = YES;
        owner.window.title = [NSString stringWithUTF8String:title];
        owner.window.delegate = owner;
        owner.webView = [[NWWebView alloc] initWithFrame:owner.window.contentView.bounds
            configuration:configuration];
        owner.webView.autoresizingMask = NSViewWidthSizable | NSViewHeightSizable;
        owner.webView.navigationDelegate = owner;
        [owner.window.contentView addSubview:owner.webView];
        [owner.window center];
        if (visible) [owner.window makeKeyAndOrderFront:nil];
        return (__bridge_retained void *)owner;
    } @catch (NSException *exception) {
        (void)exception;
        release_window(owner);
        return NULL;
    }
}
void *nw_apple_window_handle(void *window) {
    return (__bridge void *)((__bridge NWWindow *)window).window;
}
#define NW_OPERATION(...) @try { __VA_ARGS__; return 1; } @catch (NSException *exception) { (void)exception; return 0; }
int nw_apple_window_title(void *window, const char *title) {
    NW_OPERATION(((__bridge NWWindow *)window).window.title = [NSString stringWithUTF8String:title])
}
int nw_apple_window_bounds(void *window, int width, int height) {
    NW_OPERATION([((__bridge NWWindow *)window).window setContentSize:NSMakeSize(width, height)])
}
int nw_apple_window_show(void *window) {
    NW_OPERATION([((__bridge NWWindow *)window).window orderFront:nil])
}
static int activate_application(void) {
#pragma clang diagnostic push
#pragma clang diagnostic ignored "-Wdeprecated-declarations"
    return [NSRunningApplication.currentApplication activateWithOptions:NSApplicationActivateIgnoringOtherApps] ? 1 : 0;
#pragma clang diagnostic pop
}
int nw_apple_window_activate_application(void *window) {
    NW_OPERATION(NWWindow *owner = (__bridge NWWindow *)window;
        NWNativeWindow *parent = (NWNativeWindow *)owner.window;
        if (!owner.ownsWindow || !parent || !owner.webView || !parent.inputEnabled || !parent.allowsFocus || !parent.visible || parent.miniaturized) return 0;
        return activate_application())
}
int nw_apple_window_focus(void *window) {
    NW_OPERATION(NWWindow *owner = (__bridge NWWindow *)window;
        NWNativeWindow *parent = (NWNativeWindow *)owner.window;
        if (!owner.ownsWindow || !parent || !owner.webView || !parent.inputEnabled || !parent.allowsFocus || !parent.visible || parent.miniaturized) return 0;
        [parent makeKeyAndOrderFront:nil])
}
int nw_apple_webview_policies(void *window, int javascript, int zoom_keys, int inspectable) {
    NW_OPERATION(NWWindow *owner = (__bridge NWWindow *)window;
        NWWebView *view = (NWWebView *)owner.webView;
        if (!view) return 0;
        owner.disablePageScripts = javascript == 0;
        view.zoomKeys = zoom_keys;
        if (@available(macOS 13.3, *)) view.inspectable = inspectable != 0;
        else if (inspectable) return 0)
}
int nw_apple_webview_drop_mode(void *window, int mode) {
    NW_OPERATION(NWWindow *owner = (__bridge NWWindow *)window;
        NWWebView *view = (NWWebView *)owner.webView;
        if (!view || mode < 0 || mode > 2) return 0;
        view.dropPaths = nil;
        view.dropOwner = owner;
        view.dropMode = mode)
}
int nw_apple_webview_focus(void *window) {
    NW_OPERATION(NWWindow *owner = (__bridge NWWindow *)window;
        NWNativeWindow *parent = (NWNativeWindow *)owner.window;
        if (!parent || !owner.webView || !parent.inputEnabled || !parent.allowsFocus || !parent.visible || parent.miniaturized ||
            !NSApp.active || !parent.keyWindow || owner.webView.window != parent || owner.webView.hiddenOrHasHiddenAncestor) return 0;
        return [parent makeFirstResponder:owner.webView] ? 1 : 0)
}
int nw_apple_window_focusable(void *window, int focusable) {
    NW_OPERATION(((NWNativeWindow *)((__bridge NWWindow *)window).window).allowsFocus = focusable != 0)
}
int nw_apple_window_menu_fullscreen(void *native_window) {
    @try {
        NSWindow *window = (__bridge NSWindow *)native_window;
        NWWindow *owner = [window.delegate isKindOfClass:NWWindow.class] ? (NWWindow *)window.delegate : nil;
        if (!owner || !owner.ownsWindow || owner.window != window || !owner.webView || !owner.callback ||
            ![window isKindOfClass:NWNativeWindow.class]) return 0;
        BOOL fullscreen = (window.styleMask & NSWindowStyleMaskFullScreen) != 0;
        NWNativeWindow *native = (NWNativeWindow *)window;
        if (!fullscreen && (!native.allowsFocus || !native.inputEnabled)) return 0;
        [window toggleFullScreen:nil];
        return 1;
    } @catch (NSException *exception) { (void)exception; return 0; }
}
int nw_apple_window_navigate(void *window, const char *uri) {
    NW_OPERATION(NWWindow *owner = (__bridge NWWindow *)window;
        owner.navigationGeneration++;
        owner.activeNavigation = nil;
        owner.activeNavigation = [owner.webView loadRequest:
            [NSURLRequest requestWithURL:[NSURL URLWithString:[NSString stringWithUTF8String:uri]]]];
        return owner.activeNavigation ? 1 : 0;)
}
uint64_t nw_apple_window_navigation_generation(void *window) {
    return ((__bridge NWWindow *)window).navigationGeneration;
}
int nw_apple_window_evaluate(void *window, const char *script) {
    NW_OPERATION([((__bridge NWWindow *)window).webView
        evaluateJavaScript:[NSString stringWithUTF8String:script] completionHandler:nil])
}
int nw_apple_window_evaluate_boolean(void *window, const char *script, uint64_t request) {
    NW_OPERATION(NWWindow *owner = (__bridge NWWindow *)window;
        [owner.webView evaluateJavaScript:[NSString stringWithUTF8String:script]
            completionHandler:^(id result, NSError *error) {
                /* WebKit copies this block. Its strong owner reference remains
                   alive until completion, even when .NET has closed the view.
                   release_window quiesces emit before freeing the GCHandle. */
                int value = !error && [result isKindOfClass:NSNumber.class] && [(NSNumber *)result boolValue];
                [owner emit:NW_BOOLEAN_RESULT value:NULL source:NULL
                    mainFrame:value task:(void *)(uintptr_t)request];
            }])
}
int nw_apple_window_release(void *window) {
    NWWindow *owner = (__bridge_transfer NWWindow *)window;
    return release_window(owner);
}
void nw_apple_object_retain(void *object) { CFRetain(object); }
void nw_apple_object_release(void *object) { CFRelease(object); }
const char *nw_apple_task_method(void *task) {
    return ((__bridge id<WKURLSchemeTask>)task).request.HTTPMethod.UTF8String;
}
char *nw_apple_task_headers(void *task) {
    NSDictionary *headers = ((__bridge id<WKURLSchemeTask>)task).request.allHTTPHeaderFields;
    NSMutableString *value = [NSMutableString new];
    for (NSString *name in headers) [value appendFormat:@"%@\t%@\n", name, headers[name]];
    return strdup(value.UTF8String);
}
void nw_apple_string_free(char *value) { free(value); }
const uint8_t *nw_apple_task_body(void *task, size_t *length, int *has_stream) {
    NSURLRequest *request = ((__bridge id<WKURLSchemeTask>)task).request;
    *length = request.HTTPBody.length;
    *has_stream = request.HTTPBodyStream ? 1 : 0;
    return request.HTTPBody.bytes;
}
void *nw_apple_task_body_stream(void *task) {
    NSURLRequest *request = ((__bridge id<WKURLSchemeTask>)task).request;
    NSInputStream *stream = request.HTTPBodyStream;
    if (!stream && request.HTTPBody) stream = [NSInputStream inputStreamWithData:request.HTTPBody];
    return (__bridge_retained void *)stream;
}
intptr_t nw_apple_body_read(void *body, uint8_t *buffer, size_t count) {
    @autoreleasepool {
        @try {
            NSInputStream *stream = (__bridge NSInputStream *)body;
            if (stream.streamStatus == NSStreamStatusNotOpen) [stream open];
            return [stream read:buffer maxLength:count];
        } @catch (NSException *exception) { return -1; }
    }
}
void nw_apple_body_close(void *body) {
    @autoreleasepool {
        NSInputStream *stream = (__bridge_transfer NSInputStream *)body;
        @try { [stream close]; } @catch (NSException *exception) { }
    }
}
int nw_apple_task_response(void *task, int status, const char *content_type, const char *headers) {
    NW_OPERATION(
        id<WKURLSchemeTask> schemeTask = (__bridge id<WKURLSchemeTask>)task;
        NSMutableDictionary *fields = [NSMutableDictionary new];
        fields[@"Content-Type"] = [NSString stringWithUTF8String:content_type];
        for (NSString *line in [[NSString stringWithUTF8String:headers] componentsSeparatedByString:@"\n"]) {
            NSRange split = [line rangeOfString:@"\t"];
            if (split.location != NSNotFound) fields[[line substringToIndex:split.location]] =
                [line substringFromIndex:split.location + 1];
        }
        NSHTTPURLResponse *response = [[NSHTTPURLResponse alloc] initWithURL:schemeTask.request.URL
            statusCode:status HTTPVersion:@"HTTP/1.1" headerFields:fields];
        [schemeTask didReceiveResponse:response]
    )
}
int nw_apple_task_data(void *task, const uint8_t *bytes, size_t length) {
    NW_OPERATION(id<WKURLSchemeTask> schemeTask = (__bridge id<WKURLSchemeTask>)task;
        [schemeTask didReceiveData:[NSData dataWithBytes:bytes length:length]])
}
int nw_apple_task_finish(void *task) {
    NW_OPERATION(id<WKURLSchemeTask> schemeTask = (__bridge id<WKURLSchemeTask>)task;
        [schemeTask didFinish])
}
int nw_apple_task_fail(void *task) {
    NW_OPERATION(id<WKURLSchemeTask> schemeTask = (__bridge id<WKURLSchemeTask>)task;
        [schemeTask didFailWithError:
        [NSError errorWithDomain:NSURLErrorDomain code:NSURLErrorCancelled userInfo:nil]])
}

int nw_apple_window_snapshot_get(void *handle, nw_apple_window_snapshot *snapshot) {
    NW_OPERATION(NWWindow *owner = (__bridge NWWindow *)handle;
        NSWindow *window = owner.window;
        NSRect frame = window.frame, content = window.contentView.bounds;
        NSRect backing = [(window.screen ?: NSScreen.mainScreen) convertRectToBacking:frame];
        *snapshot = (nw_apple_window_snapshot){backing.origin.x, backing.origin.y,
            frame.size.width, frame.size.height, content.size.width, content.size.height, window.backingScaleFactor,
            (window.styleMask & NSWindowStyleMaskFullScreen) ? 3 : window.miniaturized ? 1 : window.zoomed ? 2 : 0,
            window.visible, window.keyWindow && NSApp.active, (window.styleMask & NSWindowStyleMaskTitled) != 0,
            (window.styleMask & NSWindowStyleMaskResizable) != 0, window.level > NSNormalWindowLevel,
            ((NWNativeWindow *)window).inputEnabled, ((NWNativeWindow *)window).allowsFocus})
}
int nw_apple_window_position(void *handle, int x, int y) {
    NW_OPERATION(NSWindow *window = ((__bridge NWWindow *)handle).window;
        NSScreen *target = window.screen ?: NSScreen.mainScreen;
        for (NSScreen *screen in NSScreen.screens) {
            NSRect physical = [screen convertRectToBacking:screen.frame];
            if (NSPointInRect(NSMakePoint(x, y), physical)) { target = screen; break; }
        }
        NSRect logical = [target convertRectFromBacking:NSMakeRect(x, y, 0, 0)];
        [window setFrameOrigin:logical.origin])
}
int nw_apple_window_client_size(void *handle, double width, double height) {
    NW_OPERATION([((__bridge NWWindow *)handle).window setContentSize:NSMakeSize(width, height)])
}
int nw_apple_window_constraints(void *handle, double min_width, double min_height, double max_width, double max_height) {
    NW_OPERATION(NSWindow *window = ((__bridge NWWindow *)handle).window;
        window.contentMinSize = NSMakeSize(min_width, min_height);
        window.contentMaxSize = NSMakeSize(max_width > 0 ? max_width : CGFLOAT_MAX, max_height > 0 ? max_height : CGFLOAT_MAX))
}
int nw_apple_window_state(void *handle, int state) {
    NW_OPERATION(NSWindow *window = ((__bridge NWWindow *)handle).window;
        BOOL fullscreen = (window.styleMask & NSWindowStyleMaskFullScreen) != 0;
        if (state == 3 && !fullscreen && (!((NWNativeWindow *)window).allowsFocus || !((NWNativeWindow *)window).inputEnabled)) return 0;
        if ((state == 3) != fullscreen) { [window toggleFullScreen:nil]; return 1; }
        if (state == 3) return 1;
        if (state == 1) { if (!window.miniaturized) [window miniaturize:nil]; return 1; }
        if (window.miniaturized) [window deminiaturize:nil];
        if ((state == 2) != window.zoomed) [window zoom:nil])
}
int nw_apple_window_visible(void *handle, int visible) {
    NW_OPERATION(NSWindow *window = ((__bridge NWWindow *)handle).window;
        if (visible) [window orderFront:nil]; else [window orderOut:nil])
}
int nw_apple_window_decorated(void *handle, int decorated) {
    NW_OPERATION(NSWindow *window = ((__bridge NWWindow *)handle).window;
        NSRect content = [window contentRectForFrameRect:window.frame];
        NSWindowStyleMask mask = NSWindowStyleMaskTitled | NSWindowStyleMaskClosable | NSWindowStyleMaskMiniaturizable;
        window.styleMask = decorated ? window.styleMask | mask : window.styleMask & ~mask;
        [window setFrame:[window frameRectForContentRect:content] display:YES])
}
int nw_apple_window_resizable(void *handle, int resizable) {
    NW_OPERATION(NSWindow *window = ((__bridge NWWindow *)handle).window;
        window.styleMask = resizable ? window.styleMask | NSWindowStyleMaskResizable : window.styleMask & ~NSWindowStyleMaskResizable)
}
int nw_apple_window_topmost(void *handle, int topmost) {
    NW_OPERATION(((__bridge NWWindow *)handle).window.level = topmost ? NSFloatingWindowLevel : NSNormalWindowLevel)
}
int nw_apple_window_enabled(void *handle, int enabled) {
    NW_OPERATION(NWNativeWindow *window = (NWNativeWindow *)((__bridge NWWindow *)handle).window;
        window.inputEnabled = enabled != 0;
        window.ignoresMouseEvents = enabled == 0 || !((__bridge NWWindow *)handle).hitTestVisible;
        if (!enabled) [window resignKeyWindow])
}
int nw_apple_window_center(void *handle) { NW_OPERATION([((__bridge NWWindow *)handle).window center]) }
int nw_apple_window_effect(void *handle, int effect) {
    NW_OPERATION(NWWindow *owner = (__bridge NWWindow *)handle;
        [owner.effect removeFromSuperview]; owner.effect = nil;
        owner.window.opaque = effect == 0;
        owner.window.backgroundColor = effect == 0 ? NSColor.windowBackgroundColor : NSColor.clearColor;
        owner.webView.underPageBackgroundColor = effect == 0 ? NSColor.windowBackgroundColor : NSColor.clearColor;
        if (effect) {
            NSVisualEffectView *view = [[NSVisualEffectView alloc] initWithFrame:owner.window.contentView.bounds];
            view.autoresizingMask = NSViewWidthSizable | NSViewHeightSizable;
            view.material = NSVisualEffectMaterialUnderWindowBackground;
            view.blendingMode = NSVisualEffectBlendingModeBehindWindow;
            view.state = NSVisualEffectStateActive;
            [owner.window.contentView addSubview:view positioned:NSWindowBelow relativeTo:nil]; owner.effect = view;
        })
}
int nw_apple_webview_snapshot_get(void *handle, nw_apple_webview_snapshot *snapshot) {
    NW_OPERATION(WKWebView *view = ((__bridge NWWindow *)handle).webView;
        *snapshot = (nw_apple_webview_snapshot){view.pageZoom, view.loading, view.canGoBack, view.canGoForward})
}
int nw_apple_webview_history(void *handle, int operation) {
    NW_OPERATION(NWWindow *owner = (__bridge NWWindow *)handle;
        WKWebView *view = owner.webView;
        if (operation < 0 || operation > 3) return 0;
        if ((operation == 2 && !view.canGoBack) || (operation == 3 && !view.canGoForward)) return 1;
        owner.navigationGeneration++;
        owner.activeNavigation = nil;
        if (operation == 0) owner.activeNavigation = [view reload];
        else if (operation == 1) [view stopLoading];
        else if (operation == 2) owner.activeNavigation = [view goBack];
        else owner.activeNavigation = [view goForward];)
}
int nw_apple_webview_zoom(void *handle, double factor) {
    NW_OPERATION(((__bridge NWWindow *)handle).webView.pageZoom = factor)
}
int nw_apple_webview_clear_data(void *handle, int kinds, uint64_t operation) {
    NW_OPERATION(NWWindow *owner = (__bridge NWWindow *)handle;
        NSMutableSet<NSString *> *types = [NSMutableSet new];
        if (kinds & 1) [types addObject:WKWebsiteDataTypeCookies];
        if (kinds & 2) { [types addObject:WKWebsiteDataTypeDiskCache]; [types addObject:WKWebsiteDataTypeMemoryCache]; }
        if (kinds & 4) [types addObject:WKWebsiteDataTypeLocalStorage];
        if (kinds & 8) [types addObject:WKWebsiteDataTypeIndexedDBDatabases];
        [owner.webView.configuration.websiteDataStore removeDataOfTypes:types modifiedSince:NSDate.distantPast
            completionHandler:^{ [owner emit:NW_DATA_CLEARED value:NULL source:NULL mainFrame:1 task:(void *)(uintptr_t)operation]; }])
}
int nw_apple_application_visible(int visible) {
    NW_OPERATION(if (visible) [NSApp unhide:nil]; else [NSApp hide:nil])
}
int nw_apple_monitor_count(void) { return (int)NSScreen.screens.count; }
uint32_t nw_apple_window_monitor(void *handle) {
    @try { return [((__bridge NWWindow *)handle).window.screen.deviceDescription[@"NSScreenNumber"] unsignedIntValue]; }
    @catch (NSException *exception) { (void)exception; return 0; }
}
int nw_apple_monitor_get(int index, nw_apple_monitor *monitor) {
    NW_OPERATION(NSArray<NSScreen *> *screens = NSScreen.screens;
        if (index < 0 || index >= (int)screens.count) return 0;
        NSScreen *screen = screens[(NSUInteger)index];
        NSRect frame = [screen convertRectToBacking:screen.frame], work = [screen convertRectToBacking:screen.visibleFrame];
        *monitor = (nw_apple_monitor){[screen.deviceDescription[@"NSScreenNumber"] unsignedIntValue], index == 0,
            frame.origin.x, frame.origin.y, frame.size.width, frame.size.height,
            work.origin.x, work.origin.y, work.size.width, work.size.height, screen.backingScaleFactor})
}
int nw_apple_context_proxy(void *context, const char *host, const char *port, int kind) {
    if (@available(macOS 14.0, *)) {
        @try {
            if (!context || !host || !port || kind < 1 || kind > 3) return 0;
            WKWebsiteDataStore *store = (__bridge WKWebsiteDataStore *)context;
            nw_endpoint_t endpoint = nw_endpoint_create_host(host, port);
            if (!endpoint) return 0;
            nw_protocol_options_t tls = kind == 2 ? nw_tls_create_options() : nil;
            if (kind == 2 && !tls) return 0;
            nw_proxy_config_t proxy = kind == 3 ? nw_proxy_config_create_socksv5(endpoint) :
                nw_proxy_config_create_http_connect(endpoint, tls);
            if (!proxy) return 0;
            store.proxyConfigurations = @[proxy];
            return store.proxyConfigurations.count == 1;
        } @catch (NSException *exception) { (void)exception; }
    }
    return 0;
}
void *nw_apple_context_create(int ephemeral, const char *identifier) {
    @try {
        WKWebsiteDataStore *store = nil;
        if (ephemeral) store = WKWebsiteDataStore.nonPersistentDataStore;
        else if (@available(macOS 14.0, *)) store = [WKWebsiteDataStore dataStoreForIdentifier:[[NSUUID alloc] initWithUUIDString:[NSString stringWithUTF8String:identifier]]];
        return store ? (__bridge_retained void *)store : NULL;
    } @catch (NSException *exception) { (void)exception; return NULL; }
}
char *nw_apple_bundle_identifier(void) {
    return NSBundle.mainBundle.bundleIdentifier ? strdup(NSBundle.mainBundle.bundleIdentifier.UTF8String) : NULL;
}
void *nw_apple_child_create(void *parent, double x, double y, double width, double height,
                           const char *script, void *context, nw_window_callback callback, void *callback_context) {
    NWWindow *owner = [NWWindow new];
    @try {
        owner.window = ((__bridge NWWindow *)parent).window;
        owner.ownsWindow = NO; owner.callback = callback; owner.context = callback_context;
        WKWebViewConfiguration *configuration = [WKWebViewConfiguration new];
        configuration.websiteDataStore = context ? (__bridge WKWebsiteDataStore *)context : WKWebsiteDataStore.nonPersistentDataStore;
        [configuration setURLSchemeHandler:owner forURLScheme:@NW_SCHEME];
        [configuration.userContentController addScriptMessageHandler:owner name:@NW_SCHEME];
        owner.binary = [[NWBinarySink alloc] initWithOwner:owner];
        [configuration.userContentController addScriptMessageHandlerWithReply:owner.binary contentWorld:WKContentWorld.pageWorld name:@NW_SCHEME "_binary"];
        [configuration.userContentController addUserScript:[[WKUserScript alloc] initWithSource:[NSString stringWithUTF8String:script]
            injectionTime:WKUserScriptInjectionTimeAtDocumentStart forMainFrameOnly:YES]];
        owner.webView = [[NWWebView alloc] initWithFrame:NSMakeRect(x, owner.window.contentView.bounds.size.height - y - height, width, height)
            configuration:configuration];
        owner.webView.navigationDelegate = owner; owner.webView.autoresizingMask = NSViewMinYMargin;
        [owner.window.contentView addSubview:owner.webView];
        return (__bridge_retained void *)owner;
    } @catch (NSException *exception) { (void)exception; release_window(owner); return NULL; }
}
int nw_apple_child_bounds(void *child, double x, double y, double width, double height) {
    NW_OPERATION(NWWindow *owner = (__bridge NWWindow *)child;
        owner.webView.frame = NSMakeRect(x, owner.window.contentView.bounds.size.height - y - height, width, height))
}
int nw_apple_child_visible(void *child, int visible) {
    NW_OPERATION(((__bridge NWWindow *)child).webView.hidden = visible == 0)
}
int nw_apple_child_reparent(void *child, void *parent, double x, double y, double width, double height) {
    NWWindow *owner = (__bridge NWWindow *)child;
    NSView *previous = owner.webView.superview;
    NSRect previousFrame = owner.webView.frame;
    @try {
        ((NWWebView *)owner.webView).dropPaths = nil;
        NSWindow *target = ((__bridge NWWindow *)parent).window;
        [owner.webView removeFromSuperview];
        owner.webView.frame = NSMakeRect(x, target.contentView.bounds.size.height - y - height, width, height);
        [target.contentView addSubview:owner.webView];
        owner.window = target;
        return 1;
    } @catch (NSException *exception) {
        (void)exception;
        @try { [owner.webView removeFromSuperview]; owner.webView.frame = previousFrame; [previous addSubview:owner.webView]; }
        @catch (NSException *rollback) { (void)rollback; return -1; }
        return 0;
    }
}
int nw_apple_window_cursor(void *handle, int icon) {
    NW_OPERATION(NWWindow *owner = (__bridge NWWindow *)handle; NSCursor *cursor = nil;
        switch (icon) {
            case 0: cursor = NSCursor.arrowCursor; break; case 1: cursor = NSCursor.pointingHandCursor; break;
            case 2: cursor = NSCursor.IBeamCursor; break; case 3: cursor = NSCursor.crosshairCursor; break;
            case 7: cursor = NSCursor.operationNotAllowedCursor; break;
            case 8: cursor = NSCursor.resizeLeftRightCursor; break; case 9: cursor = NSCursor.resizeUpDownCursor; break;
            case 12: cursor = NSCursor.openHandCursor; break; case 13: cursor = NSCursor.closedHandCursor; break;
            default: return 0;
        }
        ((NWWebView *)owner.webView).forcedCursor = cursor;
        [owner.window invalidateCursorRectsForView:owner.webView]; [cursor set])
}
int nw_apple_window_cursor_visible(void *handle, int visible) {
    NW_OPERATION(NWWindow *owner = (__bridge NWWindow *)handle; owner.cursorHidden = visible == 0; [owner updateCursorState])
}
int nw_apple_window_cursor_position(void *handle, int x, int y) {
    NW_OPERATION(NWWindow *owner = (__bridge NWWindow *)handle;
        NSPoint point = [owner.webView convertPointFromBacking:NSMakePoint(x, y)];
        if (!owner.webView.flipped) point.y = owner.webView.bounds.size.height - point.y;
        point = [owner.window convertPointToScreen:[owner.webView convertPoint:point toView:nil]];
        point.y = NSScreen.screens.firstObject.frame.size.height - point.y;
        if (CGWarpMouseCursorPosition(NSPointToCGPoint(point)) != kCGErrorSuccess) return 0)
}
int nw_apple_window_cursor_lock(void *handle, int locked) {
    NW_OPERATION(NWWindow *owner = (__bridge NWWindow *)handle;
        if (locked && !owner.window.keyWindow) return 0;
        if (CGAssociateMouseAndMouseCursorPosition(!locked) != kCGErrorSuccess) return 0;
        owner.cursorLocked = locked != 0; owner.cursorLockApplied = locked != 0)
}
int nw_apple_window_hit_test(void *handle, int visible) {
    NW_OPERATION(NWWindow *owner = (__bridge NWWindow *)handle;
        owner.hitTestVisible = visible != 0;
        owner.window.ignoresMouseEvents = !owner.hitTestVisible || !((NWNativeWindow *)owner.window).inputEnabled)
}
int nw_apple_window_move_drag(void *handle) {
    NW_OPERATION(NSWindow *window = ((__bridge NWWindow *)handle).window; NSEvent *event = NSApp.currentEvent;
        if (event.window != window || event.type != NSEventTypeLeftMouseDown) return 0;
        [window performWindowDragWithEvent:event])
}
int nw_apple_window_attention(void *handle, int critical, int requested) {
    NW_OPERATION(NWWindow *owner = (__bridge NWWindow *)handle;
        if (owner.attention) [NSApp cancelUserAttentionRequest:owner.attention]; owner.attention = 0;
        if (requested) owner.attention = [NSApp requestUserAttention:critical ? NSCriticalRequest : NSInformationalRequest])
}
int nw_apple_window_badge(void *handle, const char *text) {
    NW_OPERATION(NSDockTile *tile = ((__bridge NWWindow *)handle).window.dockTile;
        tile.badgeLabel = text ? [NSString stringWithUTF8String:text] : nil; [tile display])
}
int nw_apple_window_workspaces(void *handle, int all) {
    NW_OPERATION(NSWindow *window = ((__bridge NWWindow *)handle).window;
        window.collectionBehavior = all ? window.collectionBehavior | NSWindowCollectionBehaviorCanJoinAllSpaces :
            window.collectionBehavior & ~NSWindowCollectionBehaviorCanJoinAllSpaces)
}
int nw_apple_window_titlebar(void *handle, int style) {
    NW_OPERATION(NSWindow *window = ((__bridge NWWindow *)handle).window;
        window.titleVisibility = style == 0 ? NSWindowTitleVisible : NSWindowTitleHidden;
        window.titlebarAppearsTransparent = style != 0;
        window.styleMask = style == 2 ? window.styleMask | NSWindowStyleMaskFullSizeContentView : window.styleMask & ~NSWindowStyleMaskFullSizeContentView)
}
int nw_apple_window_owner(void *handle, void *parent) {
    NSWindow *window = ((__bridge NWWindow *)handle).window;
    NSWindow *previous = window.parentWindow;
    @try {
        if (window.parentWindow) [window.parentWindow removeChildWindow:window];
        if (parent) [((__bridge NWWindow *)parent).window addChildWindow:window ordered:NSWindowAbove];
        return 1;
    } @catch (NSException *exception) {
        (void)exception;
        @try {
            if (window.parentWindow) [window.parentWindow removeChildWindow:window];
            if (previous) [previous addChildWindow:window ordered:NSWindowAbove];
        } @catch (NSException *rollback) { (void)rollback; return -1; }
        return 0;
    }
}
int nw_apple_webview_user_agent(void *handle, const char *agent) {
    NW_OPERATION(((__bridge NWWindow *)handle).webView.customUserAgent = agent ? [NSString stringWithUTF8String:agent] : nil)
}
int nw_apple_webview_background(void *handle, uint8_t red, uint8_t green, uint8_t blue, uint8_t alpha) {
    NW_OPERATION(NWWindow *owner = (__bridge NWWindow *)handle;
        owner.webView.underPageBackgroundColor = [NSColor colorWithSRGBRed:red / 255.0 green:green / 255.0 blue:blue / 255.0 alpha:alpha / 255.0];
        if (alpha != 255) { owner.window.opaque = NO; owner.window.backgroundColor = NSColor.clearColor; })
}
@interface NWPrintObserver : NSObject
@property(nonatomic, strong) NSPrintOperation *operation;
@property(nonatomic, assign) void *root;
- (void)operation:(NSPrintOperation *)operation finished:(BOOL)success context:(void *)context;
@end
@implementation NWPrintObserver
- (void)operation:(NSPrintOperation *)operation finished:(BOOL)success context:(void *)context {
    (void)operation; (void)success; (void)context;
    __attribute__((objc_precise_lifetime)) NWPrintObserver *owner = self;
    owner.operation = nil; void *root = owner.root; owner.root = NULL; if (root) (void)CFBridgingRelease(root);
}
@end
int nw_apple_webview_print(void *handle) {
    NWPrintObserver *observer = [NWPrintObserver new];
    @try {
        NWWindow *owner = (__bridge NWWindow *)handle;
        NSPrintOperation *operation = [owner.webView printOperationWithPrintInfo:NSPrintInfo.sharedPrintInfo];
        if (!operation) return 0;
        operation.showsPrintPanel = YES; operation.showsProgressPanel = YES;
        operation.canSpawnSeparateThread = NO;
        operation.view.frame = owner.webView.bounds;
        observer.operation = operation;
        observer.root = (__bridge_retained void *)observer;
        [operation runOperationModalForWindow:owner.window delegate:observer
            didRunSelector:@selector(operation:finished:context:) contextInfo:NULL];
        return 1;
    } @catch (NSException *exception) {
        (void)exception;
        observer.operation = nil;
        void *root = observer.root; observer.root = NULL;
        if (root) (void)CFBridgingRelease(root);
        return 0;
    }
}
