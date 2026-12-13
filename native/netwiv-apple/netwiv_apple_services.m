#import <AppKit/AppKit.h>
#import <Carbon/Carbon.h>
#import <UserNotifications/UserNotifications.h>
#import <UniformTypeIdentifiers/UniformTypeIdentifiers.h>
#import <CoreFoundation/CoreFoundation.h>
#import <AudioToolbox/AudioToolbox.h>
#include <math.h>
#include <stdlib.h>
#include <string.h>
#import "netwiv_apple.h"

#define NW_SERVICE_OPERATION(...) @try { __VA_ARGS__; return 1; } @catch (NSException *exception) { (void)exception; return 0; }
@class NWNotificationDelegate, NWAboutPanel, NWDockProgress;
@interface NWDockProgress : NSView
@property(nonatomic, assign) int state;
@property(nonatomic, assign) double value;
@end

@implementation NWDockProgress
- (void)drawRect:(NSRect)dirtyRect {
    [NSApp.applicationIconImage drawInRect:self.bounds];
    CGFloat width = NSWidth(self.bounds), height = NSHeight(self.bounds);
    NSRect track = NSMakeRect(width * 0.07, height * 0.08, width * 0.86, height * 0.12);
    CGFloat radius = NSHeight(track) * 0.5;
    NSBezierPath *path = [NSBezierPath bezierPathWithRoundedRect:track xRadius:radius yRadius:radius];
    [[NSColor colorWithWhite:0 alpha:0.8] setFill];
    [path fill];
    [NSGraphicsContext saveGraphicsState];
    [path addClip];
    NSColor *color = self.state == 4 ? NSColor.systemRedColor :
        self.state == 3 ? NSColor.systemOrangeColor : NSColor.systemBlueColor;
    [color setFill];
    if (self.state == 2) {
        CGFloat step = NSWidth(track) / 8;
        for (int i = 0; i < 8; ++i)
            NSRectFill(NSMakeRect(NSMinX(track) + step * i, NSMinY(track), step * 0.6, NSHeight(track)));
    } else {
        NSRectFill(NSMakeRect(NSMinX(track), NSMinY(track), NSWidth(track) * self.value, NSHeight(track)));
    }
    [NSGraphicsContext restoreGraphicsState];
    [NSColor.whiteColor setStroke];
    path.lineWidth = MAX(1, width / 80);
    [path stroke];
}
@end
@interface NWServices : NSObject
@property(nonatomic, assign) nw_apple_action_callback action;
@property(nonatomic, assign) nw_apple_completion_callback completion;
@property(nonatomic, assign) nw_apple_files_callback files;
@property(nonatomic, assign) void *context;
@property(nonatomic, strong) NSMutableSet<NSMenu *> *activeStatusMenus;
@property(nonatomic, strong) NWDockProgress *dockProgress;
@property(nonatomic, strong) NSMutableSet<NWAboutPanel *> *aboutPanels;
@property(nonatomic, assign) nw_apple_about_callback about;
@property(nonatomic, assign) uint64_t nextAbout;
@property(nonatomic, copy) NSString *notificationNonce;
@property(nonatomic, assign) BOOL notificationsClosed;
- (void)activate:(int64_t)identifier;
- (void)activate:(int64_t)identifier detail:(int)detail;
- (void)complete:(uint64_t)operation status:(int64_t)status;
@end
static void nw_about_cancel_all(NWServices *sink);

// One process owns UNUserNotificationCenter.delegate. Register live service
// nonces instead of retaining an ever-growing collection of notification IDs.
@interface NWNotificationDelegate : NSObject <UNUserNotificationCenterDelegate>
@property(nonatomic, strong) UNUserNotificationCenter *center;
@property(nonatomic, strong) id<UNUserNotificationCenterDelegate> previous;
@property(nonatomic, strong) NSMapTable<NSString *, NWServices *> *owners;
@end
static NWNotificationDelegate *nwNotificationDelegate;
static NSString *nwNotificationProcessOrigin;
static NSString *const NWNotificationOwnerKey = @NW_SCHEME ".owner";
static NSString *const NWNotificationOriginKey = @NW_SCHEME ".origin";
static NSString *const NWNotificationForegroundKey = @NW_SCHEME ".foreground";
static NSString *nw_notification_origin(void) {
    static dispatch_once_t once;
    dispatch_once(&once, ^{ nwNotificationProcessOrigin = NSUUID.UUID.UUIDString; });
    return nwNotificationProcessOrigin;
}

@implementation NWNotificationDelegate
- (BOOL)owns:(UNNotificationContent *)content {
    id nonce = content.userInfo[NWNotificationOwnerKey];
    id origin = content.userInfo[NWNotificationOriginKey];
    return [nonce isKindOfClass:NSString.class] && [nonce length] &&
        [origin isKindOfClass:NSString.class] && [origin isEqualToString:nw_notification_origin()];
}
- (void)userNotificationCenter:(UNUserNotificationCenter *)center willPresentNotification:(UNNotification *)notification
        withCompletionHandler:(void (^)(UNNotificationPresentationOptions))completionHandler {
    __attribute__((objc_precise_lifetime)) NWNotificationDelegate *owner = self;
    (void)owner;
    if ([self owns:notification.request.content]) {
        id foreground = notification.request.content.userInfo[NWNotificationForegroundKey];
        UNNotificationPresentationOptions options = 0;
        if ([foreground isKindOfClass:NSNumber.class] && [foreground integerValue] == 0) {
            options = UNNotificationPresentationOptionBanner | UNNotificationPresentationOptionList;
            if (notification.request.content.sound) options |= UNNotificationPresentationOptionSound;
        }
        completionHandler(options);
    } else if ([self.previous respondsToSelector:_cmd]) {
        [self.previous userNotificationCenter:center willPresentNotification:notification withCompletionHandler:completionHandler];
    } else if (self.previous) completionHandler(0);
    else {
        // With no original delegate, preserve the content's normal alert,
        // sound and badge options rather than silencing foreign requests.
        UNNotificationContent *content = notification.request.content;
        UNNotificationPresentationOptions options = 0;
        if (content.title.length || content.subtitle.length || content.body.length)
            options |= UNNotificationPresentationOptionBanner | UNNotificationPresentationOptionList;
        if (content.sound) options |= UNNotificationPresentationOptionSound;
        if (content.badge) options |= UNNotificationPresentationOptionBadge;
        completionHandler(options);
    }
}
- (void)userNotificationCenter:(UNUserNotificationCenter *)center didReceiveNotificationResponse:(UNNotificationResponse *)response
        withCompletionHandler:(void (^)(void))completionHandler {
    __attribute__((objc_precise_lifetime)) NWNotificationDelegate *owner = self;
    (void)owner;
    if (![self owns:response.notification.request.content] && [self.previous respondsToSelector:_cmd])
        [self.previous userNotificationCenter:center didReceiveNotificationResponse:response withCompletionHandler:completionHandler];
    else completionHandler();
}
- (void)userNotificationCenter:(UNUserNotificationCenter *)center openSettingsForNotification:(UNNotification *)notification {
    __attribute__((objc_precise_lifetime)) NWNotificationDelegate *owner = self;
    (void)owner;
    if ((!notification || ![self owns:notification.request.content]) && [self.previous respondsToSelector:_cmd])
        [self.previous userNotificationCenter:center openSettingsForNotification:notification];
}
@end

