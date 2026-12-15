#pragma once

// Fixed-width SSTable (roadmap U03) with point-path counters (U04). Reads and writes the same
// formats as the C# Sstable, byte for byte:
//
//   header   24 bytes: magic "BOURBON3" (or 2 / 1), record count (i32), records per block (i32), 8 zero bytes
//   blocks   per block: records of 32 bytes (key, sequence, value pointer, presence tag; u64 LE each),
//            then the SHA-256 of those records. The final block can be short.
//   index    format 2 and 3: last key of each block (u64 LE), SHA-256 of each 8-record chunk,
//            and in format 3 one Bloom filter per block; then the SHA-256 of the index.
//
// Verified chunk reads (U08) are not implemented in C++. Chunk digests are still checked as part
// of the index checksum.

#include "file.hpp"
#include "lookup.hpp"
#include "sha256.hpp"

#include <algorithm>
#include <filesystem>
#include <string>
#include <vector>

namespace bourbon {

// Same filter as the C# BlockFilter: 10 bits per key (at least 64 bits), 7 probes, double hashing
// over the SplitMix64 finalizer.
struct BlockFilter {
    static constexpr size_t bits_per_key = 10;
    static constexpr int probes = 7;

    static size_t bytes(size_t keys) { return std::max<size_t>(8, (keys * bits_per_key + 7) / 8); }

    static void add(uint8_t* filter, size_t size, uint64_t key) {
        const uint64_t bits = uint64_t(size) * 8;
        auto [hash, step] = mix(key);
        for (int i = 0; i < probes; ++i, hash += step) {
            const uint64_t bit = hash % bits;
            filter[bit / 8] = uint8_t(filter[bit / 8] | (1u << (bit % 8)));
        }
    }

