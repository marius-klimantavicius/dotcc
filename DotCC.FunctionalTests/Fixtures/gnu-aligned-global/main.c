#include <stdio.h>
#include <stdint.h>
#include <stdatomic.h>

static __attribute__((aligned(64))) _Atomic unsigned long counters[9];
static _Atomic unsigned long *active = &counters[7];
static __attribute__((aligned(32))) int scalar = 5;
struct wide_alignment { int value; } __attribute__((aligned(256)));
static struct wide_alignment values[2] = {{1}, {2}};

_Static_assert(sizeof(struct wide_alignment) == 256, "over-aligned element extent");
_Static_assert(__alignof__(struct wide_alignment) == 256, "over-aligned type");

int main(void) {
    struct wide_alignment local = {7};
    if ((uintptr_t)&local % 256 || (uintptr_t)&values[1] % 256 ||
        local.value != 7 || values[1].value != 2)
        return 1;
    active[0] += 13;
    active[1] += 7;
    printf("%lu %lu %lu %d %d\n", (unsigned long)sizeof(counters),
        counters[7], counters[8], (int)((uintptr_t)counters % 64),
        (int)((uintptr_t)&scalar % 32));
    return scalar - 5;
}