static BOOL nw_notification_attach(NWServices *sink, UNUserNotificationCenter *center) {
    @synchronized (NWNotificationDelegate.class) {
        if (sink.notificationsClosed) return NO;
        if (nwNotificationDelegate && center.delegate != nwNotificationDelegate) return NO;
        if (!nwNotificationDelegate) {
            (void)nw_notification_origin();
            NWNotificationDelegate *owner = [NWNotificationDelegate new];
            owner.center = center; owner.previous = center.delegate;
            owner.owners = [NSMapTable strongToWeakObjectsMapTable];
            center.delegate = owner;
            nwNotificationDelegate = owner;
        }
        if (!sink.notificationNonce) sink.notificationNonce = NSUUID.UUID.UUIDString;
        [nwNotificationDelegate.owners setObject:sink forKey:sink.notificationNonce];
        return YES;
    }
}
static void nw_notification_detach(NWServices *sink) {
    @synchronized (NWNotificationDelegate.class) {
        sink.notificationsClosed = YES;
        if (sink.notificationNonce) [nwNotificationDelegate.owners removeObjectForKey:sink.notificationNonce];
        sink.notificationNonce = nil;
        if (nwNotificationDelegate && nwNotificationDelegate.owners.count == 0) {
            if (nwNotificationDelegate.center.delegate == nwNotificationDelegate)
                nwNotificationDelegate.center.delegate = nwNotificationDelegate.previous;
            nwNotificationDelegate = nil;
        }
    }
}
@implementation NWServices
- (void)activate:(int64_t)identifier { [self activate:identifier detail:0]; }
- (void)activate:(int64_t)identifier detail:(int)detail { if (_action) _action(_context, identifier, detail); }
- (void)complete:(uint64_t)operation status:(int64_t)status {
    if (_completion) _completion(_context, operation, status);
}
@end
void *nw_apple_services_create(nw_apple_action_callback action, nw_apple_completion_callback completion,
                              nw_apple_files_callback files, void *context) {
    NWServices *sink = [NWServices new];
    sink.activeStatusMenus = [NSMutableSet new];
    sink.aboutPanels = [NSMutableSet new];
    sink.action = action; sink.completion = completion; sink.files = files; sink.context = context;
    return (__bridge_retained void *)sink;
}
int nw_apple_services_dock_progress(void *services, int state, double value) {
    if (!services || state < 0 || state > 4 || !isfinite(value) || value < 0 || value > 1) return 0;
    NW_SERVICE_OPERATION(
        NWServices *sink = (__bridge NWServices *)services;
        NSDockTile *tile = NSApp.dockTile;
        if (!tile) return 0;
        if (state == 0) {
            if (sink.dockProgress && tile.contentView == sink.dockProgress) {
                tile.contentView = nil;
                [tile display];
            }
            sink.dockProgress = nil;
            return 1;
        }
        if (tile.contentView && tile.contentView != sink.dockProgress) return 0;
        if (!sink.dockProgress) sink.dockProgress = [[NWDockProgress alloc] initWithFrame:(NSRect){NSZeroPoint, tile.size}];
        sink.dockProgress.state = state;
        sink.dockProgress.value = value;
        tile.contentView = sink.dockProgress;
        [tile display])
}
void nw_apple_services_release(void *services) {
    nw_apple_services_dock_progress(services, 0, 0);
    NWServices *sink = (__bridge_transfer NWServices *)services;
    nw_about_cancel_all(sink);
    nw_notification_detach(sink);
    sink.action = NULL; sink.completion = NULL; sink.files = NULL; sink.about = NULL; sink.context = NULL;
}
void nw_apple_services_wake(void *services) {
    NWServices *sink = (__bridge NWServices *)services;
    dispatch_async(dispatch_get_main_queue(), ^{ [sink complete:0 status:-3]; });
}
int nw_apple_services_cancel_status_menus(void *services) {
    NW_SERVICE_OPERATION(NWServices *sink = (__bridge NWServices *)services;
        // NSMenu runs a nested tracking loop while the managed dispatcher is
        // already draining. Cancel native tracking without recursive UI drain.
        NSArray<NSString *> *modes = @[NSDefaultRunLoopMode, NSEventTrackingRunLoopMode, NSModalPanelRunLoopMode];
        CFRunLoopPerformBlock(CFRunLoopGetMain(), (__bridge CFArrayRef)modes, ^{
            for (NSMenu *menu in sink.activeStatusMenus.copy) {
                @try { [menu cancelTrackingWithoutAnimation]; }
                @catch (NSException *exception) { (void)exception; }
            }
        });
        CFRunLoopWakeUp(CFRunLoopGetMain()))
}

@interface NWServicesSlot : NSObject
@property(nonatomic, strong) NSMenu *placeholder;
@end
@implementation NWServicesSlot
@end
// AppKit can retain its first Services registration for the process lifetime.
// This one system-populated menu never stores a managed owner or callback.
static NSMenu *nwProcessServicesMenu;
static __weak NSMenuItem *nwBorrowedServicesItem;
static void nw_services_unborrow(NSMenuItem *item) {
    if (item.submenu == nwProcessServicesMenu && [item.representedObject isKindOfClass:NWServicesSlot.class])
        item.submenu = ((NWServicesSlot *)item.representedObject).placeholder;
}

@interface NWMenuItem : NSObject
@property(nonatomic, strong) NSMenuItem *item;
@property(nonatomic, strong) NWServices *sink;
@property(nonatomic, assign) int64_t identifier;
@property(nonatomic, assign) int role;
@property(nonatomic, copy) NSDictionary<NSAboutPanelOptionKey, id> *aboutOptions;
- (void)clicked:(id)sender;
@end
static void nw_about_show(NWMenuItem *item, NSWindow *parent);
@implementation NWMenuItem
- (void)clicked:(id)sender {
    (void)sender;
    __attribute__((objc_precise_lifetime)) NWMenuItem *owner = self;
    NWServices *sink = owner.sink;
    NSWindow *window = NSApp.keyWindow;
    [sink activate:owner.identifier];
    // The managed callback can synchronously retire the exact item or service.
    if (owner.sink != sink || !sink.action || owner.item.target != owner) return;
    @try {
    NSString *selector = nil; id target = nil;
    switch (_role) {
        case 1: selector = @"undo:"; break; case 2: selector = @"redo:"; break;
        case 3: selector = @"cut:"; break; case 4: selector = @"copy:"; break;
        case 5: selector = @"paste:"; break; case 6: selector = @"selectAll:"; break;
        case 7: nw_about_show(owner, window); break;
        case 8: selector = @"hide:"; target = NSApp; break;
        case 9: selector = @"hideOtherApplications:"; target = NSApp; break;
        case 10: selector = @"unhideAllApplications:"; target = NSApp; break;
        case 11: selector = @"terminate:"; target = NSApp; break;
        case 12: if (NSApp.keyWindow == window) [window performMiniaturize:nil]; break;
        case 13: if (NSApp.keyWindow == window && !window.zoomed) [window zoom:nil]; break;
        case 14:
            if (NSApp.keyWindow != window) break;
            if (window.styleMask & NSWindowStyleMaskFullScreen) (void)nw_apple_window_menu_fullscreen((__bridge void *)window);
            else { if (window.miniaturized) [window deminiaturize:nil]; if (window.zoomed) [window zoom:nil]; }
            break;
        case 15: if (NSApp.keyWindow == window) [window performClose:nil]; break;
        case 16: if (NSApp.keyWindow == window) (void)nw_apple_window_menu_fullscreen((__bridge void *)window); break;
        case 18: selector = @"arrangeInFront:"; target = NSApp; break;
        default: break;
    }
    if (selector) [NSApp sendAction:NSSelectorFromString(selector) to:target from:self];
    } @catch (NSException *exception) { (void)exception; }
}
@end

