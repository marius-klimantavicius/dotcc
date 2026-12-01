#include <stddef.h>
#include <stdio.h>

struct frame { int code; char bytes[7]; int trailer; };
static struct frame buffer;
static int calls;

static char *with_effect(void)
{
    ++calls;
    return buffer.bytes;
}

static size_t member_extent(struct frame *frame)
{
    return __builtin_dynamic_object_size(frame->bytes, 1);
}

int main(void)
{
    size_t whole = __builtin_object_size(&buffer.bytes[2], 0);
    size_t field = __builtin_object_size(buffer.bytes + 2, 1);
    if (whole != sizeof(buffer) - offsetof(struct frame, bytes) - 2 || field != 5)
        return 1;
    if (__builtin_object_size(with_effect(), 1) != (size_t)-1 ||
        __builtin_object_size(with_effect(), 2) != 0 || calls != 0)
        return 2;
    printf("%zu %zu %zu\n", whole, member_extent(&buffer), __builtin_object_size("abc", 1));
    return 0;
}
