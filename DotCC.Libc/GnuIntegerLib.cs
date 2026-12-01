using System.Numerics;
using System.Threading;

namespace DotCC.Libc;

public static unsafe partial class Libc
{
    // A zero-byte place evaluates its address and operands without accessing memory.
    public static T GnuEmptyRead<T>(void* address) where T : unmanaged => default;
    public static T GnuEmptyAssignment<T>(void* address, T value) where T : unmanaged => value;

    public static int __builtin_ffs(int value) => value == 0 ? 0 : BitOperations.TrailingZeroCount((uint)value) + 1;

    public static bool GnuIntegerOverflow<TLeft, TRight, TResult>(TLeft left, TRight right, TResult* output,
        int operation, bool volatileResult = false)
        where TLeft : unmanaged, IBinaryInteger<TLeft>
        where TRight : unmanaged, IBinaryInteger<TRight>
        where TResult : unmanaged, IBinaryInteger<TResult>
    {
        BigInteger a = BigInteger.CreateChecked(left), b = BigInteger.CreateChecked(right);
        BigInteger value = operation == 0 ? a + b : operation == 1 ? a - b : a * b;
        TResult converted = TResult.CreateTruncating(value);
        if (volatileResult) Thread.MemoryBarrier();
        *output = converted;
        if (volatileResult) Thread.MemoryBarrier();
        return BigInteger.CreateChecked(converted) != value;
    }
}