@interface NWAboutPanel : NSObject <NSWindowDelegate>
@property(nonatomic, strong) NSPanel *window;
@property(nonatomic, strong) NSImageView *iconView;
@property(nonatomic, strong) NSButton *closeButton;
@property(nonatomic, strong) NWServices *sink;
@property(nonatomic, strong) NWMenuItem *item;
@property(nonatomic, assign) uint64_t operation;
@property(nonatomic, assign) BOOL closed;
@property(nonatomic, strong) id parentObserver;
- (void)close;
- (void)finish;
@end
@implementation NWAboutPanel
- (void)finish {
    __attribute__((objc_precise_lifetime)) NWAboutPanel *owner = self;
    if (owner.closed) return;
    owner.closed = YES;
    owner.window.delegate = nil;
    if (owner.parentObserver) [NSNotificationCenter.defaultCenter removeObserver:owner.parentObserver];
    owner.parentObserver = nil;
    NWServices *sink = owner.sink;
    int64_t identifier = owner.item.identifier;
    @autoreleasepool {
    [owner.window orderOut:nil];
    owner.closeButton.target = nil; owner.closeButton.action = NULL; owner.closeButton = nil;
    owner.iconView.image = nil; owner.iconView = nil;
    owner.window.initialFirstResponder = nil;
    [owner.window makeFirstResponder:nil];
    owner.window.contentView = nil;
    owner.window = nil; owner.item = nil; owner.sink = nil;
    }
    [sink.aboutPanels removeObject:owner];
    if (sink.about) sink.about(sink.context, NULL, identifier, owner.operation, 0);
}
- (void)close {
    __attribute__((objc_precise_lifetime)) NWAboutPanel *owner = self;
    owner.window.delegate = nil;
    [owner.window close];
    [owner finish];
}
- (void)close:(id)sender { (void)sender; [self close]; }
- (void)windowWillClose:(NSNotification *)notification { (void)notification; [self finish]; }
- (void)dealloc { if (_parentObserver) [NSNotificationCenter.defaultCenter removeObserver:_parentObserver]; }
@end
static void nw_about_cancel_all(NWServices *sink) {
    for (NWAboutPanel *panel in sink.aboutPanels.copy) [panel close];
}
int nw_apple_services_about_set(void *services, nw_apple_about_callback callback) {
    NW_SERVICE_OPERATION(((__bridge NWServices *)services).about = callback)
}
int nw_apple_services_about_cancel(void *services, uint64_t operation) {
    NW_SERVICE_OPERATION(NWServices *sink = (__bridge NWServices *)services;
        for (NWAboutPanel *panel in sink.aboutPanels.copy)
            if (!operation || panel.operation == operation) [panel close])
}
static void nw_about_show(NWMenuItem *item, NSWindow *parent) {
    NWServices *sink = item.sink;
    if (!sink.about || sink.nextAbout == UINT64_MAX) return;
    nw_about_cancel_all(sink);
    if (item.sink != sink || item.item.target != item || !sink.about) return;
    uint64_t operation = ++sink.nextAbout;
    if (!sink.about(sink.context, (__bridge void *)item, item.identifier, operation, 1)) return;
    NWAboutPanel *owner = [NWAboutPanel new];
    owner.sink = sink; owner.item = item; owner.operation = operation;
    [sink.aboutPanels addObject:owner];
    @try {
        NSDictionary<NSAboutPanelOptionKey, id> *options = item.aboutOptions ?: @{};
        NSDictionary *bundle = NSBundle.mainBundle.infoDictionary;
        NSString *name = options[NSAboutPanelOptionApplicationName] ?: bundle[@"CFBundleName"] ?: NSProcessInfo.processInfo.processName;
        NSString *version = options[NSAboutPanelOptionVersion] ?: bundle[@"CFBundleVersion"];
        NSString *marketing = options[NSAboutPanelOptionApplicationVersion] ?: bundle[@"CFBundleShortVersionString"];
        NSPanel *panel = [[NSPanel alloc] initWithContentRect:NSMakeRect(0, 0, 480, 460)
            styleMask:NSWindowStyleMaskTitled | NSWindowStyleMaskClosable backing:NSBackingStoreBuffered defer:NO];
        owner.window = panel; panel.delegate = owner; panel.releasedWhenClosed = NO;
        panel.title = [@"About " stringByAppendingString:name];
        NSStackView *stack = [[NSStackView alloc] initWithFrame:NSZeroRect];
        stack.orientation = NSUserInterfaceLayoutOrientationVertical; stack.alignment = NSLayoutAttributeCenterX;
        stack.spacing = 10; stack.translatesAutoresizingMaskIntoConstraints = NO;
        [panel.contentView addSubview:stack];
        [NSLayoutConstraint activateConstraints:@[
            [stack.leadingAnchor constraintEqualToAnchor:panel.contentView.leadingAnchor constant:20],
            [stack.trailingAnchor constraintEqualToAnchor:panel.contentView.trailingAnchor constant:-20],
            [stack.topAnchor constraintEqualToAnchor:panel.contentView.topAnchor constant:20],
            [stack.bottomAnchor constraintEqualToAnchor:panel.contentView.bottomAnchor constant:-20]]];
        NSImageView *icon = [[NSImageView alloc] initWithFrame:NSMakeRect(0, 0, 64, 64)];
        owner.iconView = icon;
        icon.image = options[NSAboutPanelOptionApplicationIcon] ?: NSApp.applicationIconImage;
        icon.imageScaling = NSImageScaleProportionallyUpOrDown;
        [stack addArrangedSubview:icon];
        [icon.widthAnchor constraintEqualToConstant:64].active = YES;
        [icon.heightAnchor constraintEqualToConstant:64].active = YES;
        NSTextField *heading = [NSTextField labelWithString:name]; heading.font = [NSFont boldSystemFontOfSize:18];
        [stack addArrangedSubview:heading];
        NSString *displayVersion = marketing ? (version ? [NSString stringWithFormat:@"%@ (%@)", marketing, version] : marketing) : (version ?: @"");
        [stack addArrangedSubview:[NSTextField labelWithString:displayVersion]];
        NSScrollView *scroll = [[NSScrollView alloc] initWithFrame:NSMakeRect(0, 0, 440, 220)];
        scroll.hasVerticalScroller = YES; scroll.borderType = NSNoBorder;
        NSTextView *credits = [[NSTextView alloc] initWithFrame:scroll.bounds];
        credits.editable = NO; credits.selectable = YES; credits.richText = YES; credits.drawsBackground = NO;
        credits.automaticLinkDetectionEnabled = NO; credits.textContainerInset = NSMakeSize(8, 8);
        credits.verticallyResizable = YES; credits.horizontallyResizable = NO;
        credits.autoresizingMask = NSViewWidthSizable; credits.textContainer.widthTracksTextView = YES;
        NSAttributedString *text = options[NSAboutPanelOptionCredits];
        if (!text) text = [[NSAttributedString alloc] initWithString:bundle[@"NSHumanReadableCopyright"] ?: @""];
        [credits.textStorage setAttributedString:text];
        scroll.documentView = credits; [stack addArrangedSubview:scroll];
        [scroll.widthAnchor constraintEqualToAnchor:stack.widthAnchor].active = YES;
        NSButton *close = [NSButton buttonWithTitle:@"Close" target:owner action:@selector(close:)];
        owner.closeButton = close;
        close.keyEquivalent = @"\r"; [stack addArrangedSubview:close];
        if (parent) {
            __weak NWAboutPanel *weakOwner = owner;
            owner.parentObserver = [NSNotificationCenter.defaultCenter addObserverForName:NSWindowWillCloseNotification object:parent queue:nil
                usingBlock:^(NSNotification *notification) { (void)notification; [weakOwner close]; }];
        }
        [panel center]; [panel orderFront:nil];
    } @catch (NSException *exception) { (void)exception; [owner close]; }
}
void *nw_apple_menu_create(const char *title) {
    @try {
        NSMenu *menu = [[NSMenu alloc] initWithTitle:[NSString stringWithUTF8String:title]];
        menu.autoenablesItems = NO;
        return (__bridge_retained void *)menu;
    } @catch (NSException *exception) { (void)exception; return NULL; }
}
void *nw_apple_menu_item_create(void *services, int64_t identifier, const char *title,
                               int enabled, int checked, int separator, const char *key, uint64_t modifiers, int role) {
    @try {
        if (role < 0 || role > 18) return NULL;
        NWMenuItem *owner = [NWMenuItem new];
        owner.sink = (__bridge NWServices *)services;
        owner.identifier = identifier;
        owner.role = role;
        owner.item = separator ? NSMenuItem.separatorItem : [[NSMenuItem alloc]
            initWithTitle:[NSString stringWithUTF8String:title] action:@selector(clicked:)
            keyEquivalent:[NSString stringWithUTF8String:key]];
        owner.item.target = owner;
        owner.item.enabled = enabled != 0;
        owner.item.state = checked ? NSControlStateValueOn : NSControlStateValueOff;
        owner.item.keyEquivalentModifierMask = (NSEventModifierFlags)modifiers;
        if (role == 17) {
            owner.item.target = nil; owner.item.action = NULL;
            NWServicesSlot *slot = [NWServicesSlot new];
            slot.placeholder = [[NSMenu alloc] initWithTitle:owner.item.title];
            owner.item.representedObject = slot; owner.item.submenu = slot.placeholder;
        }
        return (__bridge_retained void *)owner;
    } @catch (NSException *exception) { (void)exception; return NULL; }
}
int nw_apple_menu_append(void *menu, void *item, void *submenu) {
    NW_SERVICE_OPERATION(NWMenuItem *owner = (__bridge NWMenuItem *)item;
        if (owner.role == 17 && submenu) return 0;
        if (owner.role != 17) owner.item.submenu = (__bridge NSMenu *)submenu;
        [(__bridge NSMenu *)menu addItem:owner.item])
}
void nw_apple_menu_item_release(void *item) {
    NWMenuItem *owner = (__bridge_transfer NWMenuItem *)item;
    owner.item.target = nil;
    owner.sink = nil;
    owner.aboutOptions = nil;
    if (nwBorrowedServicesItem == owner.item) { nw_services_unborrow(owner.item); nwBorrowedServicesItem = nil; }
}
void nw_apple_menu_release(void *menu) { (void)CFBridgingRelease(menu); }

@interface NWMenuAttachment : NSObject
@property(nonatomic, strong) NSMenu *menu;
@property(nonatomic, assign) BOOL application;
@property(nonatomic, weak) NSWindow *window;
@property(nonatomic, strong) id keyObserver;
@property(nonatomic, strong) id closeObserver;
@property(nonatomic, strong) NWServices *sink;
@property(nonatomic, assign) BOOL detached;
@end
static __weak NWMenuAttachment *nwActiveMenuAttachment;
static NSMenuItem *nw_menu_services(NSMenu *menu, NSUInteger *count) {
    NSMenuItem *result = nil;
    for (NSMenuItem *item in menu.itemArray) {
        if ([item.representedObject isKindOfClass:NWServicesSlot.class]) { (*count)++; result = item; }
        else if (item.submenu) {
            NSMenuItem *nested = nw_menu_services(item.submenu, count);
            if (nested) result = nested;
        }
    }
    return result;
}
static int nw_menu_activate(NWMenuAttachment *owner) {
    if (owner.detached) return 0;
    if (!owner.application && !owner.window.keyWindow) return 1;
    NSUInteger count = 0;
    NSMenuItem *services = nw_menu_services(owner.menu, &count);
    if (count > 1) return 0;
    if (services) {
        if (nwProcessServicesMenu) { if (NSApp.servicesMenu != nwProcessServicesMenu) return 0; }
        else {
            // A foreign Services registration is never adopted or overwritten.
            if (NSApp.servicesMenu) return 0;
            NSMenu *system = [[NSMenu alloc] initWithTitle:@"Services"];
            NSApp.servicesMenu = system;
            if (NSApp.servicesMenu != system) return 0;
            nwProcessServicesMenu = system;
        }
    }
    NSMenu *previousMain = NSApp.mainMenu;
    NSMenuItem *previousItem = nwBorrowedServicesItem;
    NSMenu *previousSubmenu = services.submenu;
    NWMenuAttachment *previousOwner = nwActiveMenuAttachment;
    @try {
        if (previousItem != services) nw_services_unborrow(previousItem);
        if (services) services.submenu = nwProcessServicesMenu;
        NSApp.mainMenu = owner.menu;
        if (owner.detached) @throw [NSException exceptionWithName:NSInternalInconsistencyException reason:@"Menu detached during activation" userInfo:nil];
        if (services && NSApp.servicesMenu != nwProcessServicesMenu)
            @throw [NSException exceptionWithName:NSInternalInconsistencyException reason:@"Services registration changed during activation" userInfo:nil];
        nwActiveMenuAttachment = owner; nwBorrowedServicesItem = services;
        return 1;
    } @catch (NSException *exception) {
        (void)exception;
        if (services != previousItem && services.submenu == nwProcessServicesMenu) services.submenu = previousSubmenu;
        if (previousItem) previousItem.submenu = nwProcessServicesMenu;
        if (NSApp.mainMenu == owner.menu) NSApp.mainMenu = previousMain;
        nwActiveMenuAttachment = previousOwner; nwBorrowedServicesItem = previousItem;
        return 0;
    }
}
@implementation NWMenuAttachment
- (void)dealloc {
    if (_keyObserver) [NSNotificationCenter.defaultCenter removeObserver:_keyObserver];
    if (_closeObserver) [NSNotificationCenter.defaultCenter removeObserver:_closeObserver];
}
@end
void *nw_apple_menu_attach(void *services, void *window, void *menu) {
    @try {
        NWMenuAttachment *owner = [NWMenuAttachment new];
        owner.menu = (__bridge NSMenu *)menu; owner.window = (__bridge NSWindow *)window; owner.application = window == NULL;
        owner.sink = (__bridge NWServices *)services;
        __weak NWMenuAttachment *weakOwner = owner;
        owner.keyObserver = [NSNotificationCenter.defaultCenter addObserverForName:NSWindowDidBecomeKeyNotification
            object:owner.window queue:nil usingBlock:^(NSNotification *notification) {
                (void)notification;
                NWMenuAttachment *strongOwner = weakOwner;
                if (strongOwner) [strongOwner.sink activate:0];
            }];
        if (owner.window) owner.closeObserver = [NSNotificationCenter.defaultCenter addObserverForName:NSWindowWillCloseNotification
            object:owner.window queue:nil usingBlock:^(NSNotification *notification) {
                NWMenuAttachment *strongOwner = weakOwner;
                if (strongOwner) [strongOwner.sink activate:-(int64_t)(uintptr_t)(__bridge void *)notification.object];
            }];
        return (__bridge_retained void *)owner;
    } @catch (NSException *exception) { (void)exception; return NULL; }
}
int nw_apple_menu_activate(void *attachment) {
    @try { return nw_menu_activate((__bridge NWMenuAttachment *)attachment); }
    @catch (NSException *exception) { (void)exception; return 0; }
}
int nw_apple_menu_popup(void *menu, void *window, int has_position, int x, int y) {
    NW_SERVICE_OPERATION(NSWindow *parent = (__bridge NSWindow *)window;
        NSPoint screenPoint = has_position ? [(parent.screen ?: NSScreen.mainScreen) convertRectFromBacking:NSMakeRect(x, y, 0, 0)].origin : NSEvent.mouseLocation;
        NSPoint point = [parent.contentView convertPoint:[parent convertPointFromScreen:screenPoint] fromView:nil];
        [(__bridge NSMenu *)menu popUpMenuPositioningItem:nil atLocation:point inView:parent.contentView])
}
int nw_apple_menu_detach(void *attachment) {
    NWMenuAttachment *owner = (__bridge_transfer NWMenuAttachment *)attachment;
    owner.detached = YES;
    int success = 1;
    @try {
    if (nwActiveMenuAttachment == owner) {
        nw_services_unborrow(nwBorrowedServicesItem); nwBorrowedServicesItem = nil;
        if (NSApp.mainMenu == owner.menu) NSApp.mainMenu = nil;
        nwActiveMenuAttachment = nil;
    }
    } @catch (NSException *exception) { (void)exception; success = 0; }
    owner.sink = nil;
    return success;
}

