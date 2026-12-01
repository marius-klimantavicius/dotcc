#include <stdio.h>

int main(void)
{
    int value = 19;
    __asm__ __volatile__("" : : : "memory");
    __asm__("" : "+rm"(value));
    __asm__("" : "=r"(value) : "0"(value));
    __asm__ __volatile__("" : : "r"(value++) : "memory");
    printf("%d\n", value);
    return 0;
}
