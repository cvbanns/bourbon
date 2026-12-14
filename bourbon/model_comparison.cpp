// Independent C++17 comparison of Greedy-PLR, recursive PGM-index, and RadixSpline
// on sorted 64-bit integer key arrays (Bourbon Canonical Roadmap §6).
#include <algorithm>
#include <cassert>
#include <chrono>
#include <cmath>
#include <cstdint>
#include <cstdlib>
#include <iomanip>
#include <iostream>
#include <limits>
#include <random>
#include <string>
#include <vector>

namespace {

using Clock = std::chrono::steady_clock;

struct Point {
    double x;
    double y;
};

struct Segment {
    uint64_t key;
    double slope;
    double intercept;
    uint32_t end_pos;

    size_t predict(uint64_t k, size_t n) const {
        double dx = (k >= key) ? static_cast<double>(k - key) : -static_cast<double>(key - k);
        double raw = slope * dx + intercept;
        if (!(raw > 0.0)) return 0;
        size_t cap = std::min(n, static_cast<size_t>(end_pos));
        if (raw >= static_cast<double>(cap)) return cap;
        return static_cast<size_t>(raw);
    }
};

inline size_t bounded_lower_bound(const std::vector<uint64_t>& keys, uint64_t key, size_t approx, size_t eps) {
    const size_t n = keys.size();
    const size_t lo = approx > eps ? approx - eps : 0;
    const size_t hi = std::min(n, approx + eps + 2);
    auto it = std::lower_bound(keys.begin() + static_cast<std::ptrdiff_t>(lo),
                               keys.begin() + static_cast<std::ptrdiff_t>(hi), key);
    return static_cast<size_t>(it - keys.begin());
}

// ---------------------------------------------------------------------------
// 1. Greedy-PLR (Bourbon OSDI '20 corridor algorithm)
// ---------------------------------------------------------------------------
class GreedyPLRIndex {
public:
    size_t eps_ = 8;
    size_t n_ = 0;
    std::vector<Segment> segs_;

    void build(const std::vector<uint64_t>& keys, size_t eps) {
        eps_ = eps;
        n_ = keys.size();
        segs_.clear();
        if (n_ == 0) return;

        const double e = static_cast<double>(eps);
        size_t i = 0;
        while (i < n_) {
            uint64_t origin_k = keys[i];
            double origin_y = static_cast<double>(i);
            if (i + 1 >= n_) {
                segs_.push_back(Segment{origin_k, 0.0, origin_y, static_cast<uint32_t>(n_)});
                break;
            }
            double lo_slope = -std::numeric_limits<double>::infinity();
            double hi_slope = std::numeric_limits<double>::infinity();
            size_t j = i + 1;
            while (j < n_) {
                double dx = static_cast<double>(keys[j] - origin_k);
                double dy = static_cast<double>(j) - origin_y;
                double cand_lo = (dy - e) / dx;
                double cand_hi = (dy + e) / dx;
                double next_lo = std::max(lo_slope, cand_lo);
                double next_hi = std::min(hi_slope, cand_hi);
                if (next_lo > next_hi) break;
                lo_slope = next_lo;
                hi_slope = next_hi;
                ++j;
            }
            double slope = (j == i + 1) ? 0.0 : 0.5 * (lo_slope + hi_slope);
            segs_.push_back(Segment{origin_k, slope, origin_y, static_cast<uint32_t>(j)});
            i = j;
        }
    }

    size_t lower_bound(const std::vector<uint64_t>& keys, uint64_t key) const {
        if (n_ == 0) return 0;
        if (key <= keys.front()) return 0;
        if (key > keys.back()) return n_;
        auto it = std::upper_bound(segs_.begin(), segs_.end(), key,
                                   [](uint64_t k, const Segment& s) { return k < s.key; });
        const Segment& seg = (it == segs_.begin()) ? segs_.front() : *(it - 1);
        size_t approx = seg.predict(key, n_);
        // Account for floating-point rounding by +1 slack in bounded_lower_bound.
        return bounded_lower_bound(keys, key, approx, eps_ + 1);
    }

