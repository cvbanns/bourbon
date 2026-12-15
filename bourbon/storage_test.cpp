// Storage checks for the C++ SSTable and value log (roadmap U02–U04 gates).
//
// Run with no arguments for the self-contained checks. Pass a directory holding the files that
// `dotnet run -- --write-fixture <dir>` produces to also check the two builds against each other.

#include "sha256.hpp"
#include "sstable.hpp"
#include "value_log.hpp"

#include <cstdlib>
#include <filesystem>
#include <fstream>
#include <iostream>
#include <iterator>

using namespace bourbon;
namespace fs = std::filesystem;

static void check(bool condition, const char* scenario) {
    if (!condition) {
        std::cerr << "Storage check failed: " << scenario << "\n";
        std::exit(1);
    }
}

static std::vector<uint8_t> read_file(const fs::path& path) {
    std::ifstream in(path, std::ios::binary);
    return {std::istreambuf_iterator<char>(in), std::istreambuf_iterator<char>()};
}

// Keep in step with CrossLanguageFixture in the C# project.
static std::vector<Record> fixture_records() {
    std::vector<Record> records;
    for (uint64_t i = 0; i < 1000; ++i)
        records.push_back({5 + 3 * i + (i / 100) * 1000, i % 7 + 1,
                           i % 4 == 0 ? std::nullopt : std::optional<uint64_t>(i * 11)});
    return records;
}

static std::vector<uint8_t> fixture_value(int i) {
    std::vector<uint8_t> value;
    for (int j = 0; j < i; ++j) value.push_back(uint8_t(i * 31 + j));
    return value;
}

static void expect_hex(const Digest& digest, const char* hex) {
    static const char* digits = "0123456789abcdef";
    std::string got;
    for (uint8_t b : digest) {
        got += digits[b >> 4];
        got += digits[b & 15];
    }
    check(got == hex, "SHA-256 test vector");
}

static void check_sha256() {
    expect_hex(Sha256::hash(nullptr, 0), "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855");
    const char* abc = "abc";
    expect_hex(Sha256::hash(reinterpret_cast<const uint8_t*>(abc), 3),
               "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad");
    std::string million(1000000, 'a');
    expect_hex(Sha256::hash(reinterpret_cast<const uint8_t*>(million.data()), million.size()),
               "cdc76e5c9914fb9281a1c7e284d73e67f1809a48a497200e046d39ccc7112cd0");
}

static void corrupt_byte(const fs::path& path, std::streamoff offset) {
    std::fstream io(path, std::ios::in | std::ios::out | std::ios::binary);
    io.seekg(offset);
    const int original = io.get();
    io.seekp(offset);
    io.put(char(original ^ 1));
}

template <class Action>
static void expect_invalid(Action action, const char* scenario) {
    try {
        action();
    } catch (const InvalidData&) {
        return;
    }
    check(false, scenario);
}

static void check_sstable(const fs::path& dir) {
    const auto records = fixture_records();
    const Table expected(records, 8);
    const fs::path path = dir / "unique.sst";
    write_sstable(path.string(), records, 19);

    for (int format : {3, 2}) {
        const fs::path file = format == 3 ? path : dir / "format2.sst";
        if (format == 2) write_sstable(file.string(), records, 19, 2);
        auto table = Sstable::open(file.string(), 8);
        check(table.format() == format && table.learned() && table.count() == records.size(), "learned reopen");
        for (size_t i = 0; i < records.size(); ++i) {
            const Record r = table.read_record(i);
            check(r.key == records[i].key && r.sequence == records[i].sequence &&
                      r.value_pointer == records[i].value_pointer, "physical ordinal matches iterator order");
        }
        for (uint64_t key = 0; key <= records.back().key + 3; ++key) {
            for (uint64_t snapshot = 0; snapshot < 8; ++snapshot) {
                const Lookup reference = expected.get(key, snapshot, false);
                check(table.get(key, snapshot, true) == reference, "learned disk lookup");
                check(table.get(key, snapshot, false) == reference, "conventional disk lookup");
            }
        }
        const TableCounters& c = table.counters();
        check(c.model_lookups > 0 && c.baseline_lookups > 0, "lookups counted by path");
        if (format == 3) {
            check(c.filter_rejections > 0, "filters reject gap keys");
            check(c.model_fallbacks < c.model_lookups / 10, "most misses never reach the fallback");
        } else {
            check(c.filter_rejections == 0 && c.model_fallbacks > 0, "format 2 falls back on misses");
        }
    }

    {
        auto conventional = Sstable::open(path.string());
        check(!conventional.learned(), "conventional reopen");
        check(conventional.read_record(records.size() - 1).key == records.back().key, "short final block");
    }

    const fs::path versions = dir / "versions.sst";
    write_sstable(versions.string(), {{1, 3, std::nullopt}, {1, 2, 0}, {1, 1, 7}}, 1);
    {
        auto table = Sstable::open(versions.string(), 8);
        check(!table.learned(), "version run spanning blocks falls back");
        check(table.get(1, 3, true).kind == LookupKind::deleted, "tombstone on disk");
        check(table.get(1, 2, true) == Lookup{LookupKind::found, 0}, "pointer zero on disk");
        check(table.get(1, 1, true) == Lookup{LookupKind::found, 7}, "old snapshot on disk");
        check(table.get(1, 0, true).kind == LookupKind::missing, "nothing visible");
    }

    const fs::path empty = dir / "empty.sst";
    write_sstable(empty.string(), {}, 1);
    check(Sstable::open(empty.string(), 0).get(1, 1, true).kind == LookupKind::missing, "empty file");

    corrupt_byte(path, 24);
    {
        auto table = Sstable::open(path.string());
        expect_invalid([&] { table.read_record(0); }, "block corruption");
    }
    expect_invalid([&] { Sstable::open(path.string(), 8); }, "model training on corrupt data");

    corrupt_byte(versions, std::streamoff(fs::file_size(versions)) - 1);
    expect_invalid([&] { Sstable::open(versions.string()); }, "corrupt index checksum");

    fs::resize_file(empty, fs::file_size(empty) - 1);
    expect_invalid([&] { Sstable::open(empty.string()); }, "truncated file");
}

