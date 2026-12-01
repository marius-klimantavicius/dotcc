#include <stdio.h>

struct sample {
    union {
        unsigned char code;
        unsigned char alternate;
    } __attribute__((packed, aligned(2)));
    unsigned char next;
};

struct mixed {
    unsigned char lead;
    unsigned int value __attribute__((packed));
    unsigned char next;
};

enum variant { VISIBLE = 11 };

static unsigned short shadowed_tag(void)
{
    static const struct variant {
        unsigned short code;
    } status = { .code = 12 };
    const struct variant *entry = &status;
    return entry->code;
}

static int read_record(struct sample * __attribute__((__aligned__(1))) *slot)
{
    return (*slot)->code + (*slot)->next;
}

_Static_assert(sizeof(struct sample) == 4, "aligned anonymous member");
_Static_assert(__builtin_offsetof(struct sample, next) == 2, "member offset");
_Static_assert(sizeof(struct mixed) == 6, "individually packed member");
_Static_assert(__builtin_offsetof(struct mixed, value) == 1, "packed offset");

int main(void)
{
    struct sample value = { .code = 2, .next = 5 };
    struct sample *slot = &value;
    struct mixed mixed = { .lead = 1, .value = 2, .next = 4 };
    enum variant original = VISIBLE;
    printf("%d %u %u %d\n", read_record(&slot), mixed.lead + mixed.value + mixed.next, shadowed_tag(), (int)original);
    return 0;
}
