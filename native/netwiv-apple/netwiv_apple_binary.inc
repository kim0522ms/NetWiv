/* Included after NWWindow's declaration. This owns WebKit transport objects,
   never endpoint policy, producer requests, or Core consumption credits. */
typedef void (^NWBinaryReplyBlock)(id, NSString *);
static NSInteger binary_default_port(NSString *scheme) {
    if (!scheme) return 0;
    if ([scheme caseInsensitiveCompare:@"https"] == NSOrderedSame) return 443;
    if ([scheme caseInsensitiveCompare:@"http"] == NSOrderedSame) return 80;
    return 0;
}
static NSInteger binary_url_port(NSURL *url) {
    // An explicit :0 is not an omitted port. WKSecurityOrigin's zero value
    // normalizes to the protocol default separately and therefore fails closed.
    return url.port ? url.port.integerValue : binary_default_port(url.scheme);
}
@interface NWBinaryReply : NSObject
@property(nonatomic, copy) NWBinaryReplyBlock block;
- (void)finish:(id)value error:(NSString *)error;
@end
@implementation NWBinaryReply
- (void)finish:(id)value error:(NSString *)error {
    NWBinaryReplyBlock block = self.block; self.block = nil;
    if (block) block(value, error);
}
@end

@interface NWBinaryPull : NSObject
@property(nonatomic, copy) NSString *ticket;
@property(nonatomic, strong) NWBinaryReply *reply;
@end
@implementation NWBinaryPull
@end

@interface NWBinaryFrame : NSObject
@property(nonatomic, assign) uint64_t operation;
@property(nonatomic, copy) NSString *request;
@property(nonatomic, copy) NSString *sequence;
@property(nonatomic, copy) NSString *acknowledgment;
@property(nonatomic, strong) NSData *data;
@property(nonatomic, assign) BOOL published;
@end
@implementation NWBinaryFrame
@end

@interface NWBinarySink : NSObject <WKScriptMessageHandlerWithReply>
@property(nonatomic, weak) NWWindow *owner;
@property(nonatomic, copy) NSString *nonce;
@property(nonatomic, copy) NSString *epoch;
@property(nonatomic, copy) NSString *capability;
@property(nonatomic, copy) NSString *challenge;
@property(nonatomic, assign) BOOL handshaken;
@property(nonatomic, strong) NSURL *source;
@property(nonatomic, strong) NSArray<NWBinaryPull *> *pulls;
@property(nonatomic, strong) NSMutableDictionary<NSNumber *, NWBinaryFrame *> *frames;
- (instancetype)initWithOwner:(NWWindow *)owner;
- (void)clear;
- (void)publish:(NSUInteger)slot;
- (void)complete:(NSNumber *)slot status:(int)status;
@end

