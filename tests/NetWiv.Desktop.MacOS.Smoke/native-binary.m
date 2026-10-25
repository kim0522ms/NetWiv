#import "../../native/netwiv-apple/netwiv_apple.m"
#include <assert.h>

static int terminals;
static void completed(void *context, int event, const char *value, const char *source, int status, void *task) {
    (void)context; (void)value; (void)source;
    if (event == NW_BINARY_RESULT) { assert(status == 1 && task); terminals++; }
}

int main(void) {
    @autoreleasepool {
        [NSApplication sharedApplication];
        assert(nw_apple_abi_version() == 7);
        assert(binary_url_port([NSURL URLWithString:@"https://app/"]) == 443);
        assert(binary_url_port([NSURL URLWithString:@"https://app:0/"]) == 0);
        assert(binary_url_port([NSURL URLWithString:@"https://app:8443/"]) == 8443);
        assert(binary_url_port([NSURL URLWithString:@"http://app/"]) == 80);
        assert(binary_url_port([NSURL URLWithString:@"netwiv://app/"]) == 0);
        NWWindow *owner = [NWWindow new];
        owner.callback = completed; owner.context = (void *)1;
        NWBinarySink *sink = [[NWBinarySink alloc] initWithOwner:owner]; owner.binary = sink;
        sink.nonce = @"nonce"; sink.epoch = @"epoch"; sink.capability = @"transport-only";
        __block int replies = 0;
        for (NSUInteger index = 0; index < 2; index++) {
            NWBinaryReply *reply = [NWBinaryReply new];
            reply.block = ^(id value, NSString *error) {
                assert(!value && error); replies++;
                if (index == 0) @throw [NSException exceptionWithName:@"SyntheticReplyFailure" reason:nil userInfo:nil];
            };
            sink.pulls[index].reply = reply; sink.pulls[index].ticket = @"ticket";
            NWBinaryFrame *frame = [NWBinaryFrame new]; frame.operation = index + 1;
            frame.data = [NSData dataWithBytes:"synthetic" length:9]; frame.acknowledgment = @"ack";
            sink.frames[@(index)] = frame;
        }
        assert(release_window(owner));
        assert(!owner.callback && !owner.context && !owner.binary && !owner.window && !owner.webView);
        assert(replies == 2 && terminals == 2 && sink.frames.count == 0 && !sink.epoch);
        for (NWBinaryPull *pull in sink.pulls) assert(!pull.reply && !pull.ticket);
        [sink clear]; assert(replies == 2 && terminals == 2);

        void *native = nw_apple_window_create("Owned binary bounds", 120, 100, 0, "void 0", NULL, NULL, NULL);
        assert(native);
        owner = (__bridge NWWindow *)native; sink = owner.binary;
        sink.nonce = @"n"; sink.epoch = @"e";
        const uint8_t identifier[] = {'a', 0, '"', '\\', 0xe9, 0x9f, 0x93};
        const uint8_t bytes[] = {0, 255, 17};
        assert(nw_apple_binary_offer(native, 1, "n", "e", identifier, sizeof(identifier), INT64_MAX, bytes, sizeof(bytes)) == 1);
        NWBinaryFrame *frame = sink.frames[@0];
        assert([frame.sequence isEqualToString:@"9223372036854775807"]);
        assert([[frame.request dataUsingEncoding:NSUTF8StringEncoding] isEqualToData:[NSData dataWithBytes:identifier length:sizeof(identifier)]]);
        assert([frame.data isEqualToData:[NSData dataWithBytes:bytes length:sizeof(bytes)]]);
        assert(nw_apple_binary_offer(native, 2, "n", "e", identifier, sizeof(identifier), 0, NULL, 0) == 1);
        assert(nw_apple_binary_offer(native, 3, "n", "e", identifier, sizeof(identifier), 0, bytes, sizeof(bytes)) == 0);
        assert(sink.frames.count == 2);
        assert(nw_apple_binary_offer(native, 4, "old", "e", identifier, sizeof(identifier), 0, bytes, sizeof(bytes)) == -1);
        nw_apple_binary_cancel(native, 1); assert(sink.frames.count == 1);
        nw_apple_binary_clear(native); assert(sink.frames.count == 0);
        assert(nw_apple_window_release(native));
        puts("PASS: throwing reply teardown, exact native ownership, two-copy bound, stale lease and UTF8/decimal frame identity");
    }
    return 0;
}
