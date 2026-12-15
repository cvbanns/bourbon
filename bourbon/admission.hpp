#pragma once

#include <chrono>
#include <cmath>
#include <optional>

namespace bourbon {

// Same-level history over a window of retired files. A modeled cost is empty when no retired
// file in the window served a lookup of that kind through a model.
struct LevelHistory {
    std::optional<double> modeled_positive_ns;
    std::optional<double> modeled_negative_ns;
    double positive_count;
    double negative_count;
    double mean_file_bytes;
};

struct Admission {
    bool train;
    std::optional<double> net_savings_ns;
};

// Bourbon's cost-benefit analyzer (OSDI '20, section 4.4), estimated separately for each lookup
// kind. Mirrors Admission.Evaluate in the C# project.
//
// For each kind, the predicted count is the level's mean count per file scaled by candidate
// size over mean file size. A kind with no predicted lookups contributes nothing. A kind with
// predicted lookups contributes count * (baseline - modeled) once both costs have been observed.
// If no kind can be estimated this way, the bootstrap policy trains the file.
inline Admission admit(std::chrono::milliseconds age, std::chrono::milliseconds wait,
                       std::optional<double> baseline_positive_ns,
                       std::optional<double> baseline_negative_ns,
                       std::optional<LevelHistory> history, double file_bytes,
                       double training_ns) {
    if (age < wait) return {false, std::nullopt};
    if (!history || !(history->mean_file_bytes > 0)) return {true, std::nullopt};

    const double scale = file_bytes / history->mean_file_bytes;
    bool estimated = false;
    double benefit = 0;
    const auto add = [&](double count, std::optional<double> baseline,
                         std::optional<double> modeled) {
        if (!(count > 0) || !baseline || !modeled) return;
        benefit += scale * count * (*baseline - *modeled);
        estimated = true;
    };
    add(history->positive_count, baseline_positive_ns, history->modeled_positive_ns);
    add(history->negative_count, baseline_negative_ns, history->modeled_negative_ns);
    if (!estimated) return {true, std::nullopt};

    const double net = benefit - training_ns;
    if (!std::isfinite(net)) return {false, std::nullopt};
    return {net > 0, net};
}

} // namespace bourbon
