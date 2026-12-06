/* The one translation unit that holds miniaudio's implementation. The MA_NO_* choices are set by CMake for this and
   for hibiki_miniaudio.c alike, because struct layouts depend on them. */
#define MINIAUDIO_IMPLEMENTATION
#include "miniaudio.h"

#include "hbk_atomic.h"

ma_uint32 hbk_atomic_load_32(ma_uint32* value) { return ma_atomic_load_32(value); }
void hbk_atomic_store_32(ma_uint32* value, ma_uint32 new_value) { ma_atomic_store_32(value, new_value); }
ma_uint64 hbk_atomic_load_64(ma_uint64* value) { return ma_atomic_load_64(value); }
void hbk_atomic_store_64(ma_uint64* value, ma_uint64 new_value) { ma_atomic_store_64(value, new_value); }
void hbk_atomic_add_64(ma_uint64* value, ma_uint64 amount) { ma_atomic_fetch_add_64(value, amount); }