static NSBitmapImageRep *bitmap(const uint8_t *rgba, int width, int height) {
    if (!rgba || width <= 0 || height <= 0 || (uint64_t)width * (uint64_t)height > 16777216) return nil;
    NSBitmapImageRep *representation = [[NSBitmapImageRep alloc] initWithBitmapDataPlanes:NULL
        pixelsWide:width pixelsHigh:height bitsPerSample:8 samplesPerPixel:4 hasAlpha:YES isPlanar:NO
        colorSpaceName:NSCalibratedRGBColorSpace bitmapFormat:NSBitmapFormatAlphaNonpremultiplied
        bytesPerRow:width * 4 bitsPerPixel:32];
    if (!representation) return nil;
    memcpy(representation.bitmapData, rgba, (size_t)width * (size_t)height * 4);
    return representation;
}
static NSImage *image(const uint8_t *rgba, int width, int height) {
    NSBitmapImageRep *representation = bitmap(rgba, width, height);
    if (!representation) return nil;
    NSImage *result = [[NSImage alloc] initWithSize:NSMakeSize(width, height)];
    [result addRepresentation:representation];
    return result;
}
int nw_apple_menu_item_about(void *item, const char *name, const char *version, const char *short_version,
                            const char *credits, const char *website, const char *website_label,
                            const uint8_t *rgba, int width, int height) {
    NW_SERVICE_OPERATION(NWMenuItem *owner = (__bridge NWMenuItem *)item;
        if (owner.role != 7 || width > 256 || height > 256) return 0;
        NSMutableDictionary<NSAboutPanelOptionKey, id> *options = [NSMutableDictionary new];
        if (name) options[NSAboutPanelOptionApplicationName] = [NSString stringWithUTF8String:name];
        if (version) options[NSAboutPanelOptionVersion] = [NSString stringWithUTF8String:version];
        if (short_version) options[NSAboutPanelOptionApplicationVersion] = [NSString stringWithUTF8String:short_version];
        if (rgba) {
            NSImage *icon = image(rgba, width, height);
            if (!icon) return 0;
            options[NSAboutPanelOptionApplicationIcon] = icon;
        } else if (width || height) return 0;
        NSMutableAttributedString *text = [[NSMutableAttributedString alloc] initWithString:credits ? [NSString stringWithUTF8String:credits] : @""];
        if (website) {
            NSURL *url = [NSURL URLWithString:[NSString stringWithUTF8String:website]];
            if (!url || !([url.scheme isEqualToString:@"https"] || [url.scheme isEqualToString:@"http"]) || url.user.length || url.password.length) return 0;
            if (text.length) [text appendAttributedString:[[NSAttributedString alloc] initWithString:@"\n\n"]];
            NSString *label = website_label ? [NSString stringWithUTF8String:website_label] : url.absoluteString;
            [text appendAttributedString:[[NSAttributedString alloc] initWithString:label attributes:@{NSLinkAttributeName:url}]];
        }
        if (credits || website) options[NSAboutPanelOptionCredits] = text;
        owner.aboutOptions = options)
}
int nw_apple_menu_item_image(void *item, const uint8_t *rgba, int width, int height) {
    NW_SERVICE_OPERATION(NSImage *icon = image(rgba, width, height);
        if (!icon) return 0;
        icon.size = NSMakeSize(16, 16);
        ((__bridge NWMenuItem *)item).item.image = icon)
}
@interface NWStatus : NSObject
@property(nonatomic, assign) BOOL workspaceObserver;
@property(nonatomic, assign) pid_t controlCenter;
@property(nonatomic, assign) pid_t systemUI;
- (void)refreshMenuBarProcesses;
- (void)restoreAfterRestart;
@property(nonatomic, strong) NSStatusItem *item;
@property(nonatomic, strong) NWServices *sink;
@property(nonatomic, assign) int64_t identifier;
@property(nonatomic, strong) NSTrackingArea *tracking;
@property(nonatomic, strong) id monitor;
@property(nonatomic, assign) nw_apple_status_pointer_callback pointer;
@property(nonatomic, assign) void *pointerContext;
- (void)clicked:(id)sender;
- (void)buttonEvent:(NSEvent *)event;
- (void)emitPointer:(int)kind event:(NSEvent *)event button:(int)button state:(int)state;
@end
@implementation NWStatus
// Background menu-bar agents can restart without a workspace launch notification.
- (void)refreshMenuBarProcesses {
    if (!self.sink) return;
    BOOL restarted = NO;
    for (NSRunningApplication *app in NSWorkspace.sharedWorkspace.runningApplications) {
        if (app.terminated || app.processIdentifier <= 0) continue;
        if ([app.bundleIdentifier isEqualToString:@"com.apple.controlcenter"]) {
            restarted |= _controlCenter && _controlCenter != app.processIdentifier;
            _controlCenter = app.processIdentifier;
        } else if ([app.bundleIdentifier isEqualToString:@"com.apple.systemuiserver"]) {
            restarted |= _systemUI && _systemUI != app.processIdentifier;
            _systemUI = app.processIdentifier;
        }
    }
    if (restarted) [self restoreAfterRestart];
}
- (void)observeValueForKeyPath:(NSString *)keyPath ofObject:(id)object change:(NSDictionary *)change context:(void *)context {
    if (context != (__bridge void *)self) {
        [super observeValueForKeyPath:keyPath ofObject:object change:change context:context];
        return;
    }
    dispatch_async(dispatch_get_main_queue(), ^{ [self refreshMenuBarProcesses]; });
}
- (void)restoreAfterRestart {
    NSStatusItem *previous = self.item;
    if (!previous || !self.sink) return;
    NSStatusItem *replacement = nil;
    @try {
        replacement = [NSStatusBar.systemStatusBar statusItemWithLength:NSVariableStatusItemLength];
        NSStatusBarButton *button = replacement.button;
        if (!button) {
            if (replacement) [NSStatusBar.systemStatusBar removeStatusItem:replacement];
            return;
        }
        button.title = previous.button.title;
        button.toolTip = previous.button.toolTip;
        button.image = previous.button.image;
        button.target = self;
        button.action = @selector(clicked:);
        [button sendActionOn:NSEventMaskLeftMouseDown | NSEventMaskLeftMouseUp];
        replacement.visible = previous.visible;
        replacement.menu = previous.menu;
        NSTrackingArea *tracking = [[NSTrackingArea alloc] initWithRect:NSZeroRect options:self.tracking.options owner:self userInfo:nil];
        [button addTrackingArea:tracking];
        [NSStatusBar.systemStatusBar removeStatusItem:previous];
        self.item = replacement;
        self.tracking = tracking;
        previous.button.target = nil;
    } @catch (NSException *exception) {
        (void)exception;
        if (replacement && self.item != replacement) [NSStatusBar.systemStatusBar removeStatusItem:replacement];
    }
}
- (void)clicked:(id)sender {
    if (sender != self.item.button) return;
    NSEvent *event = NSApp.currentEvent;
    if (event.type == NSEventTypeLeftMouseDown || event.type == NSEventTypeLeftMouseUp) [self buttonEvent:event];
    else if (!event || event.type == NSEventTypeKeyDown || event.type == NSEventTypeKeyUp) {
        [self emitPointer:5 event:event button:0 state:0];
    }
}
- (void)buttonEvent:(NSEvent *)event {
    BOOL pressed = event.type == NSEventTypeLeftMouseDown || event.type == NSEventTypeRightMouseDown || event.type == NSEventTypeOtherMouseDown;
    int button = event.type == NSEventTypeLeftMouseDown || event.type == NSEventTypeLeftMouseUp ? 1 :
        event.type == NSEventTypeRightMouseDown || event.type == NSEventTypeRightMouseUp ? 2 : event.buttonNumber == 2 ? 3 : 0;
    if (!button) return;
    int kind = !pressed && event.clickCount > 1 ? 1 : 0;
    if (!pressed && button != 3) [_sink activate:_identifier detail:kind == 1 ? 2 : button == 2 ? 1 : 0];
    [self emitPointer:kind event:event button:button state:pressed ? 1 : 2];
    if (!pressed && button == 2) [self emitPointer:6 event:event button:button state:2];
}
- (void)emitPointer:(int)kind event:(NSEvent *)event button:(int)button state:(int)state {
    if (!_pointer || (kind != 5 && !event.window.screen)) return;
    @try {
        NSWindow *window = event.window;
        NSStatusBarButton *view = _item.button;
        if (!view.window.screen) return;
        NSRect rectangle = [view.window convertRectToScreen:[view convertRect:view.bounds toView:nil]];
        rectangle = [view.window.screen convertRectToBacking:rectangle];
        NSPoint point = NSMakePoint(NSMidX(rectangle), NSMidY(rectangle));
        if (kind != 5) {
            NSPoint location = [window convertPointToScreen:event.locationInWindow];
            point = [window.screen convertRectToBacking:NSMakeRect(location.x, location.y, 0, 0)].origin;
        }
        nw_apple_status_pointer value = {kind, button, state, 1, point.x, point.y,
            rectangle.origin.x, rectangle.origin.y, rectangle.size.width, rectangle.size.height};
        _pointer(_pointerContext, _identifier, &value);
    } @catch (NSException *exception) { (void)exception; }
}
- (void)mouseEntered:(NSEvent *)event { [self emitPointer:2 event:event button:0 state:0]; }
- (void)mouseMoved:(NSEvent *)event { [self emitPointer:3 event:event button:0 state:0]; }
- (void)mouseExited:(NSEvent *)event { [self emitPointer:4 event:event button:0 state:0]; }
@end
_Static_assert(sizeof(nw_apple_status_pointer) == 64, "Status pointer ABI layout");
_Static_assert(offsetof(nw_apple_status_pointer, x) == 16, "Status pointer coordinates ABI offset");
_Static_assert(offsetof(nw_apple_status_pointer, rectangle_x) == 32, "Status pointer rectangle ABI offset");
static int release_status(NWStatus *owner) {
    owner.pointer = NULL; owner.pointerContext = NULL;
    owner.item.button.target = nil; owner.sink = nil;
    int result = 1;
    @try { if (owner.workspaceObserver) [NSWorkspace.sharedWorkspace removeObserver:owner forKeyPath:@"runningApplications" context:(__bridge void *)owner]; }
    @catch (NSException *exception) { (void)exception; result = 0; }
    owner.workspaceObserver = NO;
    @try { if (owner.tracking) [owner.item.button removeTrackingArea:owner.tracking]; }
    @catch (NSException *exception) { (void)exception; result = 0; }
    owner.tracking = nil;
    @try { if (owner.monitor) [NSEvent removeMonitor:owner.monitor]; }
    @catch (NSException *exception) { (void)exception; result = 0; }
    owner.monitor = nil;
    @try { if (owner.item) [NSStatusBar.systemStatusBar removeStatusItem:owner.item]; }
    @catch (NSException *exception) { (void)exception; result = 0; }
    owner.item = nil;
    return result;
}
void *nw_apple_status_create(void *services, int64_t identifier, const char *title, const char *tooltip,
                            const uint8_t *rgba, int width, int height) {
    NWStatus *owner = [NWStatus new];
    @try {
        owner.sink = (__bridge NWServices *)services; owner.identifier = identifier;
        owner.item = [NSStatusBar.systemStatusBar statusItemWithLength:NSVariableStatusItemLength];
        if (!owner.item.button) { release_status(owner); return NULL; }
        owner.item.button.title = [NSString stringWithUTF8String:title];
        owner.item.button.toolTip = [NSString stringWithUTF8String:tooltip];
        owner.item.button.target = owner; owner.item.button.action = @selector(clicked:);
        [owner.item.button sendActionOn:NSEventMaskLeftMouseDown | NSEventMaskLeftMouseUp];
        owner.tracking = [[NSTrackingArea alloc] initWithRect:NSZeroRect options:NSTrackingMouseEnteredAndExited |
            NSTrackingMouseMoved | NSTrackingActiveAlways | NSTrackingInVisibleRect owner:owner userInfo:nil];
        [owner.item.button addTrackingArea:owner.tracking];
        __weak NWStatus *weakOwner = owner;
        owner.monitor = [NSEvent addLocalMonitorForEventsMatchingMask:NSEventMaskRightMouseDown | NSEventMaskRightMouseUp |
            NSEventMaskOtherMouseDown | NSEventMaskOtherMouseUp handler:^NSEvent *(NSEvent *event) {
                __attribute__((objc_precise_lifetime)) NWStatus *target = weakOwner;
                NSStatusBarButton *button = target.item.button;
                if (!target || event.window != button.window ||
                    !NSMouseInRect([button convertPoint:event.locationInWindow fromView:nil], button.bounds, button.flipped)) return event;
                [target buttonEvent:event];
                return nil;
            }];
        [owner refreshMenuBarProcesses];
        [NSWorkspace.sharedWorkspace addObserver:owner forKeyPath:@"runningApplications"
            options:0 context:(__bridge void *)owner];
        owner.workspaceObserver = YES;
        if (!owner.workspaceObserver || !owner.tracking || !owner.monitor) { release_status(owner); return NULL; }
        if (rgba) {
            owner.item.button.image = image(rgba, width, height);
            if (!owner.item.button.image) { release_status(owner); return NULL; }
        }
        return (__bridge_retained void *)owner;
    } @catch (NSException *exception) { (void)exception; release_status(owner); return NULL; }
}
int nw_apple_status_update(void *status, const char *title, const char *tooltip, void *menu, int visible) {
    NW_SERVICE_OPERATION(NWStatus *owner = (__bridge NWStatus *)status;
        owner.item.button.title = [NSString stringWithUTF8String:title];
        owner.item.button.toolTip = [NSString stringWithUTF8String:tooltip];
        owner.item.menu = (__bridge NSMenu *)menu;
        owner.item.visible = visible != 0)
}
int nw_apple_status_popup(void *status, void *menu) {
    NWStatus *owner = (__bridge NWStatus *)status;
    NWServices *sink = owner.sink;
    NSMenu *popup = (__bridge NSMenu *)menu;
    @try {
        [sink.activeStatusMenus addObject:popup];
        [popup popUpMenuPositioningItem:nil atLocation:NSMakePoint(0, owner.item.button.bounds.size.height) inView:owner.item.button];
        return 1;
    } @catch (NSException *exception) { (void)exception; return 0; }
    @finally { [sink.activeStatusMenus removeObject:popup]; }
}
int nw_apple_status_image(void *status, const uint8_t *rgba, int width, int height) {
    NW_SERVICE_OPERATION(NSImage *replacement = rgba ? image(rgba, width, height) : nil;
        if (rgba && !replacement) return 0;
        ((__bridge NWStatus *)status).item.button.image = replacement)
}
int nw_apple_status_rectangle(void *status, double *x, double *y, double *width, double *height) {
    NW_SERVICE_OPERATION(NSStatusBarButton *button = ((__bridge NWStatus *)status).item.button;
        if (!button.window || !button.window.screen) return 0;
        NSRect rect = [button.window convertRectToScreen:[button convertRect:button.bounds toView:nil]];
        rect = [button.window.screen convertRectToBacking:rect];
        *x = rect.origin.x; *y = rect.origin.y; *width = rect.size.width; *height = rect.size.height)
}
int nw_apple_status_pointer_set(void *status, nw_apple_status_pointer_callback callback, void *context) {
    NW_SERVICE_OPERATION(NWStatus *owner = (__bridge NWStatus *)status; owner.pointer = callback; owner.pointerContext = context)
}
int nw_apple_status_release(void *status) {
    NWStatus *owner = (__bridge_transfer NWStatus *)status;
    return release_status(owner);
}

