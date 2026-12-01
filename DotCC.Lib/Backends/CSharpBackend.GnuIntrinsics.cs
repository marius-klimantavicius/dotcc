#nullable enable
using System;
using DotCC.Ir;

namespace DotCC.Backends;

internal sealed partial class CSharpBackend
{
    private string? LowerGnuIntrinsicCall(Call call)
    {
        var name = call.Callee;
        var args = call.Args;
        if (name is "alloca" or "__builtin_alloca")
        {
            // Storage must live in the translated caller's frame. A runtime
            // helper (or an expression lambda) would return a dangling pointer.
            // Do not move an allocation out of a lazy arm or loop condition.
            if (!_canHoist || _renderingStaticStorage)
                throw new IrUnsupportedException("alloca requires a hoistable function statement context");
            var allocation = $"__alloca{_clCounter++}";
            var size = Coerced(args[0], CType.ULong);
            _pending.Add($"byte* {allocation} = stackalloc byte[checked((int)({size}) + 15)]");
            // LP64's maximum fundamental alignment is sixteen bytes. CLR
            // stackalloc alignment is not sufficient as a portable guarantee.
            return $"((void*)(((nuint){allocation} + 15) & ~(nuint)15))";
        }
        if (IrBuilder.GnuBitCount(name) is { } bits)
        {
            // Builtins have fixed unsigned parameter widths even when the
            // expression supplied by C is wider or signed. Evaluate it once.
            string width = bits.Wide ? "ulong" : "uint";
            return $"global::System.Numerics.BitOperations.{bits.Operation}(unchecked(({width})({Expr(args[0])})))";
        }
        if (name is "__builtin_bswap16" or "__builtin_bswap32" or "__builtin_bswap64")
            return $"global::System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(unchecked(({Cs(call.Type)})({Expr(args[0])})))";
        if (name == "__builtin_strlen")
            return "Libc.StrlenSize(" + Coerced(args[0], call.ParamTypes![0]) + ")";
        if (name is "__builtin_strcmp" or "__builtin_ffs" or "__builtin_prefetch")
        {
            string method = name == "__builtin_strcmp" ? "strcmp" : name;
            return "Libc." + method + "(" + string.Join(", ", args.Select((argument, index) => Coerced(argument, call.ParamTypes![index]))) + ")";
        }
        if (IrBuilder.GnuOverflowOperation(name) is { } overflow)
        {
            var types = call.ParamTypes!;
            var output = ((CType.Pointer)types[2].Unqualified).Pointee;
            string arguments = string.Join(", ", args.Select((argument, index) => Coerced(argument, types[index])));
            string volatileResult = output.IsVolatile ? ", true" : "";
            return $"((CBool)Libc.GnuIntegerOverflow<{Cs(types[0])}, {Cs(types[1])}, {Cs(output)}>({arguments}, {overflow}{volatileResult}))";
        }
        if (name is "__builtin_memcpy" or "__builtin_memmove" or "__builtin_memset")
            return "Libc." + name["__builtin_".Length..] + "("
                + string.Join(", ", args.Select((argument, index) => Coerced(argument, call.ParamTypes![index]))) + ")";
        if (name is "__atomic_thread_fence" or "__atomic_signal_fence")
            return $"GnuAtomic.{(name == "__atomic_thread_fence" ? "ThreadFence" : "SignalFence")}({Coerced(args[0], CType.Int)})";
        if (name == "__sync_synchronize") return "Atomic.ThreadFence()";
        if (!name.StartsWith("__sync_", StringComparison.Ordinal)
            && !name.StartsWith("__atomic_", StringComparison.Ordinal)) return null;
        if (call.CalleeSym is not null) return null;
        var element = ((CType.Pointer)args[0].Type.Unqualified).Pointee.Unqualified;
        // Pointer types cannot be generic arguments. Preserve pointer bits in
        // native integer storage; GNU pointer RMW arithmetic is byte arithmetic.
        string storage = element.IsPointerLowered ? "nint" : Cs(element);
        string Location(int index) => $"ref *({storage}*)({Expr(args[index])})";
        string Value(int index) => $"unchecked(({storage})({Expr(args[index])}))";
        string Order(int index) => $"(int)({Expr(args[index])})";
        string result;
        if (name == "__atomic_compare_exchange_n")
            return $"((CBool)GnuAtomic.CompareExchange({Location(0)}, {Location(1)}, {Value(2)}, Cond.B({Expr(args[3])}), {Order(4)}, {Order(5)}))";
        if (name == "__sync_bool_compare_and_swap")
            return $"((CBool)Atomic.CompareExchangeMatches({Location(0)}, {Value(2)}, {Value(1)}))";
        if (name == "__sync_val_compare_and_swap")
            result = $"Atomic.ValueCompareExchange({Location(0)}, {Value(2)}, {Value(1)})";
        else if (name == "__sync_lock_release")
            return $"Atomic.Store({Location(0)}, ({storage})0)";
        else if (name == "__atomic_load_n")
            result = $"GnuAtomic.Load({Location(0)}, {Order(1)})";
        else if (name == "__atomic_store_n")
            return $"GnuAtomic.Store({Location(0)}, {Value(1)}, {Order(2)})";
        else if (name == "__atomic_exchange_n")
            result = $"GnuAtomic.Exchange({Location(0)}, {Value(1)}, {Order(2)})";
        else if (name == "__sync_lock_test_and_set")
            result = $"Atomic.Exchange({Location(0)}, {Value(1)})";
        else if (IrBuilder.GnuAtomicOperation(name) is { } operation)
            result = name.StartsWith("__atomic_", StringComparison.Ordinal)
                ? $"GnuAtomic.{operation}({Location(0)}, {Value(1)}, {Order(2)})"
                : $"Atomic.{operation}({Location(0)}, {Value(1)})";
        else throw new IrUnsupportedException("unsupported GNU atomic builtin: " + name);
        return element.IsPointerLowered ? $"(({Cs(element)})({result}))" : result;
    }
}
