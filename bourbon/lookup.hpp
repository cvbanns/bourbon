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

struct Record {
    uint64_t key;
    uint64_t sequence;
    std::optional<uint64_t> value_pointer; // Empty represents a tombstone.
};

enum class LookupKind { missing, deleted, found };

struct Lookup {
    LookupKind kind;
    uint64_t pointer = 0;
    bool operator==(const Lookup& other) const {
        return kind == other.kind && pointer == other.pointer;
    }
};

class Table {
    std::vector<Record> records_;
    std::optional<Model> model_;

    Lookup search(uint64_t key, uint64_t snapshot, size_t begin, size_t end) const {
        const auto limit = records_.begin() + end;
        auto it = std::lower_bound(records_.begin() + begin, limit, key,
            [](const Record& record, uint64_t key) { return record.key < key; });
        for (; it != limit && it->key == key; ++it) {
            if (it->sequence > snapshot) continue;
            if (!it->value_pointer) return {LookupKind::deleted};
            return {LookupKind::found, *it->value_pointer};
        }
        return {LookupKind::missing};
    }

public:
    Table(std::vector<Record> records, size_t error)
        : records_(std::move(records)) {
        std::vector<uint64_t> keys;
        keys.reserve(records_.size());
        for (size_t i = 0; i < records_.size(); ++i) {
            const auto& record = records_[i];
            if (i > 0) {
                const auto& prev = records_[i - 1];
                if (prev.key > record.key ||
                    (prev.key == record.key && prev.sequence <= record.sequence)) {
                    throw std::invalid_argument("records must follow internal-key order");
                }
            }
            keys.push_back(record.key);
        }
        model_ = Model::train(keys, error);
    }

    bool learned() const { return model_.has_value(); }

    Lookup get(uint64_t key, uint64_t snapshot, bool use_model) const {
        if (use_model && model_) {
            const auto [begin, end] = model_->window(key);
            const auto result = search(key, snapshot, begin, end);
            if (result.kind != LookupKind::missing) return result;
        }
        return search(key, snapshot, 0, records_.size());
    }
};

} // namespace bourbon

