#include <stdio.h>

typedef struct { int value; } __attribute__((aligned(64))) aligned_value;
typedef int int_value;
typedef long long_value;

struct qualified_member {
    int tag;
    const struct { long value; };
};

static int classify(int (x))
{
    __attribute__((__noreturn__)) extern void invalid_width(void)
        __attribute__((__error__("unexpected unsigned long width")));
    if (sizeof(unsigned long) != 8)
        invalid_width();

    int result = 0;
    switch (x) {
    case 0:
        ++result;
        __attribute__((__fallthrough__));
    default:
        result += 2;
    }
    return result;
}

int main(void)
{
    int left = 0;
    int right = 4;
    int when_zero = left++ ?: right++;
    int when_true = left++ ?: right++;
    struct qualified_member qualified = { .tag = 1, .value = 7 };
    printf("%zu %d %d %d %d %d %d %d\n", sizeof(aligned_value),
        _Generic((long_value)7, int_value: 1, long_value: 2, default: 3),
        _Generic((int_value)7, int_value: 1, long_value: 2, default: 3),
        classify(0), when_zero, when_true, left, right);
    printf("%ld\n", qualified.value);
    return 0;
}
