#include <algorithm>
#include <cstdint>
#include <fstream>
#include <iostream>
#include <random>
#include <string>
#include <vector>

int main(int argc, char** argv) {
    if (argc != 5) return 2;
    const std::string kind = argv[1];
    const auto count = std::stoull(argv[2]);
    const auto requests = std::stoull(argv[3]);
    const std::string directory = argv[4];
    if (kind == "trace_only") {
        std::ofstream trace(directory + "/trace.txt");
        if (!trace) return 3;
        std::mt19937_64 gen(507);
        std::uniform_int_distribution<uint64_t> sample(0, count - 1);
        for (uint64_t i = 0; i < requests; ++i) trace << sample(gen) << '\n';
        trace.close();
        return trace ? 0 : 5;
    }
    std::ofstream keys(directory + "/keys.txt");
    std::ofstream trace(directory + "/trace.txt");
    if (!keys || !trace) return 3;
    if (kind == "normal") {
        std::mt19937_64 gen(255);
        std::normal_distribution<double> normal(0, 1);
        std::vector<uint64_t> values;
        values.reserve(count);
        for (;;) {
            while (values.size() < count) {
                const double x = normal(gen);
                if (x >= -3 && x <= 3)
                    values.push_back(static_cast<uint64_t>(4e15 + x * 1e14));
            }
            std::sort(values.begin(), values.end());
            values.erase(std::unique(values.begin(), values.end()), values.end());
            if (values.size() == count) break;
        }
        for (uint64_t key : values) keys << key << '\n';
    } else {
        unsigned period = 0;
        if (kind == "segmented1p") period = 100;
        else if (kind == "segmented10p") period = 10;
        else if (kind != "linear") return 4;
        for (uint64_t i = 0; i < count; ++i)
            keys << (period ? i + 100 + 99 * (i / period) : i) << '\n';
    }
    std::mt19937_64 gen(507);
    std::uniform_int_distribution<uint64_t> sample(0, count - 1);
    for (uint64_t i = 0; i < requests; ++i) trace << sample(gen) << '\n';
    keys.close();
    trace.close();
    return keys && trace ? 0 : 5;
}
