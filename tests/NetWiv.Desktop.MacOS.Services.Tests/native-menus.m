// Functional assertions on exact owned AppKit objects; no foreground acceptance.
#import "../../native/netwiv-apple/netwiv_apple.m"
#import "../../native/netwiv-apple/netwiv_apple_services.m"
#include <assert.h>

@interface NWMenuTestApplication : NSApplication
@property(nonatomic, strong) NSWindow *testKey;
@property(nonatomic, assign) NSUInteger arrangeCount;
@property(nonatomic, assign) BOOL rejectMainMenu;
@property(nonatomic, strong) NSEvent *testEvent;
@end
@implementation NWMenuTestApplication
- (NSWindow *)keyWindow { return self.testKey; }
- (NSEvent *)currentEvent { return self.testEvent ?: super.currentEvent; }
- (void)arrangeInFront:(id)sender { (void)sender; self.arrangeCount++; }
- (void)setMainMenu:(NSMenu *)menu {
    if (self.rejectMainMenu) @throw [NSException exceptionWithName:NSInternalInconsistencyException reason:@"Synthetic menu failure" userInfo:nil];
    [super setMainMenu:menu];
}
@end
@interface NWMenuTestWindow : NWNativeWindow
@property(nonatomic, assign) NSUInteger toggles;
@property(nonatomic, assign) BOOL testFullscreen;
@end
@implementation NWMenuTestWindow
- (void)toggleFullScreen:(id)sender { (void)sender; self.toggles++; self.testFullscreen = !self.testFullscreen; }
- (NSWindowStyleMask)styleMask {
    NSWindowStyleMask mask = [super styleMask] & ~NSWindowStyleMaskFullScreen;
    return self.testFullscreen ? mask | NSWindowStyleMaskFullScreen : mask;
}
@end
typedef struct {
    __unsafe_unretained NWServices *sink;
    __weak NSImage *retiredIcon;
    void *retireItem;
    NSUInteger prepared, closed;
    BOOL requireReleasedIcon;
} NWMenuTestState;
static void action(void *context, int64_t identifier, int detail) {
    (void)identifier; (void)detail;
    NWMenuTestState *state = context;
    if (state->retireItem) { nw_apple_menu_item_release(state->retireItem); state->retireItem = NULL; }
}
static int about(void *context, void *item, int64_t identifier, uint64_t operation, int phase) {
    (void)item; (void)identifier; (void)operation;
    NWMenuTestState *state = context;
    if (phase == 1) state->prepared++;
    else {
        assert(state->sink.aboutPanels.count == 0);
        if (state->requireReleasedIcon) assert(state->retiredIcon == nil);
        state->closed++;
    }
    return 1;
}
static void window_event(void *context, int event, const char *value, const char *source, int mainFrame, void *task) {
    (void)context; (void)event; (void)value; (void)source; (void)mainFrame; (void)task;
}
static void *item(void *sink, int role) { return nw_apple_menu_item_create(sink, 1, "Synthetic", 1, 0, 0, "", 0, role); }
static void services_menu_test(void *sink, NWMenuTestApplication *app, BOOL foreignOnly) {
    NSMenu *foreign = foreignOnly ? [[NSMenu alloc] initWithTitle:@"Foreign original"] : nil;
    if (foreign) app.servicesMenu = foreign;
    NSMenu *originalMain = app.mainMenu;
    void *root = nw_apple_menu_create("Synthetic root");
    void *application = nw_apple_menu_create("Synthetic application");
    void *applicationItem = item(sink, 0);
    assert(nw_apple_menu_append(root, applicationItem, application));
    void *service = item(sink, 17);
    assert(nw_apple_menu_append(application, service, NULL));
    NSMenuItem *serviceItem = ((__bridge NWMenuItem *)service).item;
    NSMenu *placeholder = serviceItem.submenu;
    NSUInteger foundCount = 0;
    assert(nw_menu_services((__bridge NSMenu *)root, &foundCount) == serviceItem && foundCount == 1);
    void *first = nw_apple_menu_attach(sink, NULL, root);
    void *replacement = nw_apple_menu_attach(sink, NULL, root);
    if (foreignOnly) {
        assert(!nw_apple_menu_activate(first) && app.mainMenu == originalMain && app.servicesMenu == foreign);
        assert(!nwProcessServicesMenu && !nwBorrowedServicesItem && serviceItem.submenu == placeholder);
        assert(nw_apple_menu_detach(first) && nw_apple_menu_detach(replacement));
        nw_apple_menu_item_release(service); nw_apple_menu_item_release(applicationItem);
        nw_apple_menu_release(root); nw_apple_menu_release(application);
        puts("PASS: foreign AppKit Services registration rejected before main-menu or graph mutation");
        return;
    }
    assert(nw_apple_menu_activate(first));
    NSMenu *stable = nwProcessServicesMenu;
    assert(stable && stable.autoenablesItems && app.servicesMenu == stable && serviceItem.submenu == stable);
    assert(nw_apple_menu_activate(replacement));
    assert(nw_apple_menu_detach(first));
    assert(app.mainMenu == (__bridge NSMenu *)root && app.servicesMenu == stable && serviceItem.submenu == stable);
    void *otherRoot = nw_apple_menu_create("Other root");
    void *otherService = item(sink, 17);
    assert(nw_apple_menu_append(otherRoot, otherService, NULL));
    NSMenuItem *otherItem = ((__bridge NWMenuItem *)otherService).item;
    NSMenu *otherPlaceholder = otherItem.submenu;
    void *other = nw_apple_menu_attach(sink, NULL, otherRoot);
    assert(nw_apple_menu_activate(other));
    assert(serviceItem.submenu == placeholder && otherItem.submenu == stable && app.servicesMenu == stable);
    app.rejectMainMenu = YES;
    assert(!nw_apple_menu_activate(replacement));
    app.rejectMainMenu = NO;
    assert(app.mainMenu == (__bridge NSMenu *)otherRoot && otherItem.submenu == stable && serviceItem.submenu == placeholder);
    assert(nw_apple_menu_detach(replacement));
    assert(otherItem.submenu == stable);
    assert(nw_apple_menu_detach(other));
    assert(otherItem.submenu == otherPlaceholder && !stable.supermenu && !nwBorrowedServicesItem && !nwActiveMenuAttachment);
    assert(app.servicesMenu == stable);
    void *second = item(sink, 17);
    assert(nw_apple_menu_append(application, second, NULL));
    void *owner = nw_apple_menu_attach(sink, NULL, root);
    assert(!nw_apple_menu_activate(owner) && !stable.supermenu);
    assert(nw_apple_menu_detach(owner));
    nw_apple_menu_item_release(second); nw_apple_menu_item_release(service); nw_apple_menu_item_release(applicationItem);
    nw_apple_menu_release(root); nw_apple_menu_release(application);
    nw_apple_menu_item_release(otherService); nw_apple_menu_release(otherRoot);
    void *nextSink = nw_apple_services_create(NULL, NULL, NULL, NULL);
    void *nextRoot = nw_apple_menu_create("Recreated owner");
    void *nextItem = item(nextSink, 17);
    assert(nw_apple_menu_append(nextRoot, nextItem, NULL));
    owner = nw_apple_menu_attach(nextSink, NULL, nextRoot);
    assert(nw_apple_menu_activate(owner) && app.servicesMenu == stable);
    assert(nw_apple_menu_detach(owner));
    nw_apple_menu_item_release(nextItem); nw_apple_menu_release(nextRoot); nw_apple_services_release(nextSink);
    assert(app.servicesMenu == stable && !stable.supermenu && !nwBorrowedServicesItem && !nwActiveMenuAttachment);
    puts("PASS: one process-owned Services menu, exact borrowed placement, inactive placeholders, rollback and owner recreation");
}
static void keyboard_action(void *context, int64_t identifier, const nw_apple_status_pointer *event) {
    assert(identifier == 937);
    if (event->kind != 5) return;
    assert(!event->button && !event->state && event->has_rectangle);
    assert(event->x == event->rectangle_x + event->rectangle_width / 2);
    assert(event->y == event->rectangle_y + event->rectangle_height / 2);
    (*(int *)context)++;
}

