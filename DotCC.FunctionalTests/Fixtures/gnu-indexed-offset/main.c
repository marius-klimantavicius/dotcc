#include <stdio.h>

enum hint;
enum hint { DIRECT = 0, ELSEWHERE = 200 } __attribute__((__packed__));
enum signed_hint { LOW = -144, HIGH = 300 } __attribute__((packed));
enum byte_mode { MODE = 200 } __attribute__((__mode__(__QI__)));
enum context { HYPERVISOR = (unsigned long)-32 };
enum { MASK = 0xffffffffULL << 32, NEXT = MASK + 1 };

struct cell { int value; enum hint kind; };
struct row { int prefix; struct cell cells[4]; };

_Static_assert(sizeof(enum hint) == 1, "byte enum");
_Static_assert(sizeof(enum signed_hint) == 2, "signed halfword enum");
_Static_assert(sizeof(enum byte_mode) == 1, "byte mode");
_Static_assert(sizeof(enum context) == 8, "wide enum");
_Static_assert(HYPERVISOR == (unsigned long)-32, "wide enum value");
_Static_assert(NEXT == (0xffffffffULL << 32) + 1, "wide anonymous enum value");
_Static_assert(__builtin_offsetof(struct row, cells[1].kind) == 16, "constant index");

static enum hint *const member_offset = &((struct row *)0)->cells[1].kind;

int main(void)
{
    int at = 2;
    if ((size_t)member_offset != 16 ||
        (size_t)&((struct row *)0)->cells[at++].kind != 24 || at != 3) return 1;
    int index = 2;
    size_t offset = __builtin_offsetof(struct row, cells[index++].kind);
    printf("%zu %d\n", offset, index);
    return 0;
}
