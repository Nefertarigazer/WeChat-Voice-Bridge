#pragma once

#include <cmath>
#include <cstdint>
#include <vector>

inline std::vector<float> MakeStopFade(std::uint32_t sampleRate) {
    std::vector<float> fade(sampleRate * 15 / 1000);
    constexpr double pi = 3.14159265358979323846;
    for (std::size_t i = 0; i < fade.size(); ++i)
        fade[i] = static_cast<float>(0.5 * (1.0 + std::cos(pi * i / (fade.size() - 1))));
    return fade;
}