    size_t metadata_bytes() const { return segs_.size() * sizeof(Segment); }
    size_t unit_count() const { return segs_.size(); }
    size_t levels() const { return 1; }
};

// ---------------------------------------------------------------------------
// 2. Recursive Optimal PLA / PGM-index (Ferragina & Vinciguerra VLDB '20)
// ---------------------------------------------------------------------------
class PGMIndex {
public:
    size_t eps_ = 8;
    size_t eps_rec_ = 8;
    size_t n_ = 0;
    std::vector<std::vector<Segment>> levels_;

    static std::vector<Segment> build_optimal_level(const std::vector<uint64_t>& keys, size_t eps) {
        std::vector<Segment> segs;
        const size_t n = keys.size();
        if (n == 0) return segs;
        const double e = static_cast<double>(eps);

        // Exact O(N) optimal piecewise linear approximation (O'Rourke / PGM convex-hull shrinking cone).
        std::vector<Point> lower_hull, upper_hull;
        size_t seg_start = 0;
        size_t i = 0;

        auto cross = [](const Point& o, const Point& a, const Point& b) {
            return (a.x - o.x) * (b.y - o.y) - (a.y - o.y) * (b.x - o.x);
        };

        while (i < n) {
            seg_start = i;
            uint64_t origin_k = keys[seg_start];
            lower_hull.clear();
            upper_hull.clear();
            Point rect[4];  // [0]=lower_start, [1]=upper_end, [2]=upper_start, [3]=lower_end
            bool have_cone = false;
            size_t j = seg_start;

            for (; j < n; ++j) {
                double x = static_cast<double>(keys[j] - origin_k);
                double y = static_cast<double>(j);
                Point p_lo{x, y - e};
                Point p_hi{x, y + e};

                if (j == seg_start) {
                    lower_hull.push_back(p_lo);
                    upper_hull.push_back(p_hi);
                    continue;
                }
                if (!have_cone) {
                    rect[0] = lower_hull[0];
                    rect[1] = p_hi;
                    rect[2] = upper_hull[0];
                    rect[3] = p_lo;
                    lower_hull.push_back(p_lo);
                    upper_hull.push_back(p_hi);
                    have_cone = true;
                    continue;
                }

                // Check if new vertical interval [p_lo, p_hi] intersects current cone.
                double min_slope = (rect[3].y - rect[2].y) / (rect[3].x - rect[2].x);
                double max_slope = (rect[1].y - rect[0].y) / (rect[1].x - rect[0].x);
                double y_min_at_x = rect[2].y + min_slope * (x - rect[2].x);
                double y_max_at_x = rect[0].y + max_slope * (x - rect[0].x);
                if (p_hi.y < y_min_at_x || p_lo.y > y_max_at_x) {
                    break;
                }

                bool tighten_lo = (p_lo.y > y_min_at_x);
                bool tighten_hi = (p_hi.y < y_max_at_x);

                if (tighten_lo) {
                    size_t k = 0;
                    while (k + 1 < upper_hull.size() && upper_hull[k + 1].x < p_lo.x &&
                           cross(upper_hull[k], upper_hull[k + 1], p_lo) >= 0) {
                        ++k;
                    }
                    upper_hull.erase(upper_hull.begin(), upper_hull.begin() + static_cast<std::ptrdiff_t>(k));
                    rect[2] = upper_hull.front();
                    rect[3] = p_lo;
                }
                if (tighten_hi) {
                    size_t k = 0;
                    while (k + 1 < lower_hull.size() && lower_hull[k + 1].x < p_hi.x &&
                           cross(lower_hull[k], lower_hull[k + 1], p_hi) <= 0) {
                        ++k;
                    }
                    lower_hull.erase(lower_hull.begin(), lower_hull.begin() + static_cast<std::ptrdiff_t>(k));
                    rect[0] = lower_hull.front();
                    rect[1] = p_hi;
                }
                // Lower boundary (floor) needs upper convex hull (pinches upward): pop right/left turns with cross >= 0.
                while (lower_hull.size() >= 2 && cross(lower_hull[lower_hull.size() - 2], lower_hull.back(), p_lo) >= 0) {
                    lower_hull.pop_back();
                }
                lower_hull.push_back(p_lo);
                // Upper boundary (ceiling) needs lower convex hull (pinches downward): pop turns with cross <= 0.
                while (upper_hull.size() >= 2 && cross(upper_hull[upper_hull.size() - 2], upper_hull.back(), p_hi) <= 0) {
                    upper_hull.pop_back();
                }
                upper_hull.push_back(p_hi);
            }

            if (!have_cone) {
                segs.push_back(Segment{origin_k, 0.0, static_cast<double>(seg_start), static_cast<uint32_t>(j)});
            } else {
                // Pointwise average of the two feasible cone boundary rays avoids dividing by (s2 - s1).
                double s1 = (rect[3].y - rect[2].y) / (rect[3].x - rect[2].x);
                double s2 = (rect[1].y - rect[0].y) / (rect[1].x - rect[0].x);
                double slope = std::max(0.0, 0.5 * (s1 + s2));
                double b1 = rect[2].y - s1 * rect[2].x;
                double b2 = rect[0].y - s2 * rect[0].x;
                double intercept = 0.5 * (b1 + b2);
                segs.push_back(Segment{origin_k, slope, intercept, static_cast<uint32_t>(j)});
            }
            i = j;
        }
        return segs;
    }

