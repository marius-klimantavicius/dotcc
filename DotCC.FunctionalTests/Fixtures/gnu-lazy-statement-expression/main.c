#include <stdio.h>

int main(void)
{
    struct { int v; } item = { 3 };
    int *field = &item.v;
    if (item.v && ({ item.v++; item.v != 4; })) return 1;
    if (*field != 4) return 2;
    struct { int values[2]; } fsid = { { 0, 2 } };
    if (item.v && ({ int value = fsid.values[1]; value == 0; })) return 3;
    if (fsid.values[0] != 0) return 4;
    int n = 3;
    int *address = &n;
    for (int i = 0; i < 2; ++i) {
        int result = i ? ({ ++n; n * 2; }) : 9;
        i && ({ ++n; n; });
        printf("%d %d\n", result, *address);
    }
    do {
        if (n == 5) continue;
        printf("%d\n", n);
    } while (({ ++n; *address < 7; }));
    for (; *address < 9; ({ ++n; n; })) {
        if (n == 7) continue;
        printf("%d\n", n);
    }
    return 0;
}