@interface NWHotkey : NSObject
@property(nonatomic, assign) EventHotKeyRef hotkey;
@property(nonatomic, assign) EventHandlerRef handler;
@property(nonatomic, strong) NWServices *sink;
@property(nonatomic, assign) int64_t identifier;
@end
@implementation NWHotkey
@end
static OSStatus hotkey_event(EventHandlerCallRef next, EventRef event, void *context) {
    (void)next;
    NWHotkey *owner = (__bridge NWHotkey *)context;
    EventHotKeyID identifier = {0};
    OSStatus result = GetEventParameter(event, kEventParamDirectObject, typeEventHotKeyID, NULL,
        sizeof(identifier), NULL, &identifier);
    if (result != noErr || identifier.signature != 0x4E575648 || identifier.id != (UInt32)owner.identifier)
        return eventNotHandledErr;
    [owner.sink activate:owner.identifier detail:GetEventKind(event) == kEventHotKeyReleased ? 1 : 0];
    return noErr;
}
int nw_apple_keycode_for_character(const char *character, uint32_t *keycode) {
    NSString *text = [NSString stringWithUTF8String:character];
    if (text.length != 1) return 0;
    TISInputSourceRef source = TISCopyCurrentKeyboardLayoutInputSource();
    if (!source) return 0;
    CFDataRef data = TISGetInputSourceProperty(source, kTISPropertyUnicodeKeyLayoutData);
    if (!data) { CFRelease(source); return 0; }
    const UCKeyboardLayout *layout = (const UCKeyboardLayout *)CFDataGetBytePtr(data);
    int found = 0;
    for (UInt16 key = 0; key < 128; key++) {
        UInt32 dead = 0; UniChar chars[4] = {0}; UniCharCount count = 0;
        OSStatus result = UCKeyTranslate(layout, key, kUCKeyActionDown, 0, LMGetKbdType(),
            kUCKeyTranslateNoDeadKeysBit, &dead, 4, &count, chars);
        if (result == noErr && count == 1 && chars[0] == [text characterAtIndex:0]) {
            *keycode = key; found = 1; break;
        }
    }
    CFRelease(source);
    return found;
}
void *nw_apple_hotkey_register(void *services, int64_t identifier, uint32_t key, uint32_t modifiers, int *error) {
    NWHotkey *owner = [NWHotkey new];
    owner.sink = (__bridge NWServices *)services; owner.identifier = identifier;
    const EventTypeSpec types[] = {{kEventClassKeyboard, kEventHotKeyPressed}, {kEventClassKeyboard, kEventHotKeyReleased}};
    EventHandlerRef handler = NULL;
    *error = InstallApplicationEventHandler(&hotkey_event, 2, types, (__bridge void *)owner, &handler);
    if (*error != noErr) return NULL;
    owner.handler = handler;
    EventHotKeyID nativeId = {0x4E575648, (UInt32)identifier};
    EventHotKeyRef hotkey = NULL;
    *error = RegisterEventHotKey(key, modifiers, nativeId, GetApplicationEventTarget(), 0, &hotkey);
    if (*error != noErr) { RemoveEventHandler(owner.handler); return NULL; }
    owner.hotkey = hotkey;
    return (__bridge_retained void *)owner;
}
int nw_apple_hotkey_release(void *hotkey) {
    NWHotkey *owner = (__bridge NWHotkey *)hotkey;
    OSStatus result = owner.hotkey ? UnregisterEventHotKey(owner.hotkey) : noErr;
    if (result != noErr) return (int)result;
    owner.hotkey = NULL;
    result = owner.handler ? RemoveEventHandler(owner.handler) : noErr;
    if (result != noErr) return (int)result;
    owner.handler = NULL;
    owner.sink = nil;
    (void)CFBridgingRelease(hotkey);
    return 0;
}

