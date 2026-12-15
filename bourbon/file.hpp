#pragma once

// Small RAII wrapper over C stdio with 64-bit offsets and a durable flush, shared by the
// SSTable and value-log code.

#include <cstdint>
#include <cstdio>
#include <stdexcept>
#include <string>

#ifdef _WIN32
#include <io.h>
#else
#include <unistd.h>
#endif

namespace bourbon {

// Corrupt, truncated or malformed on-disk data. Mirrors InvalidDataException in the C# build.
struct InvalidData : std::runtime_error {
    using std::runtime_error::runtime_error;
};

class File {
    std::FILE* file_ = nullptr;

public:
    File(const std::string& path, const char* mode) {
#ifdef _WIN32
        if (fopen_s(&file_, path.c_str(), mode) != 0) file_ = nullptr;
#else
        file_ = std::fopen(path.c_str(), mode);
#endif
        if (!file_) throw std::runtime_error("cannot open " + path);
    }
    File(const File&) = delete;
    File& operator=(const File&) = delete;
    File(File&& other) noexcept : file_(other.file_) { other.file_ = nullptr; }
    File& operator=(File&& other) noexcept {
        if (this != &other) {
            close();
            file_ = other.file_;
            other.file_ = nullptr;
        }
        return *this;
    }
    ~File() { close(); }

    void close() {
        if (file_) std::fclose(file_);
        file_ = nullptr;
    }

    void seek(uint64_t offset) {
#ifdef _WIN32
        const int failed = _fseeki64(file_, static_cast<long long>(offset), SEEK_SET);
#else
        const int failed = fseeko(file_, static_cast<off_t>(offset), SEEK_SET);
#endif
        if (failed) throw std::runtime_error("seek failed");
    }

    uint64_t size() {
#ifdef _WIN32
        if (_fseeki64(file_, 0, SEEK_END)) throw std::runtime_error("seek failed");
        return static_cast<uint64_t>(_ftelli64(file_));
#else
        if (fseeko(file_, 0, SEEK_END)) throw std::runtime_error("seek failed");
        return static_cast<uint64_t>(ftello(file_));
#endif
    }

    void read_at(uint64_t offset, uint8_t* out, size_t size) {
        seek(offset);
        if (std::fread(out, 1, size, file_) != size) throw InvalidData("unexpected end of file");
    }

    void write(const uint8_t* data, size_t size) {
        if (size && std::fwrite(data, 1, size, file_) != size) throw std::runtime_error("write failed");
    }

    void append(const uint8_t* data, size_t size) {
        if (std::fseek(file_, 0, SEEK_END)) throw std::runtime_error("seek failed");
        write(data, size);
    }

    // Flush user-space buffers and ask the OS to persist the file.
    void sync() {
        if (std::fflush(file_)) throw std::runtime_error("flush failed");
#ifdef _WIN32
        if (_commit(_fileno(file_))) throw std::runtime_error("commit failed");
#else
        if (fsync(fileno(file_))) throw std::runtime_error("fsync failed");
#endif
    }
};

inline void put_u32(uint8_t* p, uint32_t v) {
    for (int i = 0; i < 4; ++i) p[i] = uint8_t(v >> (8 * i));
}
inline void put_u64(uint8_t* p, uint64_t v) {
    for (int i = 0; i < 8; ++i) p[i] = uint8_t(v >> (8 * i));
}
inline uint32_t get_u32(const uint8_t* p) {
    uint32_t v = 0;
    for (int i = 3; i >= 0; --i) v = (v << 8) | p[i];
    return v;
}
inline uint64_t get_u64(const uint8_t* p) {
    uint64_t v = 0;
    for (int i = 7; i >= 0; --i) v = (v << 8) | p[i];
    return v;
}

} // namespace bourbon
