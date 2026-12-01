#include <stdio.h>

extern unsigned int invalid_size;
extern int unavailable(void);
extern void invalid_access(void) __attribute__((noreturn));

struct counter { int value; };
struct node { struct node *next; };

static int atomic_fetch_add(int amount, struct counter *counter)
{
    int previous = counter->value;
    counter->value += amount;
    return previous;
}

static unsigned update(unsigned *value) { return ++*value; }

static int locked;
static int acquire(void) { ++locked; return 0; }
static const int conditional = 0;

static int in_guard(void)
{
    for (; acquire() || !conditional; ({ goto leave; }))
        if (0) { leave: break; } else return 42;
}

static int check(unsigned command)
{
    if (in_guard() != 42 || locked != 1) return -1;
    switch (command) {
    case 4:
        if (acquire() || !conditional) break;
        return unavailable();
    }
    if (locked != 2) return -2;
    int v = 0;
    int array[] = {2, 4, 8};
    int *first, *second;
    for (first = ({ array; }), second = ({ first + 1; });
         second != array + 3; first = second, ++second)
        v += *first;
    do { ++v; } while (0 && unavailable());
    switch (sizeof(unsigned)) {
    case 4: { ++v; break; } {}
    default: invalid_access();
    }
    switch (command) {
    case (sizeof(unsigned) == sizeof(unsigned[1]) ? sizeof(unsigned) : invalid_size):
        ++v;
        break;
    }
    for (; ; ({ goto done; }))
        if (0) { done: break; }
        else { ++v; continue; }

    struct counter counter = {40};
    struct node node = { .next = ({ &node; }) };
    if (atomic_fetch_add(2, &counter) != 40 ||
        (char *)(update + 3) != (char *)(void *)update + 3 ||
        node.next != &node)
        return 0;
    return v + (int)update(&counter.value);
}

int main(void)
{
    int result = check(4);
    printf("%d\n", result);
    return result != 53;
}