@implementation NWBinarySink
- (instancetype)initWithOwner:(NWWindow *)owner {
    if ((self = [super init])) {
        _owner = owner; _pulls = @[[NWBinaryPull new], [NWBinaryPull new]];
        _frames = [NSMutableDictionary new];
    }
    return self;
}
- (void)complete:(NSNumber *)slot status:(int)status {
    NWBinaryFrame *frame = self.frames[slot];
    if (!frame) return;
    [self.frames removeObjectForKey:slot];
    frame.data = nil; frame.acknowledgment = nil;
    [self.owner emit:NW_BINARY_RESULT value:NULL source:NULL mainFrame:status task:(void *)(uintptr_t)frame.operation];
}
- (void)clear {
    self.nonce = nil; self.epoch = nil; self.capability = nil; self.challenge = nil; self.handshaken = NO; self.source = nil;
    for (NWBinaryPull *pull in self.pulls) {
        NWBinaryReply *reply = pull.reply; pull.reply = nil; pull.ticket = nil;
        @try { [reply finish:nil error:@"The document transport is closed."]; }
        @catch (NSException *exception) { (void)exception; }
    }
    for (NSNumber *slot in self.frames.allKeys) {
        @try { [self complete:slot status:1]; } @catch (NSException *exception) { (void)exception; }
    }
}
- (void)publish:(NSUInteger)slot {
    NWBinaryFrame *frame = self.frames[@(slot)]; NWBinaryPull *pull = self.pulls[slot];
    if (!frame || frame.published || !pull.reply || !self.epoch) return;
    NWBinaryReply *reply = pull.reply;
    @try {
        NSString *ticket = NSUUID.UUID.UUIDString;
        NSString *acknowledgment = NSUUID.UUID.UUIDString;
        NSDictionary *payload = @{@"type":@"stream-item", @"version":@1,
            @"epoch":self.epoch, @"id":frame.request, @"sequence":frame.sequence,
            @"encoding":@"base64", @"data":[frame.data base64EncodedStringWithOptions:0]};
        NSData *json = [NSJSONSerialization dataWithJSONObject:@{@"slot":@(slot), @"ticket":ticket,
            @"ack":acknowledgment, @"payload":payload} options:0 error:nil];
        NSString *wire = [[NSString alloc] initWithData:json encoding:NSUTF8StringEncoding];
        if (!wire) @throw [NSException exceptionWithName:NSInternalInconsistencyException reason:@"Invalid binary frame." userInfo:nil];
        pull.reply = nil; pull.ticket = ticket;
        frame.published = YES; frame.acknowledgment = acknowledgment;
        /* WebKit consumes the copied reply block now. Its guest Promise is not
           a native callback root. The independent received ACK owns the slot. */
        [reply finish:wire error:nil];
    } @catch (NSException *exception) {
        (void)exception; pull.reply = nil;
        [reply finish:nil error:@"The native binary reply failed."];
        [self complete:@(slot) status:2];
    }
}
- (void)userContentController:(WKUserContentController *)controller didReceiveScriptMessage:(WKScriptMessage *)message
    replyHandler:(NWBinaryReplyBlock)block {
    (void)controller;
    @autoreleasepool {
        NWBinaryReply *reply = [NWBinaryReply new]; reply.block = block;
        @try {
            NWWindow *owner = self.owner;
            WKSecurityOrigin *origin = message.frameInfo.securityOrigin;
            NSURL *source = message.frameInfo.request.URL;
            BOOL sameOrigin = [origin.protocol caseInsensitiveCompare:self.source.scheme ?: @""] == NSOrderedSame
                && [origin.host caseInsensitiveCompare:self.source.host ?: @""] == NSOrderedSame;
            NSInteger expectedPort = binary_url_port(self.source);
            NSInteger actualPort = origin.port;
            if (!actualPort) actualPort = binary_default_port(origin.protocol);
            NSInteger requestPort = binary_url_port(source);
            BOOL frameOrigin = sameOrigin && actualPort == expectedPort && requestPort == expectedPort
                && [source.host caseInsensitiveCompare:self.source.host ?: @""] == NSOrderedSame;
            if (!owner.callback || !owner.webView || !self.epoch || message.webView != owner.webView
                || message.frameInfo.webView != owner.webView || !message.frameInfo.mainFrame || !frameOrigin
                || !source || [source.scheme caseInsensitiveCompare:self.source.scheme ?: @""] != NSOrderedSame) {
                [reply finish:nil error:@"The native document was refused."]; return;
            }
            if (![message.body isKindOfClass:NSString.class] || [(NSString *)message.body length] > 4096) {
                [reply finish:nil error:@"Invalid transport request."]; return;
            }
            NSData *body = [(NSString *)message.body dataUsingEncoding:NSUTF8StringEncoding];
            id parsed = [NSJSONSerialization JSONObjectWithData:body options:0 error:nil];
            if (![parsed isKindOfClass:NSDictionary.class]) { [reply finish:nil error:@"Invalid transport request."]; return; }
            NSDictionary *request = parsed;
            if (![request[@"nonce"] isEqual:self.nonce] || ![request[@"epoch"] isEqual:self.epoch]) {
                [reply finish:nil error:@"The document lease was refused."]; return;
            }
            if ([request[@"op"] isEqual:@"hello"]) {
                if (self.handshaken || ![request[@"challenge"] isEqual:self.challenge]) { [reply finish:nil error:@"The bootstrap challenge was refused."]; return; }
                self.handshaken = YES;
                NSArray *tickets = @[self.pulls[0].ticket ?: (id)NSNull.null, self.pulls[1].ticket ?: (id)NSNull.null];
                NSData *json = [NSJSONSerialization dataWithJSONObject:@{@"capability":self.capability, @"tickets":tickets} options:0 error:nil];
                [reply finish:[[NSString alloc] initWithData:json encoding:NSUTF8StringEncoding] error:nil]; return;
            }
            if (![request[@"capability"] isEqual:self.capability]) { [reply finish:nil error:@"The document lease was refused."]; return; }
            id slotValue = request[@"slot"];
            if (![slotValue isKindOfClass:NSNumber.class] || !([slotValue isEqual:@0] || [slotValue isEqual:@1])) {
                [reply finish:nil error:@"Invalid transport slot."]; return;
            }
            NSUInteger slot = [slotValue unsignedIntegerValue];
            if ([request[@"op"] isEqual:@"pull"]) {
                NWBinaryPull *pull = self.pulls[slot];
                if (pull.reply || !pull.ticket || ![request[@"ticket"] isEqual:pull.ticket]) {
                    [reply finish:nil error:@"The pull ticket was refused."]; return;
                }
                pull.ticket = nil; pull.reply = reply;
                [self publish:slot]; return;
            }
            if ([request[@"op"] isEqual:@"received"]) {
                NWBinaryFrame *frame = self.frames[@(slot)];
                if (frame.published && frame.acknowledgment && [request[@"ack"] isEqual:frame.acknowledgment]) {
                    [self complete:@(slot) status:0];
                    [reply finish:@"received" error:nil]; return;
                }
                /* Late ACKs after request cancellation do not stop this view's
                   other streams and never grant Core consumption credits. */
                [reply finish:nil error:@"The receipt token was refused."]; return;
            }
            [reply finish:nil error:@"Unknown transport request."];
        } @catch (NSException *exception) {
            (void)exception;
            for (NWBinaryPull *pull in self.pulls) if (pull.reply == reply) pull.reply = nil;
            [reply finish:nil error:@"Invalid transport request."];
        }
    }
}
@end