static NSPasteboardType pasteboard_type(int format) { return format == 0 ? NSPasteboardTypeString : NSPasteboardTypeHTML; }
int nw_apple_pasteboard_clear(void) {
    NW_SERVICE_OPERATION([NSPasteboard.generalPasteboard clearContents])
}
uint8_t *nw_apple_pasteboard_read(int format, size_t *length, int *present) {
    *length = 0; *present = -1;
    @try {
        NSString *text = [NSPasteboard.generalPasteboard stringForType:pasteboard_type(format)];
        NSData *data = [text dataUsingEncoding:NSUTF8StringEncoding];
        if (!data) { *present = 0; return NULL; }
        uint8_t *result = malloc(MAX((NSUInteger)1, data.length));
        if (!result) return NULL;
        memcpy(result, data.bytes, data.length); *length = data.length; *present = 1;
        return result;
    } @catch (NSException *exception) { (void)exception; return NULL; }
}
int nw_apple_pasteboard_write(int format, const uint8_t *bytes, size_t length) {
    NW_SERVICE_OPERATION(NSPasteboard *board = NSPasteboard.generalPasteboard;
        [board clearContents];
        NSString *text = [[NSString alloc] initWithBytes:bytes length:length encoding:NSUTF8StringEncoding];
        if (!text || ![board setString:text forType:pasteboard_type(format)]) return 0)
}
int nw_apple_pasteboard_write_image(const uint8_t *rgba, int width, int height) {
    NW_SERVICE_OPERATION(NSBitmapImageRep *representation = bitmap(rgba, width, height);
        if (!representation) return 0;
        NSData *data = [representation representationUsingType:NSBitmapImageFileTypePNG properties:@{}];
        if (!data) return 0;
        [NSPasteboard.generalPasteboard clearContents];
        if (![NSPasteboard.generalPasteboard setData:data forType:NSPasteboardTypePNG]) return 0)
}
static uint8_t *decode_image(NSImage *source, int *width, int *height, size_t *output_length) {
    *width = 0; *height = 0; *output_length = 0;
    CGImageRef cgImage = [source CGImageForProposedRect:NULL context:nil hints:nil];
    if (!cgImage) return NULL;
    size_t w = CGImageGetWidth(cgImage), h = CGImageGetHeight(cgImage);
    if (!w || !h || w > 32768 || h > 32768 || w * h > 16777216) return NULL;
    size_t length = w * h * 4;
    uint8_t *bytes = calloc(1, length);
    if (!bytes) return NULL;
    CGColorSpaceRef color = CGColorSpaceCreateWithName(kCGColorSpaceSRGB);
    CGContextRef context = CGBitmapContextCreate(bytes, w, h, 8, w * 4, color,
        kCGImageAlphaPremultipliedLast | kCGBitmapByteOrder32Big);
    CGColorSpaceRelease(color);
    if (!context) { free(bytes); return NULL; }
    CGContextDrawImage(context, CGRectMake(0, 0, w, h), cgImage);
    CGContextRelease(context);
    for (size_t index = 0; index < length; index += 4) {
        unsigned alpha = bytes[index + 3];
        for (size_t component = 0; component < 3; component++)
            bytes[index + component] = alpha == 0 ? 0 : (uint8_t)MIN(255u, ((unsigned)bytes[index + component] * 255u + alpha / 2u) / alpha);
    }
    *width = (int)w; *height = (int)h; *output_length = length;
    return bytes;
}
static BOOL copy_bitmap_rgba8(NSBitmapImageRep *image, uint8_t *output) {
    NSInteger width = image.pixelsWide, height = image.pixelsHigh;
    NSInteger samples = image.samplesPerPixel, stride = image.bytesPerRow;
    BOOL alpha = image.hasAlpha;
    NSInteger colors = samples - (alpha ? 1 : 0);
    NSBitmapFormat format = image.bitmapFormat;
    NSBitmapFormat unsupported = NSBitmapFormatFloatingPointSamples | NSBitmapFormatSixteenBitLittleEndian |
        NSBitmapFormatThirtyTwoBitLittleEndian | NSBitmapFormatSixteenBitBigEndian | NSBitmapFormatThirtyTwoBitBigEndian;
    if (width <= 0 || height <= 0 || image.bitsPerSample != 8 || image.planar ||
        !(colors == 1 || colors == 3) || image.bitsPerPixel != samples * 8 ||
        (format & unsupported) || (alpha && !(format & NSBitmapFormatAlphaNonpremultiplied)) ||
        stride < width * samples || image.bytesPerPlane / stride < height) return NO;
    const uint8_t *data = image.bitmapData;
    if (!data) return NO;
    BOOL alphaFirst = alpha && (format & NSBitmapFormatAlphaFirst);
    for (NSInteger y = 0; y < height; y++) {
        const uint8_t *source = data + y * stride;
        uint8_t *row = output + y * width * 4;
        if (samples == 4 && !alphaFirst) {
            memcpy(row, source, (size_t)width * 4);
            continue;
        }
        for (NSInteger x = 0; x < width; x++, source += samples, row += 4) {
            const uint8_t *color = source + (alphaFirst ? 1 : 0);
            row[0] = color[0]; row[1] = color[colors == 1 ? 0 : 1]; row[2] = color[colors == 1 ? 0 : 2];
            row[3] = alpha ? source[alphaFirst ? 0 : samples - 1] : 255;
        }
    }
    return YES;
}
uint8_t *nw_apple_image_decode(const uint8_t *bytes, size_t length, int *width, int *height, size_t *output_length) {
    *width = 0; *height = 0; *output_length = 0;
    uint8_t *result = NULL;
    @autoreleasepool { @try {
        const uint8_t signature[] = {137, 80, 78, 71, 13, 10, 26, 10};
        if (!bytes || length < 33 || memcmp(bytes, signature, sizeof(signature)) ||
            memcmp(bytes + 8, "\0\0\0\rIHDR", 8)) return NULL;
        uint32_t w = ((uint32_t)bytes[16] << 24) | ((uint32_t)bytes[17] << 16) | ((uint32_t)bytes[18] << 8) | bytes[19];
        uint32_t h = ((uint32_t)bytes[20] << 24) | ((uint32_t)bytes[21] << 16) | ((uint32_t)bytes[22] << 8) | bytes[23];
        if (!w || !h || w > 32768 || h > 32768 || (uint64_t)w * h > 16777216) return NULL;
        NSBitmapImageRep *image = [[NSBitmapImageRep alloc] initWithData:[NSData dataWithBytes:bytes length:length]];
        if (!image || image.pixelsWide != w || image.pixelsHigh != h) return NULL;
        NSInteger bits = image.bitsPerSample, samples = image.samplesPerPixel;
        BOOL alpha = image.hasAlpha;
        NSInteger colors = samples - (alpha ? 1 : 0);
        if (!(bits == 1 || bits == 2 || bits == 4 || bits == 8 || bits == 16) ||
            !(colors == 1 || colors == 3) || (image.bitmapFormat & NSBitmapFormatFloatingPointSamples) ||
            (alpha && !(image.bitmapFormat & NSBitmapFormatAlphaNonpremultiplied))) return NULL;
        size_t count = (size_t)w * h * 4;
        result = malloc(count);
        if (!result) return NULL;
        BOOL alphaFirst = alpha && (image.bitmapFormat & NSBitmapFormatAlphaFirst);
        NSUInteger maximum = ((NSUInteger)1 << bits) - 1;
        if (!copy_bitmap_rgba8(image, result))
        for (NSUInteger y = 0; y < h; y++) for (NSUInteger x = 0; x < w; x++) {
            NSUInteger pixel[5] = {0}; [image getPixel:pixel atX:x y:y];
            size_t offset = (y * w + x) * 4;
            for (NSUInteger component = 0; component < 4; component++) {
                NSUInteger value = component == 3 ? (alpha ? pixel[alphaFirst ? 0 : samples - 1] : maximum)
                    : pixel[(alphaFirst ? 1 : 0) + (colors == 1 ? 0 : component)];
                result[offset + component] = bits == 16 ? (uint8_t)(value >> 8) : (uint8_t)(value * 255 / maximum);
            }
        }
        *width = (int)w; *height = (int)h; *output_length = count;
        return result;
    }
    @catch (NSException *exception) { (void)exception; *width = 0; *height = 0; *output_length = 0; return NULL; }
    @finally { if (!*output_length) free(result); } }
}
uint8_t *nw_apple_pasteboard_read_image(int *width, int *height, size_t *length, int *present) {
    *width = 0; *height = 0; *length = 0; *present = -1;
    @try {
        // Preserve PNG samples before NSImage renders them into a different color space.
        NSPasteboard *pasteboard = NSPasteboard.generalPasteboard;
        NSData *png = [pasteboard dataForType:NSPasteboardTypePNG];
        if (png) {
            uint8_t *pixels = nw_apple_image_decode(png.bytes, png.length, width, height, length);
            if (pixels) { *present = 1; return pixels; }
        }
        NSArray *images = [pasteboard readObjectsForClasses:@[NSImage.class] options:nil];
        if (!images.count) { *present = 0; return NULL; }
        uint8_t *result = decode_image(images[0], width, height, length);
        if (result) *present = 1;
        return result;
    } @catch (NSException *exception) { (void)exception; return NULL; }
}

