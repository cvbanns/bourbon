#pragma once

#include <chrono>
#include <cmath>
#include <optional>

namespace bourbon {

struct LookupCost {
    double positive_ns;
    double negative_ns;
};

struct LevelHistory {
    LookupCost modeled;
    double positive_count;
    double negative_count;
    double mean_file_bytes;
};

struct Admission {
    bool train;
    std::optional<double> net_savings_ns;
};

// An absent estimate uses the bootstrap policy after the eligibility wait.
inline Admission admit(std::chrono::milliseconds age, std::chrono::milliseconds wait,
                       std::optional<LookupCost> observed_baseline,
                       std::optional<LevelHistory> history, double file_bytes,
                       double training_ns) {
    if (age < wait) return {false, std::nullopt};
    if (!observed_baseline || !history || history->mean_file_bytes <= 0) {
        return {true, std::nullopt};
    }

    const double scale = file_bytes / history->mean_file_bytes;
    const double positive = (observed_baseline->positive_ns - history->modeled.positive_ns)
        * history->positive_count;
    const double negative = (observed_baseline->negative_ns - history->modeled.negative_ns)
        * history->negative_count;
    const double net = scale * (positive + negative) - training_ns;
    if (!std::isfinite(net)) return {false, std::nullopt};
    return {net > 0, net};
}

} // namespace bourbon
