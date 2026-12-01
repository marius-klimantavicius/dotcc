#include <limits.h>
#include <stdio.h>

int main(void)
{
    unsigned char narrow;
    if (!__builtin_add_overflow(250, 10u, &narrow) || narrow != 4)
        return 1;

    unsigned int underflow;
    if (!__builtin_sub_overflow(0u, 9, &underflow) || underflow != (unsigned int)-9)
        return 2;

    long product;
    if (__builtin_mul_overflow(-3, 7u, &product) || product != -21)
        return 3;

    unsigned long wrapped;
    if (!__builtin_mul_overflow(ULONG_MAX, ULONG_MAX, &wrapped) || wrapped != 1)
        return 4;

    int effects = 0;
    __builtin_prefetch((++effects, &product), 0, 2);
    if (effects != 1 || __builtin_ffs(0) != 0 || __builtin_ffs(-8) != 4 || __builtin_strcmp("x", "x") != 0)
        return 5;
    printf("%u %ld %lu\n", (unsigned int)narrow, product, wrapped);
    return 0;
}
