#include "capture_crop.h"
#include <iostream>

int main() {
    using namespace hmcp::gpu;
    int failures = 0;
    auto check = [&](bool ok) { if (!ok) ++failures; };
    auto rejects = [&](auto action) {
        try { action(); ++failures; } catch (const std::invalid_argument&) {}
    };
    const Rect frame{-1920, 40, -640, 840};
    const Rect pane{-1900, 100, -1300, 600};
    check(crop(frame, pane) == Rect{20, 60, 620, 560});
    check(resolve_frame(1280, 800, {{-1928, 32, -632, 848}, frame}) == frame);
    check(pool_size(0, 0, {{-1928, 32, -632, 848}, frame}) == Size{1296, 816});
    check(pool_size(1280, 800, {frame}) == Size{1280, 800});
    rejects([&] { (void)pool_size(0, 0, {}); });
    rejects([&] { (void)pool_size(100000, 100000, {frame}); });
    rejects([&] { (void)resolve_frame(1279, 800, {frame}); });
    rejects([&] { (void)resolve_frame(1280, 800, {frame, {0, 0, 1280, 800}}); });
    rejects([&] { (void)crop(frame, {-2000, 100, -1300, 600}); });
    rejects([&] { (void)crop(frame, {-1900, 100, -1890, 600}); });
    rejects([&] { (void)crop({0, 0, 16384, 16384}, {0, 0, 16384, 16384}); });
    std::cout << "WGC crop tests: " << (failures ? "FAILED" : "passed") << '\n';
    return failures ? 1 : 0;
}
