#include <stdarg.h>
#include <stdio.h>

#ifdef __dotcc__
typedef __dotcc_unmanaged_va_list cursor;
#else
typedef va_list cursor;
#endif

struct format_args {
    const char *format;
    cursor *args;
};

typedef struct { unsigned value; } argument;

static int read_twice(struct format_args *input)
{
    cursor copy;
    va_copy(copy, *input->args);
    int copy_value = va_arg(copy, int);
    va_end(copy);
    return copy_value + va_arg(*input->args, int);
}

static int format(const char *text, ...)
{
    cursor args;
    va_start(args, text);
    struct format_args input = { text, &args };
    int result = read_twice(&input) + va_arg(args, int);
    va_end(args);
    return result;
}

static unsigned read_aggregate(const char *text, ...)
{
    cursor args;
    va_start(args, text);
    argument result = va_arg(args, argument);
    va_end(args);
    return result.value;
}

int main(void)
{
    printf("%d\n", format("%d %d", 16, 10));
    return read_aggregate("", (argument){ 0x12345678 }) != 0x12345678;
}
