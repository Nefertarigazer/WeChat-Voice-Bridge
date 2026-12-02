#include <Windows.h>
#include <audioclient.h>
#include <avrt.h>
#include <ksmedia.h>
#include <mmdeviceapi.h>
#include <wrl/client.h>

#include <array>
#include <chrono>
#include <memory>
#include <mutex>
#include <new>
#include <string>
#include <thread>

#include "Fade.h"
#include "RingBuffer.h"

namespace {
using Microsoft::WRL::ComPtr;
using Clock = std::chrono::steady_clock;
using namespace std::chrono_literals;

class Event {
public:
    explicit Event(bool manual = false) : value_(CreateEventW(nullptr, manual, FALSE, nullptr)) {}
    ~Event() { if (value_) CloseHandle(value_); }
    Event(const Event&) = delete;
    Event& operator=(const Event&) = delete;
    HANDLE Get() const noexcept { return value_; }
    void Signal() const noexcept { SetEvent(value_); }
private:
    HANDLE value_;
};

class Notifications final : public IMMNotificationClient {
public:
    HANDLE EventHandle() const noexcept { return changed_.Get(); }
    void Signal() const noexcept { changed_.Signal(); }

    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void** result) override {
        if (!result) return E_POINTER;
        *result = nullptr;
        if (iid != __uuidof(IUnknown) && iid != __uuidof(IMMNotificationClient)) return E_NOINTERFACE;
        *result = static_cast<IMMNotificationClient*>(this);
        AddRef();
        return S_OK;
    }
    ULONG STDMETHODCALLTYPE AddRef() override { return ++refs_; }
    ULONG STDMETHODCALLTYPE Release() override {
        const auto remaining = --refs_;
        if (!remaining) delete this;
        return remaining;
    }
    HRESULT STDMETHODCALLTYPE OnDefaultDeviceChanged(EDataFlow flow, ERole role, LPCWSTR) override {
        if (flow == eRender && role == eMultimedia) Signal();
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE OnDeviceAdded(LPCWSTR) override { Signal(); return S_OK; }
    HRESULT STDMETHODCALLTYPE OnDeviceRemoved(LPCWSTR) override { Signal(); return S_OK; }
    HRESULT STDMETHODCALLTYPE OnDeviceStateChanged(LPCWSTR, DWORD) override { Signal(); return S_OK; }
    HRESULT STDMETHODCALLTYPE OnPropertyValueChanged(LPCWSTR, const PROPERTYKEY) override { return S_OK; }
private:
    std::atomic<ULONG> refs_{1};
    Event changed_;
};

class DeviceSubscription {
public:
    DeviceSubscription(IMMDeviceEnumerator& enumerator, IMMNotificationClient& listener)
        : enumerator_(enumerator), listener_(listener) {}
    HRESULT Register() noexcept {
        const auto hr = enumerator_.RegisterEndpointNotificationCallback(&listener_);
        registered_ = SUCCEEDED(hr);
        return hr;
    }
    ~DeviceSubscription() {
        if (registered_) enumerator_.UnregisterEndpointNotificationCallback(&listener_);
    }
private:
    IMMDeviceEnumerator& enumerator_;
    IMMNotificationClient& listener_;
    bool registered_ = false;
};

class RenderStream {
public:
    HRESULT Open(IMMDevice& device, const WAVEFORMATEX& format, HANDLE audioEvent) {
        HRESULT hr = device.Activate(__uuidof(IAudioClient), CLSCTX_ALL, nullptr,
            reinterpret_cast<void**>(client_.GetAddressOf()));
        if (FAILED(hr)) return hr;
        hr = client_->Initialize(AUDCLNT_SHAREMODE_SHARED, AUDCLNT_STREAMFLAGS_EVENTCALLBACK |
            AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY, 0, 0, &format, nullptr);
        if (FAILED(hr)) return hr;
        if (FAILED(hr = client_->SetEventHandle(audioEvent))) return hr;
        if (FAILED(hr = client_->GetBufferSize(&bufferFrames_))) return hr;
        return client_->GetService(IID_PPV_ARGS(render_.GetAddressOf()));
    }