@interface NWDialog : NSObject
@property(nonatomic, strong) NSWindow *window;
@property(nonatomic, strong) NSSavePanel *filePanel;
@property(nonatomic, strong) NSAlert *alert;
@property(nonatomic, strong) NWServices *sink;
@property(nonatomic, assign) uint64_t operation;
@property(nonatomic, assign) BOOL completed;
@property(nonatomic, strong) id parentObserver;
- (void)messageClicked:(NSButton *)sender;
- (void)completeMessage:(NSInteger)result;
- (void)watchParent:(NSWindow *)parent;
- (void)stopWatchingParent;
@end
@implementation NWDialog
- (void)watchParent:(NSWindow *)parent {
    if (!parent) return;
    __weak NWDialog *weakOwner = self;
    self.parentObserver = [NSNotificationCenter.defaultCenter addObserverForName:NSWindowWillCloseNotification
        object:parent queue:nil usingBlock:^(NSNotification *notification) {
            (void)notification;
            __attribute__((objc_precise_lifetime)) NWDialog *owner = weakOwner;
            if (owner && !owner.completed) nw_apple_dialog_cancel((__bridge void *)owner);
        }];
}
- (void)stopWatchingParent {
    if (_parentObserver) [NSNotificationCenter.defaultCenter removeObserver:_parentObserver];
    _parentObserver = nil;
}
- (void)dealloc { if (_parentObserver) [NSNotificationCenter.defaultCenter removeObserver:_parentObserver]; }
- (void)messageClicked:(NSButton *)sender { [self completeMessage:sender.tag]; }
- (void)completeMessage:(NSInteger)result {
    __attribute__((objc_precise_lifetime)) NWDialog *owner = self;
    if (owner.completed) return;
    owner.completed = YES;
    [owner stopWatchingParent];
    [owner.window orderOut:nil];
    [owner.sink complete:owner.operation status:result];
    // A saturated managed queue may release its dialog retain synchronously.
    // Keep this Objective-C receiver alive through the post-callback cleanup.
    owner.alert = nil; owner.window = nil;
}
@end
void *nw_apple_file_dialog(void *services, uint64_t operation, void *parent, int kind,
                          const char *title, const char *directory, const char *filename, const char *extensions) {
    NWDialog *owner = [NWDialog new];
    @try {
        owner.sink = (__bridge NWServices *)services; owner.operation = operation;
        [owner watchParent:(__bridge NSWindow *)parent];
        NSSavePanel *panel = kind == 3 ? NSSavePanel.savePanel : NSOpenPanel.openPanel;
        owner.filePanel = panel; owner.window = panel;
        if (kind != 3) {
            NSOpenPanel *open = (NSOpenPanel *)panel;
            open.canChooseFiles = kind != 2 && kind != 4; open.canChooseDirectories = kind == 2 || kind == 4;
            open.allowsMultipleSelection = kind == 1 || kind == 4;
        }
        if (title[0]) panel.title = [NSString stringWithUTF8String:title];
        if (directory[0]) panel.directoryURL = [NSURL fileURLWithPath:[NSString stringWithUTF8String:directory] isDirectory:YES];
        if (filename[0]) panel.nameFieldStringValue = [NSString stringWithUTF8String:filename];
        if (extensions[0]) {
            NSMutableArray<UTType *> *types = [NSMutableArray new];
            for (NSString *extension in [[NSString stringWithUTF8String:extensions] componentsSeparatedByString:@"\n"]) {
                UTType *type = [UTType typeWithFilenameExtension:extension];
                if (type) [types addObject:type];
            }
            if (!types.count) return NULL;
            panel.allowedContentTypes = types;
        }
        void (^completion)(NSModalResponse) = ^(NSModalResponse response) {
            if (owner.completed) return;
            owner.completed = YES;
            [owner stopWatchingParent];
            [panel orderOut:nil];
            NSArray<NSURL *> *urls = response != NSModalResponseOK ? @[] :
                kind == 3 ? (panel.URL ? @[panel.URL] : @[]) : ((NSOpenPanel *)panel).URLs;
            const char **paths = calloc(MAX((NSUInteger)1, urls.count), sizeof(char *));
            if (paths) for (NSUInteger index = 0; index < urls.count; index++) paths[index] = urls[index].fileSystemRepresentation;
            if (owner.sink.files) owner.sink.files(owner.sink.context, operation,
                paths ? (response == NSModalResponseOK ? 1 : 0) : -1, urls.count, paths);
            free(paths);
            owner.filePanel = nil; owner.window = nil;
        };
        if (parent) [panel beginSheetModalForWindow:(__bridge NSWindow *)parent completionHandler:completion];
        else [panel beginWithCompletionHandler:completion];
        return (__bridge_retained void *)owner;
    } @catch (NSException *exception) {
        (void)exception;
        owner.completed = YES; owner.sink = nil;
        [owner.window orderOut:nil]; owner.filePanel = nil; owner.window = nil;
        return NULL;
    }
}
void *nw_apple_message_dialog(void *services, uint64_t operation, void *parent, const char *title,
                             const char *message, int buttons, int icon, const char *ok_label,
                             const char *cancel_label, const char *yes_label, const char *no_label) {
    NWDialog *owner = [NWDialog new];
    @try {
        owner.sink = (__bridge NWServices *)services; owner.operation = operation;
        [owner watchParent:(__bridge NSWindow *)parent];
        NSAlert *alert = [NSAlert new]; owner.alert = alert; owner.window = alert.window;
        alert.messageText = [NSString stringWithUTF8String:title];
        alert.informativeText = [NSString stringWithUTF8String:message];
        alert.alertStyle = icon == 3 ? NSAlertStyleCritical : icon == 2 ? NSAlertStyleWarning : NSAlertStyleInformational;
        NSArray<NSNumber *> *roles = buttons == 0 ? @[@0] : buttons == 1 ? @[@0, @1] : buttons == 2 ? @[@2, @3] : @[@2, @3, @1];
        NSArray<NSString *> *labels = @[[NSString stringWithUTF8String:ok_label], [NSString stringWithUTF8String:cancel_label],
            [NSString stringWithUTF8String:yes_label], [NSString stringWithUTF8String:no_label]];
        for (NSNumber *role in roles) {
            NSString *label = labels[role.unsignedIntegerValue];
            NSButton *button = [alert addButtonWithTitle:label];
            button.tag = role.integerValue;
        }
        if (parent) {
            [alert beginSheetModalForWindow:(__bridge NSWindow *)parent completionHandler:^(NSModalResponse response) {
                NSInteger index = response - NSAlertFirstButtonReturn;
                [owner completeMessage:index >= 0 && index < (NSInteger)alert.buttons.count ? alert.buttons[(NSUInteger)index].tag : 1];
            }];
        } else {
            for (NSButton *button in alert.buttons) { button.target = owner; button.action = @selector(messageClicked:); }
            [alert.window makeKeyAndOrderFront:nil];
        }
        return (__bridge_retained void *)owner;
    } @catch (NSException *exception) {
        (void)exception; owner.completed = YES; owner.sink = nil;
        [owner.window orderOut:nil]; owner.alert = nil; owner.window = nil;
        return NULL;
    }
}
void nw_apple_dialog_cancel(void *dialog) {
    __attribute__((objc_precise_lifetime)) NWDialog *owner = (__bridge NWDialog *)dialog;
    @try {
        if (owner.completed) return;
        if (owner.filePanel) [owner.filePanel cancel:nil];
        else if (owner.window.sheetParent) [owner.window.sheetParent endSheet:owner.window returnCode:NSModalResponseCancel];
        else [owner completeMessage:1];
    } @catch (NSException *exception) {
        (void)exception;
        if (!owner.completed) {
            owner.completed = YES; [owner stopWatchingParent]; [owner.window orderOut:nil];
            if (owner.filePanel && owner.sink.files) owner.sink.files(owner.sink.context, owner.operation, -1, 0, NULL);
            else [owner.sink complete:owner.operation status:-1];
        }
    }
}
void nw_apple_dialog_release(void *dialog) {
    NWDialog *owner = (__bridge_transfer NWDialog *)dialog;
    owner.sink = nil;
}

