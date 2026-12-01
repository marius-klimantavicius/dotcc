#include <stdio.h>

#define adjust(value) ({ \
    __label__ done, unchanged; \
    int number = (value); \
    if (number == 0) goto unchanged; \
    if (number < 0) goto done; \
    number += 3; \
    goto done; \
unchanged: \
    number = 9; \
done: \
    number; \
})

static int escape(int n)
{
    if (n && ({ if (n < 0) goto negative; n < 2; })) return 1;
    return 0;
negative:
    return -1;
}

static int access_result(int fail)
{
    return ({
        __label__ fault;
        int result = 5;
        if (fail) { goto fault; }
        if (0) { fault: result = -14; }
        result;
    });
}

extern int unavailable(void);

static int disabled_mmu_path(int fault)
{
    if (0) {
        if (fault) goto unlock;
        return unavailable();
unlock:
        return 9;
    }
    return 3;
}

static int report_once(int *count)
{
    if (({ _Bool warn = 1; (*count)++; __builtin_expect(warn, 0); }))
        return 7;
    return unavailable();
}

static inline int disabled(int *arg) { return 0; }
static int *side_effect(int *count) { ++*count; return count; }
static int selected(int *count)
{
    if (disabled(side_effect(count))) return unavailable();
    return 9;
}

int main(void)
{
    int count = 0;
    if (selected(&count) != 9 || count != 1) return 4;
    count = 0;
    if (disabled_mmu_path(1) != 3 || report_once(&count) != 7 || count != 1) return 3;
    if (access_result(0) != 5 || access_result(1) != -14) return 2;
    int a = adjust(-1);
    int b = adjust(0);
    int c = adjust(2);
    printf("%d %d %d\n", a, b, c);
    printf("%d %d %d\n", escape(0), escape(-1), escape(1));
    return 0;
}
