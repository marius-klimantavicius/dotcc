#include <stdio.h>

typedef int (*handler)(void);

static int unavailable(void) { return -1; }
static int implemented(void) { return 7; }

static void *const dispatch[6] = {
    [0 ... 5] = unavailable,
    [2] = implemented,
};

typedef int initializer_row[];
static const initializer_row inferred = { [0 ... 2] = 3 };
_Static_assert(sizeof(inferred) == 3 * sizeof(int), "complete inferred typedef");

static int pending[];
static int pending[3] = { 4, 5, 6 };

struct file { int descriptor; };
struct holder { struct file *holder; };
struct entry { int count; int flags; };
struct table { struct entry entries[3]; int grid[2][2]; };

static const struct entry defaults[] = { [0 ... 2] = { .count = 4, .flags = 2 } };
static const struct table updates = {
    .entries[1] = { .count = 14 },
    .entries[1].flags = 3,
    .grid[1][0] = 8,
    .grid[1][1] = 11,
};

static int next(void)
{
    static __attribute__((unused)) int count;
    return ++count;
}

int main(void)
{
    struct file file = { 13 };
    struct holder handle = { &file };
    if (defaults[1].count != 4 || defaults[2].flags != 2 || updates.entries[1].count != 14
        || updates.entries[1].flags != 3 || updates.grid[1][0] != 8 || updates.grid[1][1] != 11)
        return 1;
    printf("%d %d %d %d %d %d %d\n", ((handler)dispatch[0])(), ((handler)dispatch[2])(),
           ((handler)dispatch[5])(), next(), inferred[2], pending[2], handle.holder->descriptor);
    return 0;
}
