#include "lookup.hpp"
#include "admission.hpp"

#include <cstdlib>
#include <iostream>
#include <random>

using namespace bourbon;

void check(bool condition) {
    if (!condition) {
        std::cerr << "Lookup correctness check failed\n";
        std::exit(1);
    }
}

int main() {
    const auto maximum = std::numeric_limits<uint64_t>::max();
    Table singleton({{maximum, 4, 0}}, 0);
    check(singleton.learned());
    check(singleton.get(maximum, 3, true).kind == LookupKind::missing);
    check(singleton.get(maximum, 4, true) == Lookup{LookupKind::found, 0});
    check(singleton.get(0, 4, true).kind == LookupKind::missing);
    Table empty({}, 8);
    check(empty.get(0, 0, true).kind == LookupKind::missing);

    Table history({{5, 9, std::nullopt}, {5, 7, 42}, {5, 2, 12}, {7, 8, 3}}, 8);
    check(!history.learned());
    check(history.get(5, 9, true).kind == LookupKind::deleted);
    check(history.get(5, 8, true) == Lookup{LookupKind::found, 42});
    check(history.get(5, 4, true) == Lookup{LookupKind::found, 12});
    check(history.get(5, 1, true).kind == LookupKind::missing);

    std::mt19937_64 rng(507);
    std::vector<Record> records;
    uint64_t key = 0;
    for (size_t i = 0; i < 10000; ++i) {
        key += 2 + rng() % (i % 13 == 0 ? 10000 : 16);
        records.push_back({key, i % 30, i % 3 == 0 ? std::nullopt
                                                   : std::optional<uint64_t>(i)});
    }
    records.push_back({maximum - 1, 1, 17});
    records.push_back({maximum, 1, std::nullopt});
    for (size_t error : {0, 1, 8, 32}) {
        Table table(records, error);
        check(table.learned());
        for (const auto& record : records) {
            for (uint64_t snapshot : {0, 11, 30}) {
                check(table.get(record.key, snapshot, true) ==
                      table.get(record.key, snapshot, false));
                check(table.get(record.key - 1, snapshot, true) ==
                      table.get(record.key - 1, snapshot, false));
            }
        }
    }

    const auto single_model = Model::train({maximum}, 0);
    check(single_model && single_model->segment_count() == 1 && single_model->metadata_bytes() == 20);
    std::vector<uint64_t> linear;
    for (uint64_t i = 0; i < 1000; ++i) linear.push_back(1000 + 7 * i);
    const auto linear_model = Model::train(linear, 0);
    check(linear_model && linear_model->segment_count() == 1);
    const auto stepped = Model::train({0, 1, 2, 3, 1000000, 1000001, 1000002, 1000003}, 0);
    check(stepped && stepped->segment_count() > 1);
    check(!Model::train({5, 5}, Model::default_error));

    using namespace std::chrono_literals;
    const auto none = std::nullopt;
    const LevelHistory history_stats{40.0, 10.0, 10, 20, 100};
    check(!admit(49ms, 50ms, none, none, history_stats, 200, 100).train);
    const auto bootstrap = admit(50ms, 50ms, none, none, history_stats, 200, 100);
    check(bootstrap.train && !bootstrap.net_savings_ns);
    check(admit(50ms, 50ms, 50.0, 15.0, std::nullopt, 200, 100).train);
    const auto decision = admit(50ms, 50ms, 50.0, 15.0, history_stats, 200, 300);
    check(decision.train && decision.net_savings_ns == 100);
    check(!admit(50ms, 50ms, 50.0, 15.0, history_stats, 200, 400).train);
    check(!admit(50ms, 50ms, 50.0, 15.0, history_stats, 200, 401).train);

    // Hit-only history: no predicted misses, so the missing negative cost does not force bootstrap.
    const LevelHistory hits_only{40.0, none, 10, 0, 100};
    const auto hit_reject = admit(50ms, 50ms, 50.0, none, hits_only, 200, 300);
    check(!hit_reject.train && hit_reject.net_savings_ns == -100);
    check(admit(50ms, 50ms, 50.0, none, hits_only, 200, 100).train);
    const auto unobserved = admit(50ms, 50ms, 50.0, none, history_stats, 200, 300);
    check(!unobserved.train && unobserved.net_savings_ns == -100);
    const auto no_estimate = admit(50ms, 50ms, none, none, hits_only, 200, 300);
    check(no_estimate.train && !no_estimate.net_savings_ns);

    std::cout << "Point lookup and admission checks passed\n";
}

