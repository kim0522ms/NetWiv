#import "../../native/netwiv-apple/netwiv_apple.m"
#include <assert.h>

int main(void) {
    @autoreleasepool {
        [NSApplication sharedApplication];
        [NSApp setActivationPolicy:NSApplicationActivationPolicyRegular];
        [NSApp finishLaunching];
        assert(nw_apple_abi_version() == 9);
        void *first = nw_apple_window_create("Synthetic focus policy", 320, 240, 0, "void 0", NULL, NULL, NULL);
        void *second = nw_apple_window_create("Synthetic focus target", 320, 240, 0, "void 0", NULL, NULL, NULL);
        assert(first && second);
        NWNativeWindow *window = (NWNativeWindow *)((__bridge NWWindow *)first).window;
        nw_apple_window_snapshot snapshot;
        assert(nw_apple_window_snapshot_get(first, &snapshot) && snapshot.focusable && snapshot.enabled && !snapshot.visible);
        assert(window.canBecomeKeyWindow && window.canBecomeMainWindow);
        id responder = window.firstResponder;
        BOOL key = window.keyWindow;
        assert(nw_apple_window_focusable(first, 0));
        assert(!window.canBecomeKeyWindow && !window.canBecomeMainWindow && window.inputEnabled);
        assert(window.firstResponder == responder && window.keyWindow == key);
        assert(nw_apple_window_snapshot_get(first, &snapshot) && !snapshot.focusable && snapshot.enabled);
        assert(nw_apple_window_focus(first) == 0 && nw_apple_webview_focus(first) == 0);
        assert(nw_apple_window_activate_application(first) == 0 && nw_apple_window_state(first, 3) == 0);
        assert(nw_apple_window_show(first));
        assert(nw_apple_window_snapshot_get(first, &snapshot) && snapshot.visible && !snapshot.focused && !snapshot.focusable && snapshot.enabled);
        responder = window.firstResponder;
        key = window.keyWindow;
        assert(nw_apple_window_focusable(first, 1));
        assert(window.firstResponder == responder && window.keyWindow == key);
        assert(nw_apple_window_enabled(first, 0));
        assert(nw_apple_window_snapshot_get(first, &snapshot) && snapshot.focusable && !snapshot.enabled);
        assert(!window.canBecomeKeyWindow && !window.canBecomeMainWindow);
        assert(nw_apple_window_focus(first) == 0 && nw_apple_webview_focus(first) == 0);
        assert(nw_apple_window_activate_application(first) == 0 && nw_apple_window_state(first, 3) == 0);
        assert(nw_apple_window_enabled(first, 1));
        assert(nw_apple_window_snapshot_get(first, &snapshot) && snapshot.focusable && snapshot.enabled && !snapshot.focused);
        assert(nw_apple_window_focusable(second, 0));
        void *child = nw_apple_child_create(first, 0, 0, 100, 80, "void 0", NULL, NULL, NULL);
        assert(child);
        assert(((__bridge NWWindow *)child).window == window);
        assert(nw_apple_child_reparent(child, second, 0, 0, 100, 80) == 1);
        assert(((__bridge NWWindow *)child).window == ((__bridge NWWindow *)second).window);
        assert(nw_apple_window_snapshot_get(child, &snapshot) && !snapshot.focusable && snapshot.enabled);
        assert(nw_apple_webview_focus(child) == 0);
        assert(nw_apple_child_reparent(child, first, 0, 0, 100, 80) == 1);
        assert(nw_apple_window_snapshot_get(child, &snapshot) && snapshot.focusable && snapshot.enabled);
        assert(nw_apple_child_visible(child, 0));
        assert(nw_apple_webview_focus(child) == 0);
        assert(nw_apple_window_release(child));
        assert(nw_apple_window_release(second));
        assert(nw_apple_window_release(first));
        puts("PASS: native focus policy, enabled independence, nonactivating show and current-parent rejection");
        puts("UNVERIFIED: active-session foreground acquisition and browser keyboard entry");
    }
    return 0;
}
