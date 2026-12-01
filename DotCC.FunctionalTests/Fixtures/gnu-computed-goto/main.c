static int select_value(unsigned int index)
{
    static void *const labels[] = { [0 ... 2] = &&fallback, [1] = &&one };
    goto *labels[index];
one:
    return 17;
fallback:
    return 4;
}

int main(void)
{
    if (sizeof(unsigned long) == sizeof(unsigned long long) &&
        __alignof__(unsigned long) != __alignof__(unsigned long long))
        return 1;
    return select_value(0) != 4 || select_value(1) != 17 || select_value(2) != 4;
}
