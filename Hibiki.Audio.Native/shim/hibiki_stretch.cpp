#include "hibiki_stretch.h"

#include <cmath>
#include <new>

#include "signalsmith-stretch/signalsmith-stretch.h"

namespace {

// The library reads inputs[channel][frame]; these give that view of interleaved samples without copying them.
struct InputChannel {
    const float* samples;
    int channels;

    // A bad sample would stay in the stretcher's spectrum.
    float operator[](int frame) const {
        const float sample = samples[static_cast<std::ptrdiff_t>(frame) * channels];
        return std::isfinite(sample) ? sample : 0.0f;
    }
};

struct Input {
    const float* samples;
    int channels;

    InputChannel operator[](int channel) const { return {samples + channel, channels}; }
};

struct OutputChannel {
    float* samples;
    int channels;

    float& operator[](int frame) const { return samples[static_cast<std::ptrdiff_t>(frame) * channels]; }
};

struct Output {
    float* samples;
    int channels;

    OutputChannel operator[](int channel) const { return {samples + channel, channels}; }
};

}  // namespace

struct hbk_st {
    signalsmith::stretch::SignalsmithStretch<float> stretch;
    int channels = 0;
};

int32_t hbk_st_abi_version(void) { return HBK_ST_ABI_VERSION; }

hbk_st* hbk_st_create(int32_t channels, int32_t sample_rate) {
    if (channels < 1 || sample_rate < 1) return nullptr;

    // No exception may cross the C boundary.
    try {
        auto* stretcher = new hbk_st();
        try {
            stretcher->channels = channels;
            stretcher->stretch.presetDefault(channels, static_cast<float>(sample_rate));
        } catch (...) {
            delete stretcher;
            return nullptr;
        }
        return stretcher;
    } catch (...) {
        return nullptr;
    }
}

void hbk_st_destroy(hbk_st* stretcher) { delete stretcher; }

int32_t hbk_st_lead(const hbk_st* stretcher, double speed) {
    return stretcher->stretch.outputSeekLength(static_cast<float>(speed));
}

void hbk_st_prime(hbk_st* stretcher, const float* input, int32_t frames, double pitch) {
    stretcher->stretch.setTransposeFactor(static_cast<float>(pitch));
    stretcher->stretch.outputSeek(Input{input, stretcher->channels}, frames);
}

void hbk_st_process(hbk_st* stretcher, const float* input, int32_t input_frames,
                    float* output, int32_t output_frames, double pitch) {
    stretcher->stretch.setTransposeFactor(static_cast<float>(pitch));
    stretcher->stretch.process(Input{input, stretcher->channels}, input_frames,
                               Output{output, stretcher->channels}, output_frames);
}