    HRESULT Start() noexcept {
        const auto hr = client_->Start();
        running_ = SUCCEEDED(hr);
        return hr;
    }

    void Reset() noexcept {
        if (running_) client_->Stop();
        running_ = false;
        render_.Reset();
        client_.Reset();
        id.clear();
    }
    ~RenderStream() { Reset(); }

    bool Running() const noexcept { return running_; }
    bool IsOpen() const noexcept { return render_ != nullptr; }
    HRESULT Padding(UINT32& frames) const noexcept { return client_->GetCurrentPadding(&frames); }
    UINT32 Capacity() const noexcept { return bufferFrames_; }
    IAudioRenderClient& Render() const noexcept { return *render_.Get(); }
    std::wstring id;
private:
    ComPtr<IAudioClient> client_;
    ComPtr<IAudioRenderClient> render_;
    UINT32 bufferFrames_ = 0;
    bool running_ = false;
};

class Engine {
public:
    Engine(int rate, int channels, const wchar_t* device, float volume, bool recoverInitial, HANDLE ready, HANDLE space, HANDLE done)
        : queue_(rate, channels * sizeof(std::int16_t)), selected_(device), volume_(volume), recoverInitial_(recoverInitial),
          fade_(MakeStopFade(rate)), spaceWatermark_(rate / 2), rampFrames_(rate * 2 / 1000), resumeFrames_(rampFrames_),
          ready_(ready), space_(space), done_(done) {
        notifications_.Attach(new Notifications());
        format_.Format.wFormatTag = WAVE_FORMAT_EXTENSIBLE;
        format_.Format.nChannels = static_cast<WORD>(channels);
        format_.Format.nSamplesPerSec = rate;
        format_.Format.wBitsPerSample = 16;
        format_.Format.nBlockAlign = static_cast<WORD>(channels * sizeof(std::int16_t));
        format_.Format.nAvgBytesPerSec = rate * format_.Format.nBlockAlign;
        format_.Format.cbSize = sizeof(WAVEFORMATEXTENSIBLE) - sizeof(WAVEFORMATEX);
        format_.Samples.wValidBitsPerSample = 16;
        format_.SubFormat = KSDATAFORMAT_SUBTYPE_PCM;
        constexpr DWORD masks[] = {KSAUDIO_SPEAKER_MONO, KSAUDIO_SPEAKER_STEREO,
            KSAUDIO_SPEAKER_STEREO | SPEAKER_FRONT_CENTER, KSAUDIO_SPEAKER_QUAD,
            KSAUDIO_SPEAKER_QUAD | SPEAKER_FRONT_CENTER, KSAUDIO_SPEAKER_5POINT1,
            KSAUDIO_SPEAKER_5POINT1_SURROUND | SPEAKER_BACK_CENTER, KSAUDIO_SPEAKER_7POINT1_SURROUND};
        format_.dwChannelMask = masks[channels - 1];
    }

    HRESULT Launch() {
        if (!stopThread_.Get() || !control_.Get() || !audio_.Get() || !notifications_->EventHandle())
            return E_OUTOFMEMORY;
        thread_ = std::thread([this] {
            auto result = E_FAIL;
            try { result = Run(); }
            catch (const std::bad_alloc&) { result = E_OUTOFMEMORY; }
            catch (...) {}
            if (readyStatus_.load(std::memory_order_relaxed) == E_PENDING) SetReady(result);
            result_.store(result, std::memory_order_release);
            SetEvent(done_);
        });
        return S_OK;
    }

    ~Engine() {
        if (thread_.joinable()) {
            stopThread_.Signal();
            thread_.join();
        }
    }

    void Start() noexcept { started_.store(true, std::memory_order_release); control_.Signal(); }
    void Stop() noexcept { cancelled_.store(true, std::memory_order_release); control_.Signal(); }
    void Complete() noexcept { eof_.store(true, std::memory_order_release); control_.Signal(); }
    void SetVolume(float volume) noexcept { volume_.store(volume, std::memory_order_relaxed); }
    HRESULT ReadyStatus() const noexcept { return readyStatus_.load(std::memory_order_acquire); }
    HRESULT Result() const noexcept { return result_.load(std::memory_order_acquire); }