static void status_keyboard_test(void *sink, NWMenuTestApplication *app) {
    int count = 0;
    void *item = nw_apple_status_create(sink, 937, "Synthetic", "", NULL, 0, 0);
    assert(item && nw_apple_status_pointer_set(item, keyboard_action, &count));
    NWStatus *status = (__bridge NWStatus *)item;
    app.testEvent = [NSEvent keyEventWithType:NSEventTypeKeyDown location:NSZeroPoint
        modifierFlags:0 timestamp:0 windowNumber:0 context:nil characters:@" "
        charactersIgnoringModifiers:@" " isARepeat:NO keyCode:49];
    NSStatusBarButton *first = status.item.button;
    [first sendAction:first.action to:first.target];
    assert(count == 1);
    [status restoreAfterRestart];
    NSStatusBarButton *restored = status.item.button;
    assert(restored && restored != first && !first.target);
    [restored sendAction:restored.action to:restored.target];
    assert(count == 2);
    app.testEvent = nil;
    assert(nw_apple_status_release(item));
    assert(!restored.target);
    puts("PASS: AppKit status keyboard actions before and after replacement and disposal");
}

int main(int argc, const char *argv[]) {
    setbuf(stdout, NULL);
    @autoreleasepool {
        NWMenuTestApplication *app = [NWMenuTestApplication sharedApplication];
        [app setActivationPolicy:NSApplicationActivationPolicyRegular]; [app finishLaunching];
        assert(nw_apple_abi_version() == 9);
        NWMenuTestState state = {0};
        void *sink = nw_apple_services_create(action, NULL, NULL, &state);
        state.sink = (__bridge NWServices *)sink;
        assert(nw_apple_services_about_set(sink, about));
        BOOL foreignOnly = argc > 1 && strcmp(argv[1], "--foreign-services") == 0;
        services_menu_test(sink, app, foreignOnly);
        if (foreignOnly) { nw_apple_services_release(sink); return 0; }
        status_keyboard_test(sink, app);
        NWMenuTestWindow *window = [[NWMenuTestWindow alloc] initWithContentRect:NSMakeRect(0,0,240,160)
            styleMask:NSWindowStyleMaskTitled backing:NSBackingStoreBuffered defer:NO];
        window.releasedWhenClosed = NO;
        window.inputEnabled = YES; window.allowsFocus = NO;
        NWWindow *windowOwner = [NWWindow new]; windowOwner.window = window; windowOwner.ownsWindow = YES;
        windowOwner.webView = [[WKWebView alloc] initWithFrame:NSZeroRect]; windowOwner.callback = window_event; window.delegate = windowOwner;
        app.testKey = window;
        void *fullscreen = item(sink, 16);
        [(__bridge NWMenuItem *)fullscreen clicked:nil]; assert(window.toggles == 0);
        window.allowsFocus = YES; window.inputEnabled = NO;
        [(__bridge NWMenuItem *)fullscreen clicked:nil]; assert(window.toggles == 0);
        window.inputEnabled = YES;
        [(__bridge NWMenuItem *)fullscreen clicked:nil]; assert(window.toggles == 1 && window.testFullscreen);
        window.inputEnabled = NO; window.allowsFocus = NO;
        [(__bridge NWMenuItem *)fullscreen clicked:nil]; assert(window.toggles == 2 && !window.testFullscreen);
        nw_apple_menu_item_release(fullscreen);
        void *front = item(sink, 18);
        [(__bridge NWMenuItem *)front clicked:nil]; assert(app.arrangeCount == 1);
        state.retireItem = front;
        [(__bridge NWMenuItem *)front clicked:nil]; assert(app.arrangeCount == 1 && !state.retireItem);
        void *entry;
        NWAboutPanel *panel;
        @autoreleasepool {
        entry = item(sink, 7);
        uint8_t rgba[] = {255,0,0,255};
        assert(nw_apple_menu_item_about(entry, "Synthetic name", "7", "1", "Literal <b>credits</b>", "https://example.invalid/", "Synthetic website", rgba, 1, 1));
        NWMenuItem *source = (__bridge NWMenuItem *)entry;
        assert([source.aboutOptions[NSAboutPanelOptionApplicationName] isEqualToString:@"Synthetic name"]);
        assert([source.aboutOptions[NSAboutPanelOptionVersion] isEqualToString:@"7"]);
        assert([source.aboutOptions[NSAboutPanelOptionApplicationVersion] isEqualToString:@"1"]);
        NSAttributedString *credits = source.aboutOptions[NSAboutPanelOptionCredits];
        assert([credits.string isEqualToString:@"Literal <b>credits</b>\n\nSynthetic website"]);
        assert([[credits attribute:NSLinkAttributeName atIndex:credits.length-1 effectiveRange:NULL] isEqual:[NSURL URLWithString:@"https://example.invalid/"]]);
        state.retiredIcon = source.aboutOptions[NSAboutPanelOptionApplicationIcon];
        [source clicked:nil]; assert(state.prepared == 1 && state.sink.aboutPanels.count == 1);
        panel = state.sink.aboutPanels.anyObject;
        assert([panel.window.title isEqualToString:@"About Synthetic name"] && panel.window.contentView);
        nw_apple_menu_item_release(entry); source = nil;
        }
        assert(state.retiredIcon && state.closed == 0);
        state.requireReleasedIcon = YES;
        assert(nw_apple_services_about_cancel(sink, panel.operation));
        assert(panel.closed && !panel.window && !state.retiredIcon && state.closed == 1);
        state.requireReleasedIcon = NO;
        entry = item(sink, 7); [(__bridge NWMenuItem *)entry clicked:nil];
        assert(state.prepared == 2 && state.sink.aboutPanels.count == 1);
        [NSNotificationCenter.defaultCenter postNotificationName:NSWindowWillCloseNotification object:window];
        assert(state.closed == 2 && state.sink.aboutPanels.count == 0);
        [(__bridge NWMenuItem *)entry clicked:nil]; assert(state.prepared == 3);
        nw_apple_services_release(sink); assert(state.closed == 3);
        nw_apple_menu_item_release(entry);
        app.testKey = nil; release_window(windowOwner);
        assert(nw_apple_window_menu_fullscreen((__bridge void *)window) == 0);
        puts("PASS: native role dispatch with fullscreen focus policy");
        puts("PASS: owned About metadata/link/icon, retired-image release, exact parent close, service cleanup and reentrant action retirement");
        puts("UNVERIFIED: physical foreground fullscreen transition and visible user interaction");
    }
    return 0;
}