    static bool may_contain(const uint8_t* filter, size_t size, uint64_t key) {
        const uint64_t bits = uint64_t(size) * 8;
        auto [hash, step] = mix(key);
        for (int i = 0; i < probes; ++i, hash += step) {
            const uint64_t bit = hash % bits;
            if (!(filter[bit / 8] & (1u << (bit % 8)))) return false;
        }
        return true;
    }

private:
    static std::pair<uint64_t, uint64_t> mix(uint64_t key) {
        uint64_t z = key + 0x9E3779B97F4A7C15ull;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9ull;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBull;
        z ^= z >> 31;
        return {z, (z >> 33) | 1};
    }
};

// Point-path instrumentation (roadmap §2). A model lookup that falls back is counted in both
// model_lookups and model_fallbacks.
struct TableCounters {
    uint64_t baseline_lookups = 0;
    uint64_t model_lookups = 0;
    uint64_t model_fallbacks = 0;
    uint64_t filter_rejections = 0;
    uint64_t block_reads = 0;
};

namespace sstable_format {
constexpr int current = 3;
constexpr size_t header_size = 24;
constexpr size_t record_size = 32;
constexpr size_t digest_size = 32;
constexpr size_t records_per_chunk = 8;
constexpr uint32_t max_records_per_block = 4096;
constexpr uint32_t default_records_per_block = 64;
constexpr char magic3[] = "BOURBON3";
constexpr char magic2[] = "BOURBON2";
constexpr char magic1[] = "BOURBON1";

inline size_t block_count(size_t records, size_t per_block) { return (records + per_block - 1) / per_block; }
inline size_t chunk_count(size_t records) { return (records + records_per_chunk - 1) / records_per_chunk; }

// Bytes before the filters: fences and chunk digests.
inline size_t digests_end(size_t count, size_t per_block) {
    const size_t full = count / per_block, tail = count % per_block;
    return block_count(count, per_block) * 8 +
           (full * chunk_count(per_block) + chunk_count(tail)) * digest_size;
}

inline size_t index_bytes(size_t count, size_t per_block, bool filtered) {
    size_t size = digests_end(count, per_block);
    if (filtered) {
        const size_t full = count / per_block, tail = count % per_block;
        size += full * BlockFilter::bytes(per_block) + (tail ? BlockFilter::bytes(tail) : 0);
    }
    return size;
}

inline bool in_order(const Record& a, const Record& b) {
    return a.key < b.key || (a.key == b.key && a.sequence > b.sequence);
}

inline void encode(const Record& record, uint8_t* out) {
    put_u64(out, record.key);
    put_u64(out + 8, record.sequence);
    put_u64(out + 16, record.value_pointer.value_or(0));
    put_u64(out + 24, record.value_pointer ? 1 : 0);
}

inline Record decode(const uint8_t* in) {
    const uint64_t key = get_u64(in), sequence = get_u64(in + 8);
    const uint64_t pointer = get_u64(in + 16), tag = get_u64(in + 24);
    if (tag == 0 && pointer == 0) return {key, sequence, std::nullopt};
    if (tag == 1) return {key, sequence, pointer};
    throw InvalidData("invalid SSTable record tag");
}
} // namespace sstable_format

inline void write_sstable(const std::string& path, const std::vector<Record>& records,
                          uint32_t records_per_block, int format = sstable_format::current,
                          bool sync = false) {
    namespace f = sstable_format;
    if (format != 2 && format != 3) throw std::invalid_argument("only formats 2 and 3 can be written");
    if (records_per_block < 1 || records_per_block > f::max_records_per_block)
        throw std::invalid_argument("records per block out of range");
    if (records.size() > 0x7fffffff) throw std::invalid_argument("too many records");
    for (size_t i = 1; i < records.size(); ++i)
        if (!f::in_order(records[i - 1], records[i]))
            throw std::invalid_argument("records must follow internal-key order");
    if (std::filesystem::exists(path)) throw std::runtime_error("SSTable already exists: " + path);

    File file(path, "wb");
    uint8_t header[f::header_size] = {};
    std::copy_n(format == 3 ? f::magic3 : f::magic2, 8, header);
    put_u32(header + 8, static_cast<uint32_t>(records.size()));
    put_u32(header + 12, records_per_block);
    file.write(header, sizeof header);

    const bool filtered = format == 3;
    std::vector<uint8_t> index(f::index_bytes(records.size(), records_per_block, filtered));
    std::vector<uint8_t> payload;
    size_t digest_offset = f::block_count(records.size(), records_per_block) * 8;
    size_t filter_offset = f::digests_end(records.size(), records_per_block);
    for (size_t first = 0, block = 0; first < records.size(); first += records_per_block, ++block) {
        const size_t length = std::min<size_t>(records_per_block, records.size() - first);
        payload.assign(length * f::record_size, 0);
        for (size_t i = 0; i < length; ++i) f::encode(records[first + i], &payload[i * f::record_size]);
        const Digest digest = Sha256::hash(payload.data(), payload.size());
        file.write(payload.data(), payload.size());
        file.write(digest.data(), digest.size());

        put_u64(&index[block * 8], records[first + length - 1].key);
        for (size_t chunk = 0; chunk < length; chunk += f::records_per_chunk) {
            const size_t size = std::min(f::records_per_chunk, length - chunk) * f::record_size;
            const Digest chunk_digest = Sha256::hash(&payload[chunk * f::record_size], size);
            std::copy(chunk_digest.begin(), chunk_digest.end(), index.begin() + digest_offset);
            digest_offset += f::digest_size;
        }
        if (filtered) {
            const size_t size = BlockFilter::bytes(length);
            for (size_t i = 0; i < length; ++i)
                BlockFilter::add(&index[filter_offset], size, records[first + i].key);
            filter_offset += size;
        }
    }
    const Digest index_digest = Sha256::hash(index.data(), index.size());
    file.write(index.data(), index.size());
    file.write(index_digest.data(), index_digest.size());
    if (sync) file.sync();
}

class Sstable {
    File file_;
    size_t count_ = 0;
    size_t per_block_ = 1;
    int format_ = 0;
    std::vector<uint64_t> fences_;
    std::vector<uint8_t> filters_;
    std::optional<Model> model_;
    TableCounters counters_;
    size_t loaded_block_ = SIZE_MAX;
    std::vector<uint8_t> block_;

    explicit Sstable(File file) : file_(std::move(file)) {}

    uint64_t block_offset(size_t block) const {
        namespace f = sstable_format;
        return f::header_size + uint64_t(block) * (per_block_ * f::record_size + f::digest_size);
    }

    // Every read goes through a verified full-block load. The last block is cached.
    Record read(size_t ordinal) {
        namespace f = sstable_format;
        const size_t block = ordinal / per_block_;
        if (block != loaded_block_) {
            const size_t length = std::min(per_block_, count_ - block * per_block_) * f::record_size;
            block_.resize(length + f::digest_size);
            loaded_block_ = SIZE_MAX;
            ++counters_.block_reads;
            file_.read_at(block_offset(block), block_.data(), block_.size());
            const Digest digest = Sha256::hash(block_.data(), length);
            if (!std::equal(digest.begin(), digest.end(), block_.begin() + length))
                throw InvalidData("SSTable block checksum mismatch");
            loaded_block_ = block;
        }
        return f::decode(&block_[(ordinal % per_block_) * f::record_size]);
    }

    Lookup search(uint64_t key, uint64_t snapshot, size_t begin, size_t end) {
        size_t lo = begin, hi = end;
        while (lo < hi) {
            const size_t mid = lo + (hi - lo) / 2;
            if (read(mid).key < key) lo = mid + 1;
            else hi = mid;
        }
        for (size_t i = lo; i < end; ++i) {
            const Record record = read(i);
            if (record.key != key) break;
            if (record.sequence > snapshot) continue;
            if (!record.value_pointer) return {LookupKind::deleted};
            return {LookupKind::found, *record.value_pointer};
        }
        return {LookupKind::missing};
    }

