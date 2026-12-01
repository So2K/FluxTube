#include <immintrin.h>
#include <stdint.h>

static __forceinline __m256i fold256_epi16(__m256i v)
{
    const __m256i aLo = _mm256_set1_epi16((short)('A' - 1));
    const __m256i aHi = _mm256_set1_epi16((short)('Z' + 1));
    const __m256i cLo = _mm256_set1_epi16((short)(0x0410 - 1));
    const __m256i cHi = _mm256_set1_epi16((short)(0x042F + 1));
    const __m256i bit20 = _mm256_set1_epi16((short)0x0020);
    const __m256i yoUp = _mm256_set1_epi16((short)0x0401);
    const __m256i yoLo = _mm256_set1_epi16((short)0x0451);
    const __m256i yeLo = _mm256_set1_epi16((short)0x0435);

    __m256i isAscii = _mm256_and_si256(_mm256_cmpgt_epi16(v, aLo), _mm256_cmpgt_epi16(aHi, v));
    __m256i isCyr   = _mm256_and_si256(_mm256_cmpgt_epi16(v, cLo), _mm256_cmpgt_epi16(cHi, v));
    __m256i add32   = _mm256_and_si256(_mm256_or_si256(isAscii, isCyr), bit20);
    __m256i folded  = _mm256_add_epi16(v, add32);

    __m256i isYo    = _mm256_or_si256(_mm256_cmpeq_epi16(folded, yoUp), _mm256_cmpeq_epi16(folded, yoLo));
    return _mm256_blendv_epi8(folded, yeLo, isYo);
}

static __forceinline uint16_t fold_scalar_u16(uint16_t c)
{
    if ((uint32_t)(c - 'A') <= ('Z' - 'A') || (uint32_t)(c - 0x0410) <= (0x042F - 0x0410))
        return (uint16_t)(c + 0x20);
    if (c == 0x0401 || c == 0x0451)
        return 0x0435;
    return c;
}

int __cdecl flux_scan_avx2(
    const uint16_t* hPtr,
    int hLen,
    const uint16_t* nPtr,
    int nLen,
    int* outNextIdx)
{
    int limit = hLen - nLen;
    int simdEnd = limit - 15;
    const __m256i vFirst = _mm256_set1_epi16((short)nPtr[0]);
    const __m256i vLast  = _mm256_set1_epi16((short)nPtr[nLen - 1]);
    int i = 0;

    for (; i <= simdEnd; i += 16)
    {
        if (i + 64 < hLen)
            _mm_prefetch((const char*)(hPtr + i + 64), _MM_HINT_T0);

        __m256i b0 = fold256_epi16(_mm256_loadu_si256((const __m256i*)(hPtr + i)));
        __m256i eq = _mm256_cmpeq_epi16(b0, vFirst);
        if (nLen > 1)
        {
            __m256i b1 = fold256_epi16(_mm256_loadu_si256((const __m256i*)(hPtr + i + nLen - 1)));
            eq = _mm256_and_si256(eq, _mm256_cmpeq_epi16(b1, vLast));
        }

        uint32_t mask = (uint32_t)_mm256_movemask_epi8(eq);
        while (mask != 0)
        {
            unsigned long bit = 0;
            _BitScanForward(&bit, mask);
            int lane = (int)(bit >> 1);
            const uint16_t* cand = hPtr + i + lane;
            int ok = 1;
            for (int k = 1; k < nLen - 1; k++)
            {
                if (fold_scalar_u16(cand[k]) != nPtr[k])
                {
                    ok = 0;
                    break;
                }
            }
            if (ok)
            {
                _mm256_zeroupper();
                *outNextIdx = i;
                return 1;
            }
            mask &= ~(3u << (lane << 1));
        }
    }

    _mm256_zeroupper();
    *outNextIdx = i;
    return 0;
}
