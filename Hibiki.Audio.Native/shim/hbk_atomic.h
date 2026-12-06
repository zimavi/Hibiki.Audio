/* miniaudio's atomic helpers are macros that exist only where its implementation is compiled, so the wrapper gets
   them through these functions, defined in miniaudio_impl.c. */
#ifndef HBK_ATOMIC_H
#define HBK_ATOMIC_H

#include <stdint.h>

#include "miniaudio.h"

ma_uint32 hbk_atomic_load_32(ma_uint32* value);
void hbk_atomic_store_32(ma_uint32* value, ma_uint32 new_value);
ma_uint64 hbk_atomic_load_64(ma_uint64* value);
void hbk_atomic_store_64(ma_uint64* value, ma_uint64 new_value);
void hbk_atomic_add_64(ma_uint64* value, ma_uint64 amount);

#endif