    void build(const std::vector<uint64_t>& keys, size_t eps, size_t eps_rec = 8) {
        eps_ = eps;
        eps_rec_ = eps_rec;
        n_ = keys.size();
        levels_.clear();
        if (n_ == 0) return;

        auto leaf = build_optimal_level(keys, eps_);
        levels_.push_back(std::move(leaf));

        while (levels_.back().size() > 1) {
            std::vector<uint64_t> next_keys;
            next_keys.reserve(levels_.back().size());
            for (const auto& s : levels_.back()) next_keys.push_back(s.key);
            auto next_level = build_optimal_level(next_keys, eps_rec_);
            levels_.push_back(std::move(next_level));
        }
    }

    size_t lower_bound(const std::vector<uint64_t>& keys, uint64_t key) const {
        if (n_ == 0) return 0;
        if (key <= keys.front()) return 0;
        if (key > keys.back()) return n_;

        // Descend from root to leaf using predicted positions at each internal level.
        size_t seg_idx = 0;
        for (size_t lvl = levels_.size() - 1; lvl > 0; --lvl) {
            const auto& cur = levels_[lvl];
            const auto& child = levels_[lvl - 1];
            const Segment& s = cur[seg_idx];
            size_t approx = s.predict(key, child.size());
            size_t lo = approx > (eps_rec_ + 2) ? approx - (eps_rec_ + 2) : 0;
            size_t hi = std::min(child.size(), approx + eps_rec_ + 3);
            if (lo > hi) lo = hi;
            auto it = std::upper_bound(child.begin() + static_cast<std::ptrdiff_t>(lo),
                                       child.begin() + static_cast<std::ptrdiff_t>(hi), key,
                                       [](uint64_t k, const Segment& seg) { return k < seg.key; });
            seg_idx = (it == child.begin()) ? 0 : static_cast<size_t>((it - child.begin()) - 1);
        }
        const Segment& leaf_seg = levels_[0][seg_idx];
        size_t approx = leaf_seg.predict(key, n_);
        return bounded_lower_bound(keys, key, approx, eps_ + 1);
    }

    size_t metadata_bytes() const {
        size_t total = 0;
        for (const auto& lv : levels_) total += lv.size() * sizeof(Segment);
        return total;
    }
    size_t unit_count() const {
        size_t total = 0;
        for (const auto& lv : levels_) total += lv.size();
        return total;
    }
    size_t levels() const { return levels_.size(); }
};

// ---------------------------------------------------------------------------
// 3. RadixSpline (Kipf et al. aiDM@SIGMOD '20)
// ---------------------------------------------------------------------------
class RadixSplineIndex {
public:
    struct Knot {
        uint64_t key;
        size_t pos;
    };

    size_t eps_ = 8;
    uint32_t radix_bits_ = 16;
    uint32_t shift_bits_ = 0;
    uint64_t min_key_ = 0;
    uint64_t max_key_ = 0;
    size_t n_ = 0;
    std::vector<Knot> knots_;
    std::vector<uint32_t> radix_table_;

