#pragma once

// WiscKey-style append-only value log (roadmap U02). Same on-disk format as the C# ValueLog:
// a 4-byte little-endian length, the value bytes, then the SHA-256 of the value. A pointer is the
// offset of the length field. Durable-write ordering with a WAL and torn-tail recovery belong to
// the engine (U01) and are not implemented here.

#include "file.hpp"
#include "sha256.hpp"

#include <filesystem>
#include <vector>

namespace bourbon {

class ValueLog {
    static constexpr uint32_t max_value_bytes = 16 * 1024 * 1024;
    static constexpr size_t header_size = 4;
    static constexpr size_t digest_size = 32;
    File file_;

    static File open_or_create(const std::string& path) {
        return File(path, std::filesystem::exists(path) ? "r+b" : "w+b");
    }

public:
    explicit ValueLog(const std::string& path) : file_(open_or_create(path)) {}

    uint64_t append(const std::vector<uint8_t>& value) {
        if (value.size() > max_value_bytes) throw std::invalid_argument("value too large");
        const uint64_t offset = file_.size();
        uint8_t header[header_size];
        put_u32(header, static_cast<uint32_t>(value.size()));
        const Digest digest = Sha256::hash(value.data(), value.size());
        file_.append(header, header_size);
        file_.write(value.data(), value.size());
        file_.write(digest.data(), digest.size());
        return offset;
    }

    void sync() { file_.sync(); }

    std::vector<uint8_t> read(uint64_t offset) {
        const uint64_t size = file_.size();
        if (offset > size || size - offset < header_size + digest_size)
            throw InvalidData("value pointer is outside the log");
        uint8_t header[header_size];
        file_.read_at(offset, header, header_size);
        const uint32_t length = get_u32(header);
        if (length > max_value_bytes || size - offset - header_size < uint64_t(length) + digest_size)
            throw InvalidData("invalid value-log record length");
        std::vector<uint8_t> value(length);
        Digest stored{};
        file_.read_at(offset + header_size, value.data(), length);
        file_.read_at(offset + header_size + length, stored.data(), stored.size());
        if (Sha256::hash(value.data(), value.size()) != stored)
            throw InvalidData("value-log record checksum mismatch");
        return value;
    }
};

} // namespace bourbon