    void Select(const wchar_t* id) {
        {
            std::lock_guard<std::mutex> lock(selection_);
            selected_ = id;
        }
        notifications_->Signal();
    }

    std::uint32_t Write(const void* data, std::uint32_t frames) noexcept {
        return queue_.Write(data, frames);
    }

private:
    void SetReady(HRESULT result) noexcept {
        readyStatus_.store(result, std::memory_order_release);
        SetEvent(ready_);
    }

    HRESULT OpenDevice(IMMDeviceEnumerator& enumerator, RenderStream& stream, bool recover) {
        std::wstring selected;
        {
            std::lock_guard<std::mutex> lock(selection_);
            selected = selected_;
        }
        ComPtr<IMMDevice> device;
        HRESULT hr;
        if (!selected.empty()) {
            DWORD state = 0;
            hr = enumerator.GetDevice(selected.c_str(), device.GetAddressOf());
            if (SUCCEEDED(hr)) hr = device->GetState(&state);
            if (FAILED(hr) || state != DEVICE_STATE_ACTIVE) {
                if (!recover) return FAILED(hr) ? hr : AUDCLNT_E_DEVICE_INVALIDATED;
                device.Reset();
            }
        }
        if (!device && FAILED(hr = enumerator.GetDefaultAudioEndpoint(eRender, eMultimedia, device.GetAddressOf())))
            return hr;
        wchar_t* id = nullptr;
        if (FAILED(hr = device->GetId(&id))) return hr;
        std::unique_ptr<wchar_t, decltype(&CoTaskMemFree)> deviceId(id, CoTaskMemFree);
        if (stream.IsOpen() && stream.id == id) return S_OK;
        stream.Reset();
        ResetEvent(audio_.Get());
        hr = stream.Open(*device.Get(), format_.Format, audio_.Get());
        if (FAILED(hr)) {
            stream.Reset();
            return hr;
        }
        stream.id.assign(id);
        resumeFrames_ = rampFrames_;
        missingFrames_ = 0;
        last_.fill(0);
        return S_OK;
    }

    HRESULT Run() {
        const auto hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
        if (FAILED(hr)) return hr;
        struct Apartment { ~Apartment() { CoUninitialize(); } } apartment;
        DWORD taskIndex = 0;
        struct Mmcss {
            HANDLE task;
            ~Mmcss() { if (task) AvRevertMmThreadCharacteristics(task); }
        } mmcss{AvSetMmThreadCharacteristicsW(L"Audio", &taskIndex)};
        ComPtr<IMMDeviceEnumerator> enumerator;
        auto status = CoCreateInstance(__uuidof(MMDeviceEnumerator), nullptr, CLSCTX_ALL,
            IID_PPV_ARGS(enumerator.GetAddressOf()));
        if (FAILED(status)) return status;
        DeviceSubscription subscription(*enumerator.Get(), *notifications_.Get());
        if (FAILED(status = subscription.Register())) return status;
        RenderStream stream;
        status = OpenDevice(*enumerator.Get(), stream, recoverInitial_);
        if (FAILED(status) && !recoverInitial_) return status;
        SetReady(S_OK);

        const HANDLE waits[] = {stopThread_.Get(), control_.Get(), notifications_->EventHandle(), audio_.Get()};
        auto unavailableSince = Clock::time_point{};
        auto retryAt = Clock::time_point{};
        bool rebind = false;
        for (;;) {
            const bool stopping = cancelled_.load(std::memory_order_acquire);
            const bool ended = eof_.load(std::memory_order_acquire);
            if (stopping && !stream.Running()) return S_OK;
            if (!stopping && (rebind || (!stream.IsOpen() && Clock::now() >= retryAt))) {
                rebind = false;
                status = OpenDevice(*enumerator.Get(), stream, true);
                if (!stream.IsOpen()) {
                    const auto now = Clock::now();
                    if (unavailableSince == Clock::time_point{}) unavailableSince = now;
                    if (now - unavailableSince >= 3s) return status;
                    retryAt = now + 150ms;
                }
            }
            if (started_.load(std::memory_order_acquire) && stream.IsOpen()) {
                const auto buffered = queue_.Readable();
                if (ended && !stream.Running() && buffered == 0) return S_OK;
                if (stream.Running() || buffered != 0) {
                    status = RenderPeriod(stream, stopping, ended);
                    if (status == S_FALSE) return S_OK;
                    if (FAILED(status)) {
                        if (stopping) return S_OK;
                        if (status != AUDCLNT_E_DEVICE_INVALIDATED && status != AUDCLNT_E_RESOURCES_INVALIDATED &&
                            status != AUDCLNT_E_SERVICE_NOT_RUNNING) return status;
                        const auto now = Clock::now();
                        if (unavailableSince == Clock::time_point{}) unavailableSince = now;
                        if (now - unavailableSince >= 3s) return status;
                        retryAt = now + 150ms;
                        stream.Reset();
                    } else {
                        unavailableSince = {};
                    }
                }
            }

            const auto wait = WaitForMultipleObjects(static_cast<DWORD>(std::size(waits)), waits, FALSE,
                !stream.IsOpen() ? 150 : stream.Running() ? 500 : INFINITE);
            if (wait == WAIT_OBJECT_0) return S_OK;
            if (wait == WAIT_OBJECT_0 + 2) rebind = true;
            if (wait == WAIT_FAILED) return HRESULT_FROM_WIN32(GetLastError());
        }
    }