int nw_apple_notification_permission(void *services, uint64_t operation) {
    NW_SERVICE_OPERATION(NWServices *sink = (__bridge NWServices *)services;
        if (!NSBundle.mainBundle.bundleIdentifier.length) return 0;
        [UNUserNotificationCenter.currentNotificationCenter requestAuthorizationWithOptions:
            UNAuthorizationOptionAlert | UNAuthorizationOptionBadge | UNAuthorizationOptionSound
            completionHandler:^(BOOL granted, NSError *error) {
                int64_t result = error ? -1 : granted ? 1 : 0;
                dispatch_async(dispatch_get_main_queue(), ^{ [sink complete:operation status:result]; });
            }])
}
static BOOL nw_notification_named_sound(NSString *name) {
    if (!name.length || name.length > 128) return NO;
    for (NSUInteger index = 0; index < name.length; index++) {
        unichar c = [name characterAtIndex:index];
        if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '.' || c == '_' || c == '-')) return NO;
    }
    NSString *extension = name.pathExtension.lowercaseString;
    if (![@[@"aiff", @"aif", @"wav", @"caf"] containsObject:extension]) return NO;
    NSURL *resourceRoot = NSBundle.mainBundle.resourceURL.URLByResolvingSymlinksInPath;
    NSURL *bundleRoot = NSBundle.mainBundle.bundleURL.URLByResolvingSymlinksInPath;
    NSURL *url = [NSBundle.mainBundle URLForResource:name withExtension:nil].URLByResolvingSymlinksInPath;
    if (!url || !resourceRoot || !bundleRoot ||
        ![resourceRoot.path hasPrefix:[bundleRoot.path stringByAppendingString:@"/"]] ||
        ![url.path hasPrefix:[resourceRoot.path stringByAppendingString:@"/"]]) return NO;
    NSNumber *regular = nil;
    if (![url getResourceValue:&regular forKey:NSURLIsRegularFileKey error:nil] || !regular.boolValue) return NO;
    AudioFileID file = NULL;
    if (AudioFileOpenURL((__bridge CFURLRef)url, kAudioFileReadPermission, 0, &file) != noErr) return NO;
    AudioStreamBasicDescription format = {0}; UInt32 size = sizeof(format);
    OSStatus status = AudioFileGetProperty(file, kAudioFilePropertyDataFormat, &size, &format);
    UInt64 packets = 0; size = sizeof(packets);
    if (status == noErr) status = AudioFileGetProperty(file, kAudioFilePropertyAudioDataPacketCount, &size, &packets);
    AudioFileTypeID type = 0; size = sizeof(type);
    if (status == noErr) status = AudioFileGetProperty(file, kAudioFilePropertyFileFormat, &size, &type);
    AudioFileClose(file);
    if (status != noErr || !format.mFramesPerPacket || !isfinite(format.mSampleRate) || format.mSampleRate <= 0) return NO;
    if (type != kAudioFileAIFFType && type != kAudioFileAIFCType && type != kAudioFileWAVEType && type != kAudioFileCAFType) return NO;
    if (format.mFormatID != kAudioFormatLinearPCM && format.mFormatID != kAudioFormatAppleIMA4 &&
        format.mFormatID != kAudioFormatULaw && format.mFormatID != kAudioFormatALaw) return NO;
    double duration = (double)packets * format.mFramesPerPacket / format.mSampleRate;
    return isfinite(duration) && duration > 0 && duration < 30;
}
static UNMutableNotificationContent *nw_notification_content(const char *title, const char *body,
        int sound_mode, const char *sound_name, int foreground_mode, int *status) {
    *status = 0;
    if (sound_mode < 0 || sound_mode > 2 || foreground_mode < 0 || foreground_mode > 1) return nil;
    NSString *soundName = sound_name ? [NSString stringWithUTF8String:sound_name] : nil;
    if (sound_mode == 2 && !nw_notification_named_sound(soundName)) { *status = -1; return nil; }
    if (sound_mode != 2 && soundName.length) return nil;
    UNMutableNotificationContent *content = [UNMutableNotificationContent new];
    content.title = [NSString stringWithUTF8String:title]; content.body = [NSString stringWithUTF8String:body];
    content.sound = sound_mode == 0 ? UNNotificationSound.defaultSound : sound_mode == 2 ? [UNNotificationSound soundNamed:soundName] : nil;
    *status = 1;
    return content;
}
int nw_apple_notification_submit(void *services, uint64_t operation, const char *application_id,
                                 const char *identifier, const char *title, const char *body,
                                 int sound_mode, const char *sound_name, int foreground_mode) {
    NW_SERVICE_OPERATION(NWServices *sink = (__bridge NWServices *)services;
        if (![NSBundle.mainBundle.bundleIdentifier isEqualToString:[NSString stringWithUTF8String:application_id]]) return 0;
        int status = 0;
        UNMutableNotificationContent *content = nw_notification_content(title, body, sound_mode, sound_name, foreground_mode, &status);
        if (!content) return status;
        UNUserNotificationCenter *center = UNUserNotificationCenter.currentNotificationCenter;
        if (!nw_notification_attach(sink, center)) return -2;
        content.userInfo = @{NWNotificationOwnerKey: sink.notificationNonce, NWNotificationOriginKey: nwNotificationProcessOrigin,
            NWNotificationForegroundKey: @(foreground_mode)};
        UNNotificationRequest *request = [UNNotificationRequest requestWithIdentifier:[NSString stringWithUTF8String:identifier]
            content:content trigger:nil];
        [center getNotificationSettingsWithCompletionHandler:^(UNNotificationSettings *settings) {
            if (settings.authorizationStatus != UNAuthorizationStatusAuthorized && settings.authorizationStatus != UNAuthorizationStatusProvisional) {
                dispatch_async(dispatch_get_main_queue(), ^{ [sink complete:operation status:-2]; });
                return;
            }
            @synchronized (NWNotificationDelegate.class) {
                if (sink.notificationsClosed) return;
                if (center.delegate != nwNotificationDelegate) {
                    dispatch_async(dispatch_get_main_queue(), ^{ [sink complete:operation status:-1]; });
                    return;
                }
                [center addNotificationRequest:request withCompletionHandler:^(NSError *error) {
                    int64_t result = error ? -1 : 0;
                    dispatch_async(dispatch_get_main_queue(), ^{ [sink complete:operation status:result]; });
                }];
            }
        }])
}
char *nw_apple_directory(int kind) {
    @try {
        NSURL *url = nil;
        if (kind == 3) url = [NSURL fileURLWithPath:NSTemporaryDirectory() isDirectory:YES];
        else if (kind == 4) url = NSBundle.mainBundle.resourceURL;
        else if (kind == 5) url = [NSURL fileURLWithPath:NSHomeDirectory() isDirectory:YES];
        else {
            NSSearchPathDirectory directory;
            switch (kind) {
                case 0: case 1: directory = NSApplicationSupportDirectory; break;
                case 2: directory = NSCachesDirectory; break;
                case 6: directory = NSDesktopDirectory; break;
                case 7: directory = NSDocumentDirectory; break;
                case 8: directory = NSDownloadsDirectory; break;
                case 9: directory = NSMusicDirectory; break;
                case 10: directory = NSPicturesDirectory; break;
                case 11: directory = NSMoviesDirectory; break;
                case 12: directory = NSSharedPublicDirectory; break;
                case 13: directory = NSLibraryDirectory; break;
                default: return NULL;
            }
            url = [NSFileManager.defaultManager URLsForDirectory:directory inDomains:NSUserDomainMask].firstObject;
        }
        return url ? strdup(url.fileSystemRepresentation) : NULL;
    } @catch (NSException *exception) { (void)exception; return NULL; }
}
