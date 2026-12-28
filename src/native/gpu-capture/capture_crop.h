#pragma once
#include <cstdint>
#include <algorithm>
#include <stdexcept>
#include <vector>

namespace hmcp::gpu {
struct Rect {
    std::int32_t left{}, top{}, right{}, bottom{};
    bool operator==(const Rect&) const = default;
    std::int64_t width() const { return std::int64_t(right) - left; }
    std::int64_t height() const { return std::int64_t(bottom) - top; }
};

struct Size {
    std::int32_t width{}, height{};
    bool operator==(const Size&) const = default;
};

// Pool allocation may be seeded from measured HWND bounds if WGC has not published an item size yet.
// This does not authorize a crop: only a later real frame ContentSize can resolve the captured origin.
inline Size pool_size(int itemWidth, int itemHeight, const std::vector<Rect>& candidates) {
    auto valid = [](std::int64_t width, std::int64_t height) {
        return width > 0 && height > 0 && width <= 16384 && height <= 16384 && width * height <= 34'000'000;
    };
    if (itemWidth > 0 && itemHeight > 0) {
        if (!valid(itemWidth, itemHeight)) throw std::invalid_argument("WGC item size exceeds the frame allocation limit.");
        return {itemWidth, itemHeight};
    }
    if (itemWidth < 0 || itemHeight < 0) throw std::invalid_argument("WGC reported a negative item size.");
    std::int64_t width = 0, height = 0;
    for (const auto& candidate : candidates) {
        if (!valid(candidate.width(), candidate.height())) continue;
        width = (std::max)(width, candidate.width());
        height = (std::max)(height, candidate.height());
    }
    if (!valid(width, height)) throw std::invalid_argument("WGC item size is empty and no bounded HWND size is available for frame-pool initialization.");
    return {static_cast<std::int32_t>(width), static_cast<std::int32_t>(height)};
}

inline Rect resolve_frame(int width, int height, const std::vector<Rect>& candidates) {
    if (width <= 0 || height <= 0 || std::int64_t(width) * height > 34'000'000)
        throw std::invalid_argument("GPU window frame is empty or exceeds the pixel limit.");
    bool found = false;
    Rect result{};
    for (const auto& candidate : candidates) {
        if (candidate.width() != width || candidate.height() != height) continue;
        if (found && result != candidate)
            throw std::invalid_argument("GPU window origin is ambiguous; viewport crop refused.");
        result = candidate;
        found = true;
    }
    if (!found) throw std::invalid_argument("WGC content dimensions do not match the HWND frame; viewport crop refused.");
    return result;
}

inline Rect crop(const Rect& frame, const Rect& pane) {
    if (pane.width() < 16 || pane.height() < 40 || pane.width() > 16384 || pane.height() > 16384 ||
        pane.width() * pane.height() > 16'777'216 || pane.left < frame.left || pane.top < frame.top ||
        pane.right > frame.right || pane.bottom > frame.bottom)
        throw std::invalid_argument("Selected 3D pane is outside the captured HWND or exceeds the pixel limit.");
    return {pane.left - frame.left, pane.top - frame.top, pane.right - frame.left, pane.bottom - frame.top};
}
}
