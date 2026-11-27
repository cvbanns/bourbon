#pragma once

#include <algorithm>
#include <cmath>
#include <cstdint>
#include <iterator>
#include <limits>
#include <optional>
#include <stdexcept>
#include <utility>
#include <vector>

namespace bourbon {

class Model {
    struct Segment {
        uint64_t first;
        size_t ordinal;
        long double slope;
    };
    std::vector<Segment> segments_;
    size_t count_;
    size_t error_;

    Model(size_t count, size_t error) : count_(count), error_(error) {}

public:
    static std::optional<Model> train(const std::vector<uint64_t>& keys, size_t error) {
        if (keys.empty()) return std::nullopt;
        Model model(keys.size(), error);
        const auto infinity = std::numeric_limits<long double>::infinity();
        size_t start = 0;
        long double low = 0;
        long double high = infinity;
        const auto finish = [&] {
            const auto slope = std::isfinite(high) ? low + (high - low) / 2 : 0;
            model.segments_.push_back({keys[start], start, slope});
        };

        for (size_t i = 1; i < keys.size(); ++i) {
            if (keys[i] <= keys[i - 1]) return std::nullopt;
            const auto dx = static_cast<long double>(keys[i] - keys[start]);
            const auto dy = static_cast<long double>(i - start);
            const auto next_low = std::max(low, (dy - error) / dx);
            const auto next_high = std::min(high, (dy + error) / dx);
            if (next_low > next_high) {
                finish();
                start = i;
                low = 0;
                high = infinity;
            } else {
                low = next_low;
                high = next_high;
            }
        }
        finish();

        for (size_t i = 0; i < keys.size(); ++i) {
            const auto [begin, end] = model.window(keys[i]);
            if (i < begin || i >= end) return std::nullopt;
        }
        return model;
    }

    std::pair<size_t, size_t> window(uint64_t key) const {
        auto next = std::upper_bound(segments_.begin(), segments_.end(), key,
            [](uint64_t key, const Segment& segment) { return key < segment.first; });
        const auto& segment = next == segments_.begin() ? *next : *std::prev(next);
        long double estimate = static_cast<long double>(segment.ordinal);
        if (key >= segment.first) estimate += segment.slope * (key - segment.first);
        const auto last = count_ - 1;
        const auto pos = estimate >= static_cast<long double>(last)
            ? last : static_cast<size_t>(std::round(estimate));
        return {pos - std::min(pos, error_), pos + std::min(last - pos, error_) + 1};
    }
};

} // namespace bourbon