    void build(const std::vector<uint64_t>& keys, size_t eps, uint32_t radix_bits = 14) {
        eps_ = eps;
        radix_bits_ = radix_bits;
        n_ = keys.size();
        knots_.clear();
        radix_table_.clear();
        if (n_ == 0) return;

        min_key_ = keys.front();
        max_key_ = keys.back();
        uint64_t span = max_key_ - min_key_;
        uint32_t span_bits = 0;
        while ((span >> span_bits) != 0 && span_bits < 64) ++span_bits;
        shift_bits_ = (span_bits > radix_bits_) ? (span_bits - radix_bits_) : 0;

        // Single-pass greedy spline construction (exact Kipf et al. corridor over knots).
        const double e = static_cast<double>(eps);
        knots_.push_back(Knot{keys[0], 0});
        if (n_ > 1) {
            size_t prev_knot = 0;
            double lo_slope = -std::numeric_limits<double>::infinity();
            double hi_slope = std::numeric_limits<double>::infinity();
            for (size_t i = 1; i < n_; ++i) {
                double dx = static_cast<double>(keys[i] - keys[prev_knot]);
                double dy = static_cast<double>(i - prev_knot);
                double curr_slope = dy / dx;
                if (curr_slope < lo_slope || curr_slope > hi_slope) {
                    // Emit knot at i - 1 and restart corridor from i - 1.
                    knots_.push_back(Knot{keys[i - 1], i - 1});
                    prev_knot = i - 1;
                    lo_slope = -std::numeric_limits<double>::infinity();
                    hi_slope = std::numeric_limits<double>::infinity();
                    dx = static_cast<double>(keys[i] - keys[prev_knot]);
                    dy = static_cast<double>(i - prev_knot);
                }
                double cand_lo = (dy - e) / dx;
                double cand_hi = (dy + e) / dx;
                lo_slope = std::max(lo_slope, cand_lo);
                hi_slope = std::min(hi_slope, cand_hi);
            }
            if (knots_.back().pos != n_ - 1) {
                knots_.push_back(Knot{keys[n_ - 1], n_ - 1});
            }
        }

        // Build radix prefix table mapping prefix -> first knot index >= prefix.
        const size_t table_size = (1ULL << radix_bits_) + 1;
        radix_table_.assign(table_size, static_cast<uint32_t>(knots_.size()));
        uint64_t prev_prefix = 0;
        radix_table_[0] = 0;
        for (uint32_t idx = 0; idx < knots_.size(); ++idx) {
            uint64_t prefix = (knots_[idx].key - min_key_) >> shift_bits_;
            if (prefix >= table_size - 1) prefix = table_size - 2;
            while (prev_prefix < prefix) {
                ++prev_prefix;
                radix_table_[prev_prefix] = idx;
            }
        }
        while (prev_prefix + 1 < table_size) {
            ++prev_prefix;
            radix_table_[prev_prefix] = static_cast<uint32_t>(knots_.size());
        }
    }

    size_t lower_bound(const std::vector<uint64_t>& keys, uint64_t key) const {
        if (n_ == 0) return 0;
        if (key <= min_key_) return 0;
        if (key > max_key_) return n_;

        uint64_t prefix = (key - min_key_) >> shift_bits_;
        if (prefix + 1 >= radix_table_.size()) prefix = radix_table_.size() - 2;
        uint32_t begin = radix_table_[prefix];
        uint32_t end = radix_table_[prefix + 1];
        if (begin > 0) --begin;
        if (end < knots_.size()) ++end;

        auto it = std::lower_bound(knots_.begin() + begin, knots_.begin() + end, key,
                                   [](const Knot& knot, uint64_t k) { return knot.key < k; });
        size_t hi_idx = static_cast<size_t>(it - knots_.begin());
        if (hi_idx == 0) return 0;
        if (hi_idx >= knots_.size()) hi_idx = knots_.size() - 1;
        const Knot& down = knots_[hi_idx - 1];
        const Knot& up = knots_[hi_idx];

        double approx_d = static_cast<double>(down.pos);
        if (up.key > down.key) {
            double slope = static_cast<double>(up.pos - down.pos) / static_cast<double>(up.key - down.key);
            approx_d += slope * static_cast<double>(key - down.key);
        }
        size_t approx = approx_d <= 0.0 ? 0 : std::min(n_ - 1, static_cast<size_t>(approx_d));
        return bounded_lower_bound(keys, key, approx, eps_ + 1);
    }

