#include <stdio.h>

static const int enabled = 1;
_Static_assert(__alignof__(char *) - 4 + sizeof(char *) == 12, "pointer size expression");
_Static_assert(sizeof(char *) - 4 == 4, "subtract from sizeof");
_Static_assert(sizeof((char *)-4) == 8, "cast inside sizeof");

#define size_code(width) ({ \
    int code = -1; \
    if ((width) == sizeof(char)) code = 1; \
    else if ((width) == sizeof(int)) code = 2; \
    code; \
})

static inline int power_of_two(unsigned long value)
{
    return value - 1 < (value ^ (value - 1));
}

static int guarded_size(void)
{
    const int code = size_code(sizeof(int));
    short offset = sizeof(int);
    extern void invalid(void) __attribute__((error("unexpected size or disabled guard")));
    if (code < 0 || !enabled || offset != sizeof(int) || !power_of_two(sizeof(char *)) || ((unsigned long)(void *)256 & 1))
        invalid();
    switch (enabled) {
    case 1:
        code;
        __attribute__((fallthrough));
    case 2:
        return code;
    default:
        invalid();
        return 0;
    }
}

struct pool { unsigned flags; };
static inline struct pool *disabled_pool(int index) { return (void *)0; }
static inline int disabled_feature(struct pool *p) { return p && (p->flags & 0); }
extern void unsupported_feature(void);

static int lookup(int index)
{
    struct pool *pool = disabled_pool(index);
    if (__builtin_expect(!!pool, 0) || disabled_feature(pool)) unsupported_feature();
    struct pool enabled_pool = { 1 };
    struct pool *changed;
    changed = disabled_pool(index);
    if (changed) unsupported_feature();
    changed = &enabled_pool;
    int enabled_again = 0;
    if (index) enabled_again = 0;
    if (enabled_again) unsupported_feature();
    if (!changed) return 0;
    return changed->flags;
}

static int calls;

static void record(int amount)
{
    calls += amount;
}

static void record_if(int enabled)
{
    if (enabled)
        return record(3);
    return (record(1), record(2));
}

static inline int select_value(int value)
{
    extern void invalid_choice(void) __attribute__((error("unexpected inline argument")));
    if (value > 4)
        invalid_choice();
    switch (value) {
    case 3:
    case 4:
        return value;
    default:
        invalid_choice();
        return 0;
    }
}

static inline int inline_value(const int value)
{
    extern void invalid_inline(void) __attribute__((error("expected inline constant")));
    if (!__builtin_constant_p(value))
        invalid_inline();
    return select_value(value);
}

static inline int forward_value(const int value)
{
    return inline_value(value);
}

static inline int addressable(const int value)
{
    return __builtin_constant_p(value);
}

int main(int argc, char **argv)
{
    extern int missing_in_disabled_configuration(void);
    extern const int missing_data;
    if (__builtin_expect((argc & 0) != 0, 0))
        return missing_in_disabled_configuration();
    const int *address = (0 & argc) ? &missing_data : &enabled;
    if (address != &enabled || (0 && missing_in_disabled_configuration())) return 8;
    int effects = 0;
    if ((effects++ & 0) || effects != 1) return 9;
    if (__builtin_expect(0, ++effects) || effects != 2) return 10;
    if (lookup(argc) != 1) return 11;
    record_if(0);
    record_if(1);
    int (*probe)(int) = addressable;
    printf("%d %d %d %d\n", guarded_size(), calls, forward_value(3) + forward_value(4), probe(argc));
    return 0;
}
