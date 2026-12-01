#include <stdio.h>

_Static_assert(__builtin_clzll(512) == 54, "constant leading zeros");
_Static_assert(__builtin_ctz(512) == 9, "constant trailing zeros");
_Static_assert(__builtin_popcount(-1) == 32, "32-bit operand width");
_Static_assert(__builtin_bswap16(0x1234) == 0x3412, "constant byte order");
_Static_assert(__builtin_strlen("a" "\0bc") == 1, "literal length to first null");
_Static_assert(__builtin_strcmp("<", ">") < 0, "literal comparison sign");
_Static_assert(__builtin_strcmp("a\0b", "a\0c") == 0, "literal comparison ends at null");

struct checked_members {
    _Static_assert(sizeof(unsigned char) == 1, "member assertion");
    unsigned char value;
};
_Static_assert(sizeof(struct checked_members) == 1, "assertion adds no storage");

static int select_value(int flag)
{
    if (flag)
        return 1;
    else if (0)
        return 2;
    return 3;
}

typedef int callback(int);
static int twice(int n) { return n * 2; }
typedef int *pointer_row[3];
static pointer_row rows[2] __attribute__((aligned(16))) = {};

static unsigned read_unsigned(unsigned *value) { return *value; }
static int read_signed(int *value) { return *value; }
static int variable_shift(int value) { return value; }

#define WIDTH(value) (__builtin_constant_p(value) ? (63 - __builtin_clzll(value)) : variable_shift(value))
int main(void)
{
    callback *pointer = twice;
    typeof(*pointer) *copy = pointer;
    typeof(pointer) *slot = &copy;
    volatile int displacement = 0;
    if ((twice + displacement)(3) != 6) return 4;
    int signed_values[] = { -1 };
    struct { unsigned values[2]; } record = { { 3, 4 } };
    if (read_unsigned(signed_values) != ~0u || read_signed(record.values) != 3) return 5;
    volatile unsigned mask = ~0u;
    if ((mask & ~((1 << (WIDTH(4095) + 1)) - 1 | (1 << (WIDTH(4095) + 1)))) != 0xffffe000u) return 6;
    int eight = 8;
    rows[1][2] = &eight;
    if ((*slot)(3) != 6 || rows[1][0] || *rows[1][2] != 8 || sizeof(rows) != 6 * sizeof(int *)) return 3;
    const char name[] = "linux";
    if (__builtin_strlen(name) != 5) return 1;
    if (select_value(1) != 1 || select_value(0) != 3) return 2;
    const int initial = 3;
    __auto_type value = initial;
    __builtin_choose_expr(__builtin_types_compatible_p(const int, int), value, value) = 7;
    int selected = __builtin_choose_expr(__builtin_constant_p(2 + 3), 9, ++value);
    int pointers = __builtin_types_compatible_p(const int *, int *);
    printf("%d %d %d %zu\n", value, selected, pointers, __alignof__(int));
    return 0;
}
