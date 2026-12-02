#pragma once

#include <algorithm>
#include <atomic>
#include <cstdint>
#include <cstring>
#include <vector>

// Positions count whole interleaved frames. Exactly one writer and one reader
// own their respective cursors for the lifetime of a stream.
class RingBuffer {
    struct alignas(64) Cursor {
        std::atomic<std::uint64_t> position{0};
    };
    static_assert(sizeof(Cursor) == 64 && alignof(Cursor) == 64);
    static_assert(std::atomic<std::uint64_t>::is_always_lock_free);

public:
    RingBuffer(std::uint32_t minimumFrames, std::uint32_t bytesPerFrame)
        : capacity_(CapacityFor(minimumFrames)), stride_(bytesPerFrame),
          bytes_(static_cast<std::size_t>(capacity_) * stride_) {}

    std::uint32_t Readable() const noexcept {
        return static_cast<std::uint32_t>(write_.position.load(std::memory_order_acquire) -
                                          read_.position.load(std::memory_order_relaxed));
    }

    std::uint32_t Write(const void* input, std::uint32_t frames) noexcept {
        const auto write = write_.position.load(std::memory_order_relaxed);
        const auto read = read_.position.load(std::memory_order_acquire);
        const auto count = std::min(frames, capacity_ - static_cast<std::uint32_t>(write - read));
        if (count == 0) return 0;
        const auto offset = static_cast<std::uint32_t>(write) & (capacity_ - 1);
        const auto head = std::min(count, capacity_ - offset) * stride_;
        const auto* source = static_cast<const std::uint8_t*>(input);
        std::memcpy(bytes_.data() + offset * stride_, source, head);
        std::memcpy(bytes_.data(), source + head, count * stride_ - head);
        write_.position.store(write + count, std::memory_order_release);
        return count;
    }

    std::uint32_t Read(void* output, std::uint32_t frames) noexcept {
        const auto read = read_.position.load(std::memory_order_relaxed);
        const auto write = write_.position.load(std::memory_order_acquire);
        const auto count = std::min(frames, static_cast<std::uint32_t>(write - read));
        if (count == 0) return 0;
        const auto offset = static_cast<std::uint32_t>(read) & (capacity_ - 1);
        const auto head = std::min(count, capacity_ - offset) * stride_;
        auto* target = static_cast<std::uint8_t*>(output);
        std::memcpy(target, bytes_.data() + offset * stride_, head);
        std::memcpy(target + head, bytes_.data(), count * stride_ - head);
        read_.position.store(read + count, std::memory_order_release);
        return count;
    }

private:
    static std::uint32_t CapacityFor(std::uint32_t minimum) noexcept {
        std::uint32_t capacity = 1;
        while (capacity < minimum) capacity *= 2;
        return capacity;
    }

    const std::uint32_t capacity_;
    const std::uint32_t stride_;
    std::vector<std::uint8_t> bytes_;
    Cursor write_;
    Cursor read_;
};