    HRESULT RenderPeriod(RenderStream& stream, bool stopping, bool ended) noexcept {
        UINT32 padding = 0;
        HRESULT hr = stream.Padding(padding);
        if (FAILED(hr)) return hr;
        const auto remaining = stopping ? static_cast<UINT32>(fade_.size()) - fadePosition_ : queue_.Readable();
        if (stopping && remaining == 0 && silenceAfterFade_ < stream.Capacity()) {
            // Drive the shared engine past any resampler tail before Stop().
            const auto frames = std::min(stream.Capacity() - padding, stream.Capacity() - silenceAfterFade_);
            if (frames == 0) return S_OK;
            BYTE* output = nullptr;
            if (FAILED(hr = stream.Render().GetBuffer(frames, &output))) return hr;
            if (FAILED(hr = stream.Render().ReleaseBuffer(frames, AUDCLNT_BUFFERFLAGS_SILENT))) return hr;
            silenceAfterFade_ += frames;
            return S_OK;
        }
        if ((stopping || ended) && remaining == 0)
            return padding == 0 ? S_FALSE : S_OK;
        const auto available = stream.Capacity() - padding;
        const auto frames = (stopping || ended) ? std::min(available, remaining) : available;
        if (frames == 0) return S_OK;

        BYTE* output = nullptr;
        if (FAILED(hr = stream.Render().GetBuffer(frames, &output))) return hr;
        auto* samples = reinterpret_cast<std::int16_t*>(output);
        const auto received = queue_.Read(samples, frames);
        if (!stopping && !ended) {
            // Wake a blocked producer in batches. The audio event period is
            // shorter than the decoder's natural chunk size.
            reclaimedFrames_ += received;
            if (reclaimedFrames_ >= spaceWatermark_) {
                reclaimedFrames_ -= spaceWatermark_;
                SetEvent(space_);
            }
        }
        Mix(samples, frames, received, stopping);
        if (FAILED(hr = stream.Render().ReleaseBuffer(frames, 0))) return hr;
        return stream.Running() ? S_OK : stream.Start();
    }

