#include <stdio.h>

static void *position;
static int calls;

static void **slot(void)
{
    ++calls;
    return &position;
}

int main(void)
{
    unsigned char body[8] = {0};
    void *base = body;
    position = base + 1;
    *slot() += 2;
    void *old = (*slot())++;
    void *next = --position;
    void *copied = __builtin_memcpy(base + 6, old - 2, 1);
    __atomic_thread_fence(__ATOMIC_ACQUIRE);
    printf("%ld %ld %ld %d\n", old - base, next - base, copied - base, calls);
    return 0;
}
