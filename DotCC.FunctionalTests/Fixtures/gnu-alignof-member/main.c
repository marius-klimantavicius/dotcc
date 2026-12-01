#include <stddef.h>
#include <stdio.h>

struct packet {
    unsigned used;
    union __attribute__((packed)) {
        unsigned short code;
        struct __attribute__((packed)) {
            unsigned char flags;
            unsigned short length;
        };
    };
    unsigned char payload[] __attribute__((aligned(64))) __attribute__((counted_by(used)));
};

struct item { unsigned long a, b; };
typedef struct item aligned_item __attribute__((aligned(sizeof(struct item))));

struct pair {
    unsigned char flag;
    aligned_item items[2];
};

static int calls;

static struct packet *packet(void)
{
    ++calls;
    return (void *)0;
}

int main(void)
{
    size_t payload_align = __alignof__(packet()->payload);
    size_t length_align = __alignof__(packet()->length);
    printf("%zu %zu %zu %zu %d\n", payload_align, length_align,
        offsetof(struct packet, length), offsetof(struct packet, payload), calls);
    printf("%zu %zu %zu\n", sizeof(aligned_item), __alignof__(aligned_item), offsetof(struct pair, items));
    return 0;
}
