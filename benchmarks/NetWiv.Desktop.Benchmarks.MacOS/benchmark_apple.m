#import <AppKit/AppKit.h>
#import <WebKit/WebKit.h>
#import <mach/mach.h>
#include <stdint.h>

static __weak NSWindow *attested_main_window;
static BOOL main_attested;

const char *nw_bench_bundle_identifier(void) { return NSBundle.mainBundle.bundleIdentifier.UTF8String; }
const char *nw_bench_webkit_version(void) {
    static NSString *version;
    static dispatch_once_t once;
    dispatch_once(&once, ^{
        NSBundle *bundle = [NSBundle bundleForClass:WKWebView.class];
        NSString *build = [bundle objectForInfoDictionaryKey:@"CFBundleVersion"];
        NSString *release = [bundle objectForInfoDictionaryKey:@"CFBundleShortVersionString"];
        if (build.length && release.length) version = [NSString stringWithFormat:@"WebKit %@ (%@)", release, build];
    });
    return version.UTF8String;
}
uint64_t nw_bench_physical_footprint(void) {
    task_vm_info_data_t info = {0};
    mach_msg_type_number_t count = TASK_VM_INFO_COUNT;
    kern_return_t result = task_info(mach_task_self(), TASK_VM_INFO, (task_info_t)&info, &count);
    return result == KERN_SUCCESS && count >= TASK_VM_INFO_REV1_COUNT ? info.phys_footprint : 0;
}
static BOOL verify_view(NSView *view, NSUUID *identifier, NSUInteger *count) {
    if ([view isKindOfClass:WKWebView.class]) {
        (*count)++;
        return [((WKWebView *)view).configuration.websiteDataStore.identifier isEqual:identifier];
    }
    for (NSView *child in view.subviews) if (!verify_view(child, identifier, count)) return NO;
    return YES;
}
int nw_bench_verify_profile(void *window, const char *uuid) {
    if (!NSThread.isMainThread) return 0;
    @try {
        if (main_attested) return 0;
        NSUUID *identifier = [[NSUUID alloc] initWithUUIDString:[NSString stringWithUTF8String:uuid]];
        if (!identifier) return 0;
        NSUInteger count = 0;
        NSWindow *main = nil;
        if (window) {
            main = (__bridge NSWindow *)window;
            if (!verify_view(main.contentView, identifier, &count)) return 0;
        } else {
            for (NSWindow *item in NSApp.windows) {
                NSUInteger before = count;
                if (!verify_view(item.contentView, identifier, &count)) return 0;
                if (count != before) main = item;
            }
        }
        if (count != 1 || !main) return 0;
        attested_main_window = main;
        main_attested = YES;
        return 1;
    } @catch (NSException *exception) { (void)exception; return 0; }
}
int nw_bench_prepare_foreground(void) {
    if (!NSThread.isMainThread || !main_attested) return 0;
    @try {
        NSWindow *window = attested_main_window;
        if (!window) return 0;
#pragma clang diagnostic push
#pragma clang diagnostic ignored "-Wdeprecated-declarations"
        [NSApp activateIgnoringOtherApps:YES];
#pragma clang diagnostic pop
        [window makeKeyAndOrderFront:nil];
        return 1;
    } @catch (NSException *exception) { (void)exception; return 0; }
}
int nw_bench_check_foreground(void (*completion)(void *, int), void *context) {
    if (!completion) return 0;
    dispatch_async(dispatch_get_main_queue(), ^{
        int accepted = 0;
        @try {
            NSWindow *window = attested_main_window;
            accepted = main_attested && window && NSApp.active && window.visible && window.keyWindow &&
                (window.occlusionState & NSWindowOcclusionStateVisible) ? 1 : 0;
        } @catch (NSException *exception) { (void)exception; }
        completion(context, accepted);
    });
    return 1;
}
int nw_bench_remove_profile(const char *uuid) {
    if (!NSThread.isMainThread) return 0;
    @autoreleasepool { @try {
        [NSApplication sharedApplication];
        [NSApp setActivationPolicy:NSApplicationActivationPolicyProhibited];
        [NSApp finishLaunching];
        NSUUID *identifier = [[NSUUID alloc] initWithUUIDString:[NSString stringWithUTF8String:uuid]];
        if (!identifier) return 0;
        // A cold cleanup process must initialize WebKit's main run loop before
        // its class-level asynchronous removal API. Use an unloaded ephemeral
        // view, never the default store or the named store being removed.
        WKWebViewConfiguration *configuration = [WKWebViewConfiguration new];
        configuration.websiteDataStore = WKWebsiteDataStore.nonPersistentDataStore;
        __attribute__((objc_precise_lifetime)) WKWebView *bootstrap = [[WKWebView alloc]
            initWithFrame:NSZeroRect configuration:configuration];
        (void)bootstrap;
        __block BOOL completed = NO;
        __block BOOL success = NO;
        [WKWebsiteDataStore removeDataStoreForIdentifier:identifier completionHandler:^(NSError *error) {
            success = error == nil;
            completed = YES;
        }];
        NSDate *deadline = [NSDate dateWithTimeIntervalSinceNow:12];
        while (!completed && deadline.timeIntervalSinceNow > 0)
            [NSRunLoop.mainRunLoop runMode:NSDefaultRunLoopMode beforeDate:[NSDate dateWithTimeIntervalSinceNow:0.02]];
        return completed ? (success ? 1 : -2) : -3;
    } @catch (NSException *exception) { (void)exception; return 0; } }
}
