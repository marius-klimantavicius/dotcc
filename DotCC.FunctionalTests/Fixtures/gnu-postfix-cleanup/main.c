#include <stdio.h>

static int trace;

static void number(int *value) { trace = trace * 10 + *value; }
static void pointer(int **value) { trace = trace * 10 + **value + 1; }
typedef int pair[2];
static void cleanup_pair(pair *value) { trace = trace * 10 + (*value)[1]; }

static void guarded(void)
{
    int first __attribute__((cleanup(number))) = 1,
        *second __attribute__((cleanup(pointer))) = &first,
        last __attribute__((cleanup(number))) = 3;
    for (int i __attribute__((cleanup(number))) = 4; i == 4; i++)
        break;
}

static int constant_only(int number)
{
    if (!__builtin_constant_p(number))
        return number;
    extern void invalid(void) __attribute__((error("constant-only body reached")));
    if (!number)
        invalid();
    return 0;
}

static int exit_cleanup(int skip)
{
    if (!skip) {
recovered:
        return trace;
    }
    {
        int value __attribute__((cleanup(number))) = 7;
        goto recovered;
    }
}

int main(void)
{
    {
        pair __attribute__((cleanup(cleanup_pair))) values = { 8, 9 };
        const __auto_type first = values[0];
        if (first != 8)
            return 1;
    }
    if (trace != 9)
        return 2;
    trace = 0;
    guarded();
    int selected = ({ int result;
        switch (trace) {
        case 4321: result = 9; break;
        default: result = 0; break;
        }
        result;
    });
    printf("%d %d %d\n", trace, selected, constant_only(7));
    trace = 0;
    if (exit_cleanup(1) != 7 || trace != 7) return 4;
    trace = 0;
    int captured = ({
        int local __attribute__((cleanup(number))) = 5;
        local + trace;
    });
    if (captured != 5 || trace != 5)
        return 3;
    return 0;
}