    size_t metadata_bytes() const {
        return knots_.size() * sizeof(Knot) + radix_table_.size() * sizeof(uint32_t);
    }
    size_t unit_count() const { return knots_.size(); }
    size_t levels() const { return 1; }
};

std::vector<uint64_t> make_dataset(const std::string& name, size_t n) {
    std::vector<uint64_t> keys;
    keys.reserve(n);
    if (name == "linear") {
        for (size_t i = 0; i < n; ++i) keys.push_back(i * 4 + 10);
    } else if (name == "segmented1p") {
        for (size_t i = 0; i < n; ++i) keys.push_back(i + 100 + 99 * (i / 100));
    } else if (name == "segmented10p") {
        for (size_t i = 0; i < n; ++i) keys.push_back(i + 100 + 99 * (i / 10));
    } else if (name == "normal") {
        std::mt19937_64 gen(255);
        std::normal_distribution<double> dist(0.0, 1.0);
        for (;;) {
            while (keys.size() < n) {
                double x = dist(gen);
                if (x >= -3.0 && x <= 3.0) keys.push_back(static_cast<uint64_t>(4e14 + x * 1e13));
            }
            std::sort(keys.begin(), keys.end());
            keys.erase(std::unique(keys.begin(), keys.end()), keys.end());
            if (keys.size() == n) break;
        }
    } else if (name == "lognormal") {
        std::mt19937_64 gen(709);
        std::lognormal_distribution<double> dist(0.0, 1.4);
        uint64_t acc = 100;
        for (size_t i = 0; i < n; ++i) {
            uint64_t gap = 1 + static_cast<uint64_t>(dist(gen) * 20.0);
            acc += gap;
            keys.push_back(acc);
        }
    }
    return keys;
}

template <typename IndexT>
void verify_exact(const std::string& label, const std::vector<uint64_t>& keys, const IndexT& idx, size_t checks) {
    std::mt19937_64 gen(999);
    std::uniform_int_distribution<size_t> pos_dist(0, keys.size() - 1);
    // Boundary checks
    std::vector<uint64_t> probes = {0, keys.front(), keys.front() + 1, keys.back() - 1, keys.back(), keys.back() + 5};
    for (size_t i = 0; i < checks; ++i) {
        size_t p = pos_dist(gen);
        probes.push_back(keys[p]);
        if (i % 4 == 0 && keys[p] > 0) probes.push_back(keys[p] - 1);
    }
    for (uint64_t k : probes) {
        size_t expected = static_cast<size_t>(std::lower_bound(keys.begin(), keys.end(), k) - keys.begin());
        size_t actual = idx.lower_bound(keys, k);
        if (actual != expected) {
            std::cerr << "MISMATCH in " << label << " for key=" << k
                      << " expected=" << expected << " actual=" << actual << "\n";
            std::exit(1);
        }
    }
}

template <typename LookupFn>
double bench_median_ns(const std::vector<uint64_t>& queries, LookupFn&& fn, int rounds = 3) {
    std::vector<double> per_round;
    volatile size_t sink = 0;
    for (int r = 0; r < rounds; ++r) {
        auto t0 = Clock::now();
        size_t acc = 0;
        for (uint64_t q : queries) acc += fn(q);
        auto t1 = Clock::now();
        sink += acc;
        double ns = static_cast<double>(std::chrono::duration_cast<std::chrono::nanoseconds>(t1 - t0).count());
        per_round.push_back(ns / static_cast<double>(queries.size()));
    }
    std::sort(per_round.begin(), per_round.end());
    (void)sink;
    return per_round[per_round.size() / 2];
}

}  // namespace

