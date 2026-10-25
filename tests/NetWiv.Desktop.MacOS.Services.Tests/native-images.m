#import "../../native/netwiv-apple/netwiv_apple_services.m"
#include <assert.h>

static void check_layout(NSInteger colors, BOOL alpha, BOOL first) {
    NSInteger samples = colors + (alpha ? 1 : 0), stride = 2 * samples + 4;
    NSBitmapFormat format = NSBitmapFormatAlphaNonpremultiplied | (first ? NSBitmapFormatAlphaFirst : 0);
    NSBitmapImageRep *image = [[NSBitmapImageRep alloc] initWithBitmapDataPlanes:NULL pixelsWide:2 pixelsHigh:2
        bitsPerSample:8 samplesPerPixel:samples hasAlpha:alpha isPlanar:NO
        colorSpaceName:colors == 1 ? NSCalibratedWhiteColorSpace : NSCalibratedRGBColorSpace
        bitmapFormat:format bytesPerRow:stride bitsPerPixel:samples * 8];
    assert(image);
    memset(image.bitmapData, 0xEE, (size_t)image.bytesPerPlane);
    const NSUInteger pixels[4][4] = {{17,34,51,255},{10,20,30,128},{63,127,191,0},{4,5,6,1}};
    uint8_t expected[16], actual[16];
    for (NSUInteger index = 0; index < 4; index++) {
        NSUInteger sample[4] = {0};
        for (NSInteger color = 0; color < colors; color++) sample[(first ? 1 : 0) + color] = pixels[index][color];
        if (alpha) sample[first ? 0 : samples - 1] = pixels[index][3];
        [image setPixel:sample atX:index % 2 y:index / 2];
        NSUInteger read[4] = {0}; [image getPixel:read atX:index % 2 y:index / 2];
        for (NSUInteger color = 0; color < 3; color++) expected[index * 4 + color] = (uint8_t)read[(first ? 1 : 0) + (colors == 1 ? 0 : color)];
        expected[index * 4 + 3] = alpha ? (uint8_t)read[first ? 0 : samples - 1] : 255;
    }
    assert(copy_bitmap_rgba8(image, actual));
    assert(!memcmp(actual, expected, sizeof(actual)));
    for (NSInteger row = 0; row < 2; row++)
        for (NSInteger padding = samples * 2; padding < stride; padding++) assert(image.bitmapData[row * stride + padding] == 0xEE);
}

int main(void) { @autoreleasepool {
    for (NSInteger colors = 1; colors <= 3; colors += 2) {
        check_layout(colors, NO, NO);
        check_layout(colors, YES, NO);
        check_layout(colors, YES, YES);
    }
    NSBitmapImageRep *wide = [[NSBitmapImageRep alloc] initWithBitmapDataPlanes:NULL pixelsWide:1 pixelsHigh:1
        bitsPerSample:16 samplesPerPixel:4 hasAlpha:YES isPlanar:NO colorSpaceName:NSCalibratedRGBColorSpace
        bitmapFormat:NSBitmapFormatAlphaNonpremultiplied bytesPerRow:8 bitsPerPixel:64];
    uint8_t output[4] = {0xEE,0xEE,0xEE,0xEE};
    assert(wide && !copy_bitmap_rgba8(wide, output) && output[0] == 0xEE);
    NSBitmapImageRep *premultiplied = [[NSBitmapImageRep alloc] initWithBitmapDataPlanes:NULL pixelsWide:1 pixelsHigh:1
        bitsPerSample:8 samplesPerPixel:4 hasAlpha:YES isPlanar:NO colorSpaceName:NSCalibratedRGBColorSpace
        bitmapFormat:0 bytesPerRow:4 bitsPerPixel:32];
    assert(premultiplied && !copy_bitmap_rgba8(premultiplied, output) && output[0] == 0xEE);
    NSBitmapImageRep *planar = [[NSBitmapImageRep alloc] initWithBitmapDataPlanes:NULL pixelsWide:1 pixelsHigh:1
        bitsPerSample:8 samplesPerPixel:4 hasAlpha:YES isPlanar:YES colorSpaceName:NSCalibratedRGBColorSpace
        bitmapFormat:NSBitmapFormatAlphaNonpremultiplied bytesPerRow:1 bitsPerPixel:8];
    assert(planar && !copy_bitmap_rgba8(planar, output) && output[0] == 0xEE);
    NSBitmapImageRep *paddedPixel = [[NSBitmapImageRep alloc] initWithBitmapDataPlanes:NULL pixelsWide:1 pixelsHigh:1
        bitsPerSample:8 samplesPerPixel:3 hasAlpha:NO isPlanar:NO colorSpaceName:NSCalibratedRGBColorSpace
        bitmapFormat:0 bytesPerRow:4 bitsPerPixel:32];
    assert(paddedPixel && !copy_bitmap_rgba8(paddedPixel, output) && output[0] == 0xEE);
    puts("PASS: native padded RGB/gray/alpha-first/alpha-last rows match numeric samples, transparent RGB and low alpha; unsupported layouts fall back");
} return 0; }