static void check_value_log(const fs::path& dir) {
    const fs::path path = dir / "values.log";
    std::vector<uint64_t> pointers;
    {
        ValueLog log(path.string());
        for (int i = 0; i < 10; ++i) pointers.push_back(log.append(fixture_value(i)));
        log.sync();
        check(pointers[0] == 0 && pointers[1] == 36, "pointer is the record offset");
    }
    {
        ValueLog log(path.string());
        for (int i = 0; i < 10; ++i) check(log.read(pointers[i]) == fixture_value(i), "value survives reopen");
        expect_invalid([&] { log.read(1); }, "misaligned pointer");
        expect_invalid([&] { log.read(fs::file_size(path)); }, "pointer past the end");
    }
    corrupt_byte(path, std::streamoff(pointers[5]) + 4);
    ValueLog log(path.string());
    check(log.read(pointers[4]) == fixture_value(4), "neighbouring record unaffected");
    expect_invalid([&] { log.read(pointers[5]); }, "value checksum mismatch");
}

// Byte-for-byte agreement with the C# writer, and the C++ reader over C#-written files.
static void check_cross_language(const fs::path& fixtures, const fs::path& dir) {
    const auto records = fixture_records();
    for (int format : {3, 2}) {
        const std::string name = format == 3 ? "fixture-v3.sst" : "fixture-v2.sst";
        const fs::path mine = dir / ("cpp-" + name);
        write_sstable(mine.string(), records, 19, format);
        check(read_file(mine) == read_file(fixtures / name), "C++ and C# SSTable bytes are identical");
        auto table = Sstable::open((fixtures / name).string(), 8);
        check(table.learned(), "C#-written table trains in C++");
        const Table expected(records, 8);
        for (uint64_t key = 0; key <= records.back().key + 3; key += 7)
            check(table.get(key, 7, true) == expected.get(key, 7, false), "C++ reads C#-written table");
    }
    ValueLog theirs((fixtures / "fixture.values").string());
    ValueLog mine((dir / "cpp-fixture.values").string());
    for (int i = 0; i < 10; ++i) {
        const uint64_t pointer = mine.append(fixture_value(i));
        check(theirs.read(pointer) == fixture_value(i), "C++ reads C#-written value log");
    }
    check(read_file(dir / "cpp-fixture.values") == read_file(fixtures / "fixture.values"),
          "C++ and C# value-log bytes are identical");
}

int main(int argc, char** argv) {
    check_sha256();
    const fs::path dir = fs::temp_directory_path() / ("bourbon-storage-" + std::to_string(std::rand()));
    fs::create_directories(dir);
    int status = 0;
    try {
        check_sstable(dir);
        check_value_log(dir);
        if (argc > 1) {
            check_cross_language(argv[1], dir);
            std::cout << "Cross-language fixture checks passed\n";
        }
        std::cout << "SSTable and value-log checks passed\n";
    } catch (const std::exception& error) {
        std::cerr << "Storage check threw: " << error.what() << "\n";
        status = 1;
    }
    fs::remove_all(dir);
    return status;
}
