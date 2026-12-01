#include <stddef.h>
#include <stdio.h>

struct empty { };
typedef union { } empty_union;

struct sample {
    char tag; ;
    struct empty placeholder;
    empty_union alternate;
    char value;
};

static inline __attribute__((__gnu_inline__)) __attribute__((__unused__)) struct sample *identity(struct sample *p)
{
    return p;
}

static int visits;
static struct empty *address(struct sample *sample)
{
    ++visits;
    return &sample->placeholder;
}

static struct empty empty_value(void) { ++visits; return (struct empty){}; }

int main(void)
{
    struct sample value = { .tag = 7, .value = 19 };
    *address(&value) = empty_value();
    value.placeholder = (struct empty){};
    if (visits != 2 || value.value != 19 || (void *)&value.placeholder != (void *)&value.value) return 1;
    __const__ __signed__ char delta = -3;
    __volatile__ int result = identity(&value)->value + delta;
    printf("%zu %zu %zu %zu %zu %zu %d\n", sizeof(struct empty), sizeof(empty_union),
           sizeof(struct { _Static_assert(sizeof(char) == 1, "byte width"); }),
           sizeof(struct sample), offsetof(struct sample, placeholder),
           offsetof(struct sample, value), result);
    return 0;
}