    size_t find_fence(uint64_t key) const {
        return size_t(std::lower_bound(fences_.begin(), fences_.end(), key) - fences_.begin());
    }

    // Exact fence routing finds every block that could hold the key. The lookup is a definitive
    // miss only if each of those blocks' filters rejects it.
    bool filter_excludes(uint64_t key) const {
        if (filters_.empty()) return false;
        const size_t full = BlockFilter::bytes(per_block_);
        for (size_t block = find_fence(key); block < fences_.size(); ++block) {
            const size_t length = std::min(per_block_, count_ - block * per_block_);
            if (BlockFilter::may_contain(&filters_[block * full], BlockFilter::bytes(length), key))
                return false;
            if (fences_[block] > key) break;
        }
        return true;
    }

public:
    static Sstable open(const std::string& path, std::optional<size_t> model_error = std::nullopt) {
        namespace f = sstable_format;
        Sstable table(File(path, "rb"));
        uint8_t header[f::header_size];
        table.file_.read_at(0, header, sizeof header);
        const std::string magic(reinterpret_cast<const char*>(header), 8);
        table.format_ = magic == f::magic3 ? 3 : magic == f::magic2 ? 2 : magic == f::magic1 ? 1 : 0;
        if (table.format_ == 0 || get_u64(header + 16) != 0) throw InvalidData("unsupported SSTable header");
        const uint32_t count = get_u32(header + 8), per_block = get_u32(header + 12);
        if (count > 0x7fffffff || per_block < 1 || per_block > f::max_records_per_block)
            throw InvalidData("invalid SSTable geometry");
        table.count_ = count;
        table.per_block_ = per_block;

        const size_t blocks = f::block_count(count, per_block);
        const uint64_t data_end = f::header_size + uint64_t(count) * f::record_size + blocks * f::digest_size;
        const bool indexed = table.format_ >= 2;
        const size_t index_size = indexed ? f::index_bytes(count, per_block, table.format_ == 3) : 0;
        if (table.file_.size() != data_end + (indexed ? index_size + f::digest_size : 0))
            throw InvalidData("SSTable length does not match its header");

        if (indexed) {
            std::vector<uint8_t> index(index_size);
            Digest stored{};
            table.file_.read_at(data_end, index.data(), index.size());
            table.file_.read_at(data_end + index_size, stored.data(), stored.size());
            if (Sha256::hash(index.data(), index.size()) != stored)
                throw InvalidData("SSTable index checksum mismatch");
            table.fences_.resize(blocks);
            for (size_t i = 0; i < blocks; ++i) {
                table.fences_[i] = get_u64(&index[i * 8]);
                if (i > 0 && table.fences_[i] < table.fences_[i - 1]) throw InvalidData("unsorted SSTable fences");
            }
            if (table.format_ == 3)
                table.filters_.assign(index.begin() + f::digests_end(count, per_block), index.end());
        }

        if (model_error) {
            std::vector<uint64_t> keys(count);
            Record previous{};
            for (size_t i = 0; i < count; ++i) {
                const Record current = table.read(i);
                if (i > 0 && !f::in_order(previous, current)) throw InvalidData("records violate internal-key order");
                keys[i] = current.key;
                previous = current;
            }
            table.model_ = Model::train(keys, *model_error);
        }
        return table;
    }

    size_t count() const { return count_; }
    int format() const { return format_; }
    bool learned() const { return model_.has_value(); }
    const TableCounters& counters() const { return counters_; }

    Record read_record(size_t ordinal) {
        if (ordinal >= count_) throw std::out_of_range("ordinal out of range");
        return read(ordinal);
    }

    Lookup get(uint64_t key, uint64_t snapshot, bool use_model) {
        const bool modeled = use_model && model_;
        ++(modeled ? counters_.model_lookups : counters_.baseline_lookups);
        if (filter_excludes(key)) {
            ++counters_.filter_rejections;
            return {LookupKind::missing};
        }
        if (modeled) {
            const auto [begin, end] = model_->window(key);
            const Lookup result = search(key, snapshot, begin, end);
            if (result.kind != LookupKind::missing) return result;
            ++counters_.model_fallbacks;
        }
        if (fences_.empty()) return search(key, snapshot, 0, count_);
        for (size_t block = find_fence(key); block < fences_.size(); ++block) {
            const size_t first = block * per_block_;
            const Lookup result = search(key, snapshot, first, std::min(count_, first + per_block_));
            if (result.kind != LookupKind::missing) return result;
            if (fences_[block] > key) break;
        }
        return {LookupKind::missing};
    }
};

} // namespace bourbon