int main(int argc, char** argv) {
    bool check_only = (argc > 1 && std::string(argv[1]) == "--check-only");
    const size_t n = check_only ? 50000 : 1000000;
    const size_t num_queries = check_only ? 20000 : 2000000;
    const std::vector<std::string> datasets = {"linear", "segmented1p", "segmented10p", "normal", "lognormal"};
    const std::vector<size_t> epsilons = check_only ? std::vector<size_t>{8, 32} : std::vector<size_t>{8, 16, 32, 64};

    if (!check_only) {
        std::cout << "dataset,records,model,epsilon,levels,units,metadata_bytes,bytes_per_key,build_ns_per_key,lookup_ns,speedup_vs_bsearch\n";
    }

    for (const auto& ds : datasets) {
        auto keys = make_dataset(ds, n);
        std::mt19937_64 qgen(507);
        std::uniform_int_distribution<size_t> qdist(0, n - 1);
        std::vector<uint64_t> queries(num_queries);
        for (size_t i = 0; i < num_queries; ++i) queries[i] = keys[qdist(qgen)];

        double bsearch_ns = bench_median_ns(queries, [&](uint64_t q) {
            return static_cast<size_t>(std::lower_bound(keys.begin(), keys.end(), q) - keys.begin());
        });
        if (!check_only) {
            std::cout << ds << "," << n << ",binary_search,0,1,0,0,0.0000,0.00,"
                      << std::fixed << std::setprecision(2) << bsearch_ns << ",1.000\n";
        }

        for (size_t eps : epsilons) {
            // Greedy-PLR
            GreedyPLRIndex plr;
            auto b0 = Clock::now();
            plr.build(keys, eps);
            auto b1 = Clock::now();
            double plr_build = static_cast<double>(std::chrono::duration_cast<std::chrono::nanoseconds>(b1 - b0).count()) / n;
            verify_exact(ds + "/GreedyPLR/eps=" + std::to_string(eps), keys, plr, check_only ? 20000 : 100000);
            double plr_ns = bench_median_ns(queries, [&](uint64_t q) { return plr.lower_bound(keys, q); });
            if (!check_only) {
                std::cout << ds << "," << n << ",greedy_plr," << eps << "," << plr.levels() << ","
                          << plr.unit_count() << "," << plr.metadata_bytes() << ","
                          << std::fixed << std::setprecision(4) << (static_cast<double>(plr.metadata_bytes()) / n) << ","
                          << std::setprecision(2) << plr_build << "," << plr_ns << ","
                          << std::setprecision(3) << (bsearch_ns / plr_ns) << "\n";
            }

            // PGM-index (recursive optimal PLA)
            PGMIndex pgm;
            b0 = Clock::now();
            pgm.build(keys, eps, 8);
            b1 = Clock::now();
            double pgm_build = static_cast<double>(std::chrono::duration_cast<std::chrono::nanoseconds>(b1 - b0).count()) / n;
            verify_exact(ds + "/PGM/eps=" + std::to_string(eps), keys, pgm, check_only ? 20000 : 100000);
            double pgm_ns = bench_median_ns(queries, [&](uint64_t q) { return pgm.lower_bound(keys, q); });
            if (!check_only) {
                std::cout << ds << "," << n << ",pgm_index," << eps << "," << pgm.levels() << ","
                          << pgm.unit_count() << "," << pgm.metadata_bytes() << ","
                          << std::fixed << std::setprecision(4) << (static_cast<double>(pgm.metadata_bytes()) / n) << ","
                          << std::setprecision(2) << pgm_build << "," << pgm_ns << ","
                          << std::setprecision(3) << (bsearch_ns / pgm_ns) << "\n";
            }

            // RadixSpline (14-bit radix table = 64 KiB + spline knots)
            RadixSplineIndex rs;
            b0 = Clock::now();
            rs.build(keys, eps, 14);
            b1 = Clock::now();
            double rs_build = static_cast<double>(std::chrono::duration_cast<std::chrono::nanoseconds>(b1 - b0).count()) / n;
            verify_exact(ds + "/RadixSpline/eps=" + std::to_string(eps), keys, rs, check_only ? 20000 : 100000);
            double rs_ns = bench_median_ns(queries, [&](uint64_t q) { return rs.lower_bound(keys, q); });
            if (!check_only) {
                std::cout << ds << "," << n << ",radix_spline," << eps << "," << rs.levels() << ","
                          << rs.unit_count() << "," << rs.metadata_bytes() << ","
                          << std::fixed << std::setprecision(4) << (static_cast<double>(rs.metadata_bytes()) / n) << ","
                          << std::setprecision(2) << rs_build << "," << rs_ns << ","
                          << std::setprecision(3) << (bsearch_ns / rs_ns) << "\n";
            }
        }
    }
    if (check_only) {
        std::cout << "PASS: Greedy-PLR, PGM-index, and RadixSpline exactness verified across all 5 datasets.\n";
    }
    return 0;
}
