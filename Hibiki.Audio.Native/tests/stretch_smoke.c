/* Loads the wrapper, stretches a tone and checks that something sensible comes out. */
#include <math.h>
#include <stdio.h>
#include <stdlib.h>

#include "hibiki_stretch.h"

#define RATE 48000
#define BLOCK 512

#define CHECK(condition) \
    do { if (!(condition)) { fprintf(stderr, "failed, line %d: %s\n", __LINE__, #condition); return 1; } } while (0)

static float tone(long frame) { return 0.5f * (float)sin(2.0 * 3.14159265358979 * 440.0 * frame / RATE); }

int main(void) {
    CHECK(hbk_st_abi_version() == HBK_ST_ABI_VERSION);
    CHECK(hbk_st_create(0, RATE) == NULL);

    hbk_st* stretcher = hbk_st_create(1, RATE);
    CHECK(stretcher != NULL);

    const int lead = hbk_st_lead(stretcher, 1.0);
    CHECK(lead > 0 && hbk_st_lead(stretcher, 2.0) > lead);

    float* input = (float*)malloc((size_t)lead * sizeof(float));
    CHECK(input != NULL);
    long fed = 0;
    for (int i = 0; i < lead; i++) input[i] = tone(fed++);
    hbk_st_prime(stretcher, input, lead, 1.0);
    free(input);

    float block[BLOCK], output[BLOCK];
    double energy = 0.0;
    for (int n = 0; n < 40; n++) {
        for (int i = 0; i < BLOCK; i++) block[i] = tone(fed++);
        hbk_st_process(stretcher, block, BLOCK, output, BLOCK, 1.0);
        for (int i = 0; i < BLOCK; i++) {
            CHECK(isfinite(output[i]));
            energy += (double)output[i] * output[i];
        }
    }

    /* The level of the tone, 0.5 / sqrt(2), to within a quarter. */
    const double rms = sqrt(energy / (40.0 * BLOCK));
    CHECK(rms > 0.26 && rms < 0.45);

    hbk_st_destroy(stretcher);
    hbk_st_destroy(NULL);
    puts("stretch_smoke passed");
    return 0;
}
