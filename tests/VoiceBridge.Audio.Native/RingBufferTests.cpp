#include <algorithm>
#include <array>
#include <cstdint>
#include <cstdio>
#include <thread>

#include "Fade.h"
#include "RingBuffer.h"

static bool WrapAndFull() {
    RingBuffer queue(4, sizeof(std::uint32_t));
    const std::array<std::uint32_t, 6> data{0, 1, 2, 3, 4, 5};
    std::array<std::uint32_t, 6> read{};
    return queue.Write(data.data(), 6) == 4 && queue.Write(data.data(), 1) == 0 &&
        queue.Read(read.data(), 2) == 2 && queue.Write(data.data() + 4, 2) == 2 &&
        queue.Read(read.data() + 2, 4) == 4 && read == data && queue.Read(read.data(), 2) == 0;
}

static bool ConcurrentOrder() {
    constexpr std::uint32_t frameCount = 2'000'000;
    RingBuffer queue(256, sizeof(std::uint32_t));
    std::thread writer([&] {
        std::array<std::uint32_t, 63> batch{};
        for (std::uint32_t index = 0; index < frameCount;) {
            const auto size = std::min<std::uint32_t>(frameCount - index, static_cast<std::uint32_t>(batch.size()));
            for (std::uint32_t j = 0; j < size; ++j) batch[j] = index + j;
            const auto pushed = queue.Write(batch.data(), size);
            index += pushed;
            if (!pushed) std::this_thread::yield();
        }
    });
    bool ordered = true;
    std::array<std::uint32_t, 47> batch{};
    for (std::uint32_t index = 0; index < frameCount;) {
        const auto pulled = queue.Read(batch.data(), static_cast<std::uint32_t>(batch.size()));
        for (std::uint32_t j = 0; j < pulled; ++j) ordered &= batch[j] == index + j;
        index += pulled;
        if (!pulled) std::this_thread::yield();
    }
    writer.join();
    return ordered && queue.Readable() == 0;
}

static bool CosineFade() {
    for (const auto rate : {24000, 44100, 48000}) {
        const auto fade = MakeStopFade(rate);
        if (fade.size() != static_cast<std::size_t>(rate * 15 / 1000) || fade.front() != 1 ||
            fade.back() != 0 || std::abs(fade[fade.size() / 2] - 0.5f) > 0.003f ||
            !std::is_sorted(fade.rbegin(), fade.rend())) return false;
    }
    return true;
}

int main() {
    const std::array names{"bounded wraparound", "2 million concurrent frames", "15 ms cosine envelope"};
    const std::array results{WrapAndFull(), ConcurrentOrder(), CosineFade()};
    for (std::size_t i = 0; i < names.size(); ++i)
        std::printf("%s: %s\n", names[i], results[i] ? "PASS" : "FAIL");
    return std::all_of(results.begin(), results.end(), [](bool pass) { return pass; }) ? 0 : 1;
}
