#include <stdio.h>

typedef union {
    int *number;
    unsigned char *text;
} argument __attribute__((__transparent_union__));

static int equals(argument value, void *expected)
{
    return (void *)value.number == expected;
}

int main(void)
{
    int number = 17;
    unsigned char letter = 'A';
    int (*accept)(argument, void *) = equals;
    printf("%d %d %d %d\n", equals(&number, &number), (*accept)(&letter, &letter),
        equals(0, 0), equals((void *)&letter, &letter));
    return 0;
}
