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
    using namespace std::chrono_literals;
    const LevelHistory history_stats{{40, 10}, 10, 20, 100};
    check(!admit(49ms, 50ms, std::nullopt, history_stats, 200, 100).train);
    check(admit(50ms, 50ms, std::nullopt, history_stats, 200, 100).train);
    const auto decision = admit(50ms, 50ms, LookupCost{50, 15}, history_stats, 200, 300);
    check(decision.train && decision.net_savings_ns == 100);
    check(!admit(50ms, 50ms, LookupCost{50, 15}, history_stats, 200, 400).train);
    check(!admit(50ms, 50ms, LookupCost{50, 15}, history_stats, 200, 401).train);

    std::cout << "Point lookup and admission checks passed\n";
}

