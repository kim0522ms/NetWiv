// Functional native assertions; no notification center requests or sound playback.
#import "../../native/netwiv-apple/netwiv_apple_services.m"

@interface NWTestCenter : NSObject
@property(nonatomic, weak) id<UNUserNotificationCenterDelegate> delegate;
@end
@implementation NWTestCenter
@end
@interface NWTestNotification : NSObject
@property(nonatomic, strong) UNNotificationRequest *request;
@end
@implementation NWTestNotification
@end
@interface NWTestPrevious : NSObject <UNUserNotificationCenterDelegate>
@property(nonatomic, assign) NSUInteger calls;
@end
@implementation NWTestPrevious
- (void)userNotificationCenter:(UNUserNotificationCenter *)center willPresentNotification:(UNNotification *)notification
        withCompletionHandler:(void (^)(UNNotificationPresentationOptions))completionHandler {
    (void)center; (void)notification; self.calls++; completionHandler(UNNotificationPresentationOptionBadge);
}
@end
@interface NWTestEmptyDelegate : NSObject <UNUserNotificationCenterDelegate>
@end
@implementation NWTestEmptyDelegate
@end

static void check(BOOL condition, const char *message) {
    if (!condition) { fprintf(stderr, "FAIL: %s\n", message); exit(1); }
}
static UNNotification *notification(NSString *nonce, int foreground) {
    UNMutableNotificationContent *content = [UNMutableNotificationContent new];
    content.title = @"Synthetic notification";
    content.sound = UNNotificationSound.defaultSound;
    content.badge = @1;
    if (nonce) content.userInfo = @{NWNotificationOwnerKey: nonce, NWNotificationOriginKey: nwNotificationProcessOrigin,
        NWNotificationForegroundKey: @(foreground)};
    NWTestNotification *value = [NWTestNotification new];
    value.request = [UNNotificationRequest requestWithIdentifier:NSUUID.UUID.UUIDString content:content trigger:nil];
    return (UNNotification *)value;
}
static UNNotificationPresentationOptions present(NWNotificationDelegate *owner, UNUserNotificationCenter *center, UNNotification *value) {
    __block NSUInteger calls = 0;
    __block UNNotificationPresentationOptions options = 0;
    [owner userNotificationCenter:center willPresentNotification:value withCompletionHandler:^(UNNotificationPresentationOptions result) {
        calls++; options = result;
    }];
    check(calls == 1, "delegate completion exactly once");
    return options;
}
static NSData *wave(unsigned seconds) {
    uint32_t length = seconds * 8000 * 2;
    NSMutableData *data = [NSMutableData dataWithLength:44 + length];
    uint8_t *bytes = data.mutableBytes;
    memcpy(bytes, "RIFF", 4); uint32_t riff = 36 + length; memcpy(bytes + 4, &riff, 4);
    memcpy(bytes + 8, "WAVEfmt ", 8); uint32_t size = 16; memcpy(bytes + 16, &size, 4);
    uint16_t format = 1, channels = 1, bits = 16, alignment = 2;
    uint32_t sampleRate = 8000, byteRate = 16000;
    memcpy(bytes + 20, &format, 2); memcpy(bytes + 22, &channels, 2);
    memcpy(bytes + 24, &sampleRate, 4); memcpy(bytes + 28, &byteRate, 4);
    memcpy(bytes + 32, &alignment, 2); memcpy(bytes + 34, &bits, 2);
    memcpy(bytes + 36, "data", 4); memcpy(bytes + 40, &length, 4);
    return data;
}
int main(void) {
    @autoreleasepool {
        NWTestCenter *fake = [NWTestCenter new];
        UNUserNotificationCenter *center = (UNUserNotificationCenter *)fake;
        NWServices *first = [NWServices new], *second = [NWServices new];
        check(nw_notification_attach(first, center), "first delegate owner");
        NWNotificationDelegate *broker = nwNotificationDelegate;
        check(nw_notification_attach(second, center) && broker == nwNotificationDelegate, "shared delegate owner");
        nw_notification_detach([NWServices new]);
        check(fake.delegate == broker && broker.owners.count == 2, "unregistered menu sink release preserves notification owners");
        UNNotification *owned = notification(first.notificationNonce, 0);
        UNNotification *ownedSilent = notification(first.notificationNonce, 1);
        UNNotificationPresentationOptions normal = UNNotificationPresentationOptionBanner | UNNotificationPresentationOptionList | UNNotificationPresentationOptionSound;
        check(present(broker, center, owned) == normal, "owned banner and sound");
        check(present(broker, center, notification(first.notificationNonce, 1)) == 0, "owned silent");
        check(present(broker, center, notification(nil, 0)) == (normal | UNNotificationPresentationOptionBadge), "foreign original options");
        UNMutableNotificationContent *foreign = [UNMutableNotificationContent new];
        foreign.userInfo = @{NWNotificationOwnerKey: first.notificationNonce, NWNotificationOriginKey: NSUUID.UUID.UUIDString};
        check(![broker owns:foreign], "wrong process marker remains foreign");
        foreign.userInfo = @{NWNotificationOwnerKey: first.notificationNonce, NWNotificationOriginKey: @1};
        check(![broker owns:foreign], "invalid process marker remains foreign");
        nw_notification_detach(first);
        check(fake.delegate == broker && [broker owns:owned.request.content], "first release preserves second and original policy");
        check(present(broker, center, owned) == normal, "disposed issuer retains queued banner policy");
        check(present(broker, center, ownedSilent) == 0, "disposed issuer retains queued silent policy");
        check([broker owns:notification(second.notificationNonce, 0).request.content], "second remains live");
        nw_notification_detach(second);
        check(!fake.delegate && !nwNotificationDelegate, "last release restores nil");

        NWTestPrevious *previous = [NWTestPrevious new]; fake.delegate = previous;
        first = [NWServices new]; check(nw_notification_attach(first, center), "previous delegate attach");
        check(present(nwNotificationDelegate, center, notification(nil, 0)) == UNNotificationPresentationOptionBadge && previous.calls == 1, "foreign forward");
        nw_notification_detach(first); check(fake.delegate == previous, "restore exact previous delegate");
        NWTestEmptyDelegate *empty = [NWTestEmptyDelegate new]; fake.delegate = empty;
        first = [NWServices new]; check(nw_notification_attach(first, center), "empty delegate attach");
        check(present(nwNotificationDelegate, center, notification(nil, 0)) == 0, "previous missing method preserves silence");
        fake.delegate = previous;
        second = [NWServices new]; check(!nw_notification_attach(second, center), "external replacement fails closed");
        nw_notification_detach(first); nw_notification_detach(second);
        check(fake.delegate == previous && !nwNotificationDelegate, "release never overwrites external replacement");
        nw_notification_detach([NWServices new]);

        NSURL *resources = NSBundle.mainBundle.resourceURL;
        check(resources != nil, "fixture bundle resources");
        check([wave(1) writeToURL:[resources URLByAppendingPathComponent:@"short.wav"] atomically:YES], "write short synthetic sound");
        check([wave(30) writeToURL:[resources URLByAppendingPathComponent:@"long.wav"] atomically:YES], "write long synthetic sound");
        check([[NSData dataWithBytes:"invalid" length:7] writeToURL:[resources URLByAppendingPathComponent:@"invalid.wav"] atomically:YES], "write invalid synthetic sound");
        check(nw_notification_named_sound(@"short.wav"), "valid bundled PCM sound");
        check(!nw_notification_named_sound(@"long.wav"), "reject 30 second sound");
        check(!nw_notification_named_sound(@"invalid.wav") && !nw_notification_named_sound(@"missing.wav"), "reject malformed and missing sounds");
        check(!nw_notification_named_sound(@"../short.wav") && !nw_notification_named_sound(@"short.mp3"), "reject paths and unsupported formats");
        NSURL *outside = [resources.URLByDeletingLastPathComponent URLByAppendingPathComponent:@"outside.wav"];
        check([wave(1) writeToURL:outside atomically:YES], "write owned outside resource");
        check([NSFileManager.defaultManager createSymbolicLinkAtURL:[resources URLByAppendingPathComponent:@"linked.wav"] withDestinationURL:outside error:nil], "write owned resource link");
        check(!nw_notification_named_sound(@"linked.wav"), "reject outside resource symlink");
        int status = 0;
        check(nw_notification_content("Title", "Body", 0, "", 0, &status).sound != nil && status == 1, "prepared default sound");
        check(nw_notification_content("Title", "Body", 1, "", 0, &status).sound == nil && status == 1, "prepared silent sound");
        check(nw_notification_content("Title", "Body", 2, "short.wav", 1, &status).sound != nil && status == 1, "prepared named sound");
        check(!nw_notification_content("Title", "Body", 2, "long.wav", 0, &status) && status == -1, "prepare rejects long sound");
        check(!nw_notification_content("Title", "Body", 3, "", 0, &status) && status == 0, "prepare rejects invalid mode");
        puts("PASS native notification ownership, presentation and synthetic sound validation");
    }
    return 0;
}