int nw_apple_binary_activate(void *window, const char *nonce, const char *epoch, const char *capability, const char *challenge, const char *source) {
    @autoreleasepool { @try {
        NWWindow *owner = (__bridge NWWindow *)window;
        if (!NSThread.isMainThread || !owner.webView || !nonce || !epoch || !capability || !challenge || !source) return 0;
        NWBinarySink *sink = owner.binary;
        [sink clear]; sink.nonce = @(nonce); sink.epoch = @(epoch); sink.capability = @(capability); sink.challenge = @(challenge); sink.source = [NSURL URLWithString:@(source)];
        if (!sink.source || !sink.nonce.length || !sink.epoch.length || !sink.capability.length || !sink.challenge.length) { [sink clear]; return 0; }
        for (NWBinaryPull *pull in sink.pulls) pull.ticket = NSUUID.UUID.UUIDString;
        NSString *(^quote)(NSString *) = ^NSString *(NSString *value) { return [[NSString alloc] initWithData:[NSJSONSerialization dataWithJSONObject:value options:NSJSONWritingFragmentsAllowed error:nil] encoding:NSUTF8StringEncoding]; };
        NSString *expectedEpoch = sink.epoch;
        __weak NWWindow *weakOwner = owner;
        __weak NWBinarySink *weakSink = sink;
        NSString *script = [NSString stringWithFormat:@"if(this." NW_SCRIPT_PREFIX "DOCUMENT_NONCE__===%@)this." NW_SCRIPT_PREFIX "PREPARE_BINARY__(%@,%@);", quote(sink.nonce), quote(expectedEpoch), quote(sink.challenge)];
        [owner.webView evaluateJavaScript:script completionHandler:^(id result, NSError *error) {
            (void)result;
            NWWindow *liveOwner = weakOwner; NWBinarySink *liveSink = weakSink;
            if (error && liveOwner.callback && liveSink.owner == liveOwner && [liveSink.epoch isEqual:expectedEpoch])
                [liveOwner emit:NW_BINARY_RESULT value:NULL source:NULL mainFrame:2 task:NULL];
        }];
        return 1;
    } @catch (NSException *exception) { (void)exception; return 0; } }
}
int nw_apple_binary_offer(void *window, uint64_t operation, const char *nonce, const char *epoch,
    const uint8_t *request, size_t request_length, int64_t sequence, const uint8_t *bytes, size_t length) {
    @autoreleasepool { @try {
        NWWindow *owner = (__bridge NWWindow *)window; NWBinarySink *sink = owner.binary;
        if (!NSThread.isMainThread || !owner.webView || !operation || sequence < 0 || length > 49152 || request_length > 4096
            || (!bytes && length) || !request || !nonce || !epoch) return 0;
        if (![sink.nonce isEqual:@(nonce)] || ![sink.epoch isEqual:@(epoch)]) return -1;
        for (NWBinaryFrame *active in sink.frames.allValues) if (active.operation == operation) return 0;
        // Receipt can release a frame before its replacement pull reaches us.
        // Use the other already-admitted pull instead of waiting on an empty slot.
        NSUInteger slot = NSNotFound;
        for (NSUInteger candidate = 0; candidate < 2; candidate++) {
            if (!sink.frames[@(candidate)] && sink.pulls[candidate].reply) { slot = candidate; break; }
        }
        if (slot == NSNotFound) slot = sink.frames[@0] ? 1 : 0;
        if (sink.frames[@(slot)]) return 0;
        NSString *identifier = [[NSString alloc] initWithBytes:request length:request_length encoding:NSUTF8StringEncoding];
        if (!identifier) return 0;
        NWBinaryFrame *frame = [NWBinaryFrame new]; frame.operation = operation; frame.request = identifier;
        frame.sequence = [NSString stringWithFormat:@"%lld", (long long)sequence];
        frame.data = [[NSData alloc] initWithBytes:bytes length:length];
        sink.frames[@(slot)] = frame; [sink publish:slot]; return 1;
    } @catch (NSException *exception) { (void)exception; return 0; } }
}
void nw_apple_binary_cancel(void *window, uint64_t operation) {
    @autoreleasepool { @try {
        NWBinarySink *sink = ((__bridge NWWindow *)window).binary;
        for (NSNumber *slot in sink.frames.allKeys) if (sink.frames[slot].operation == operation) [sink complete:slot status:1];
    } @catch (NSException *exception) { (void)exception; } }
}
void nw_apple_binary_clear(void *window) {
    @autoreleasepool { @try { [((__bridge NWWindow *)window).binary clear]; } @catch (NSException *exception) { (void)exception; } }
}
