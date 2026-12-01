#include <stdio.h>

static int classify(unsigned value)
{
    int result = 0;
    switch (value) {
    case 0:
        result = 10;
    case 3 ... 7:
        result += 1;
        break;
    case 1000 ... 1000000:
        result = 2;
        break;
    default:
        result = -1;
    }
    return result;
}

int main(void)
{
    unsigned __int128 wide = (unsigned __int128)1 << 64;
    printf("%d %d %d %d %d\n", classify(0), classify(3), classify(7),
           classify(1000000), wide ? classify(8) : 0);
    return 0;
}