    void Mix(std::int16_t* samples, UINT32 frames, UINT32 received, bool stopping) noexcept {
        const auto channels = format_.Format.nChannels;
        const auto volume = volume_.load(std::memory_order_relaxed);
        if (stopping && fadePosition_ == 0 && (missingFrames_ != 0 || resumeFrames_ != 0)) {
            fadeHold_ = true;
            std::copy_n(lastOutput_.begin(), channels, last_.begin());
        }
        auto* finalFrame = samples + (frames - 1) * channels;
        // Fast path: no per-frame envelope work during continuous playback.
        if (!stopping && received == frames && resumeFrames_ == 0 && missingFrames_ == 0) {
            std::copy_n(finalFrame, channels, last_.begin());
            if (volume != 1.0f)
                for (UINT32 i = 0; i < frames * channels; ++i)
                    samples[i] = static_cast<std::int16_t>(samples[i] * volume);
        } else {
            for (UINT32 frame = 0; frame < frames; ++frame) {
                const bool present = frame < received && !fadeHold_;
                float gain = volume;
                if (stopping) {
                    gain = (fadeHold_ ? 1.0f : volume) * fade_[fadePosition_++];
                } else if (present) {
                    if (missingFrames_ != 0) resumeFrames_ = rampFrames_;
                    missingFrames_ = 0;
                    if (resumeFrames_ != 0)
                        gain *= 1.0f - static_cast<float>(resumeFrames_--) / rampFrames_;
                } else {
                    gain *= 1.0f - static_cast<float>(missingFrames_) / rampFrames_;
                    missingFrames_ = std::min(missingFrames_ + 1, rampFrames_);
                }
                for (unsigned channel = 0; channel < channels; ++channel) {
                    auto& sample = samples[frame * channels + channel];
                    if (present) last_[channel] = sample;
                    sample = static_cast<std::int16_t>(last_[channel] * gain);
                }
            }
        }
        std::copy_n(finalFrame, channels, lastOutput_.begin());
    }

    RingBuffer queue_;
    std::mutex selection_;
    std::wstring selected_;
    std::atomic<float> volume_;
    const bool recoverInitial_;
    std::vector<float> fade_;
    const UINT32 spaceWatermark_;
    UINT32 reclaimedFrames_ = 0;
    UINT32 rampFrames_;
    UINT32 resumeFrames_;
    UINT32 fadePosition_ = 0;
    UINT32 silenceAfterFade_ = 0;
    UINT32 missingFrames_ = 0;
    std::array<std::int16_t, 8> last_{};
    std::array<std::int16_t, 8> lastOutput_{};
    bool fadeHold_ = false;
    WAVEFORMATEXTENSIBLE format_{};
    Event stopThread_{true};
    Event control_;
    Event audio_;
    ComPtr<Notifications> notifications_;
    // Owned by the managed playback object, which closes them after joining us.
    HANDLE ready_, space_, done_;
    std::atomic<bool> started_{false}, cancelled_{false}, eof_{false};
    std::atomic<HRESULT> readyStatus_{E_PENDING}, result_{E_PENDING};
    std::thread thread_;
};
} // namespace

#define AUDIO_API extern "C" __declspec(dllexport)

AUDIO_API HRESULT ae_create(int rate, int channels, const wchar_t* device, float volume, int recoverInitial,
    HANDLE ready, HANDLE space, HANDLE done, Engine** result) noexcept {
    if (!result || !device || !ready || !space || !done || rate < 8000 || rate > 384000 ||
        channels < 1 || channels > 8) return E_INVALIDARG;
    *result = nullptr;
    try {
        auto engine = std::make_unique<Engine>(rate, channels, device, volume, recoverInitial != 0, ready, space, done);
        const auto hr = engine->Launch();
        if (SUCCEEDED(hr)) *result = engine.release();
        return hr;
    } catch (const std::bad_alloc&) {
        return E_OUTOFMEMORY;
    } catch (...) {
        return E_FAIL;
    }
}

AUDIO_API void ae_destroy(Engine* engine) noexcept { delete engine; }
AUDIO_API void ae_start(Engine* engine) noexcept { engine->Start(); }
AUDIO_API void ae_stop(Engine* engine) noexcept { engine->Stop(); }
AUDIO_API void ae_complete(Engine* engine) noexcept { engine->Complete(); }
AUDIO_API HRESULT ae_ready_status(Engine* engine) noexcept { return engine->ReadyStatus(); }
AUDIO_API HRESULT ae_result(Engine* engine) noexcept { return engine->Result(); }
AUDIO_API void ae_volume(Engine* engine, float volume) noexcept { engine->SetVolume(volume); }
AUDIO_API UINT32 ae_write(Engine* engine, const void* data, UINT32 frames) noexcept { return engine->Write(data, frames); }
AUDIO_API HRESULT ae_device(Engine* engine, const wchar_t* device) noexcept {
    try { engine->Select(device); return S_OK; }
    catch (...) { return E_OUTOFMEMORY; }
}
