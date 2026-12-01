#include <stdio.h>

#define known_nonnegative(value) \
    (__builtin_constant_p((long long)(value) >= 0) && (long long)(value) >= 0)
#define signed_type(value) (((__typeof__(value))-1) < (__typeof__(value))1)
#define sign_use(value) (signed_type(value) ? (2 + known_nonnegative(value)) \
    : (1 + 2 * (sizeof(value) < 4)))
#define checked_min(left, right) ({ \
    __auto_type a = (left); \
    __auto_type b = (right); \
    extern void signedness_error(void) __attribute__((error("signedness mismatch"))); \
    if (!(sign_use(a) & sign_use(b))) signedness_error(); \
    a < b ? a : b; \
})

static unsigned long smaller(unsigned long n)
{
    return checked_min(1 << 2, n);
}

int main(void)
{
    printf("%lu %lu\n", smaller(1), smaller(8));
    return 0;
}
