#include <stdio.h>

typedef __builtin_va_list builtin_cursor;

static int read_twice(int first, ...)
{
    builtin_cursor args, copy;
    __builtin_va_start(args, first);
    __builtin_va_copy(copy, args);
    first += __builtin_va_arg(args, int) + __builtin_va_arg(copy, int);
    __builtin_va_end(copy);
    __builtin_va_end(args);
    return first;
}

int main(void)
{
    printf("%d\n", read_twice(3, 7));
    return 0;
}
