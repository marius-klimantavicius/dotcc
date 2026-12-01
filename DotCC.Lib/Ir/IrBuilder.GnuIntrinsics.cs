#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Numerics;

namespace DotCC.Ir;

internal sealed partial class IrBuilder
{
    private CExpr? TryBuildGnuIntrinsic(string name, List<CExpr> args)
    {
        if (name == "__builtin_unreachable" && _symbols.Resolve(name) is null)
        {
            RequireCount(0);
            // Reuse the C23 unreachable operation, including its explicit
            // statement terminator and defined trap if an impossible path runs.
            // A source function or shadowing callback keeps ordinary binding.
            return new Call("__dotcc_unreachable", args) { Type = CType.Void };
        }
        if (name is "alloca" or "__builtin_alloca")
        {
            RequireCount(1);
            if (!args[0].Type.IsInteger) throw Bad("requires an integer size");
            return new Call(name, args, new[] { CType.ULong }) { Type = new CType.Pointer(CType.Void) };
        }
        if (name == "__builtin_expect")
        {
            RequireCount(2);
            if (!args[0].Type.IsArithmetic || !args[1].Type.IsArithmetic)
                throw Bad("requires arithmetic arguments");
            // GCC's hint has the signature long(long, long). Retain both
            // evaluations and the LP64 result width; the hint changes no value.
            return new Call(name, args, new[] { CType.Long, CType.Long }) { Type = CType.Long };
        }
        if (GnuBitCount(name) is { } bitCount)
        {
            RequireCount(1);
            if (!args[0].Type.IsArithmetic) throw Bad("requires an arithmetic argument");
            if (ConstEval128(args[0]) is { } value)
            {
                ulong bits = bitCount.Wide ? unchecked((ulong)value) : unchecked((uint)value);
                if (bits != 0 || bitCount.Operation == "PopCount")
                {
                    int foldedCount = bitCount.Operation switch
                    {
                        "LeadingZeroCount" => bitCount.Wide ? BitOperations.LeadingZeroCount(bits)
                            : BitOperations.LeadingZeroCount((uint)bits),
                        "TrailingZeroCount" => BitOperations.TrailingZeroCount(bits),
                        _ => BitOperations.PopCount(bits),
                    };
                    return new LitInt(foldedCount.ToString(System.Globalization.CultureInfo.InvariantCulture), foldedCount)
                        { Type = CType.Int };
                }
            }
            return new Call(name, args) { Type = CType.Int };
        }
        if (name is "__builtin_bswap16" or "__builtin_bswap32" or "__builtin_bswap64")
        {
            RequireCount(1);
            if (!args[0].Type.IsArithmetic) throw Bad("requires an arithmetic argument");
            var type = name == "__builtin_bswap16" ? CType.UShort : name == "__builtin_bswap32" ? CType.UInt : CType.ULong;
            if (ConstEval128(args[0]) is { } value)
            {
                ulong swapped = name switch
                {
                    "__builtin_bswap16" => BinaryPrimitives.ReverseEndianness(unchecked((ushort)value)),
                    "__builtin_bswap32" => BinaryPrimitives.ReverseEndianness(unchecked((uint)value)),
                    _ => BinaryPrimitives.ReverseEndianness(unchecked((ulong)value)),
                };
                return SpliceInt(new CtInt(swapped, type));
            }
            return new Call(name, args) { Type = type };
        }
        if (name is "__builtin_memcpy" or "__builtin_memmove" or "__builtin_memset")
        {
            RequireCount(3);
            var addressType = new CType.Pointer(CType.Void);
            return new Call(name, args, [addressType, name == "__builtin_memset" ? CType.Int : addressType, CType.SizeT])
                { Type = addressType };
        }
        if (name == "__builtin_strlen")
        {
            RequireCount(1);
            if (Unparen(args[0]) is LitStr literal)
            {
                var bytes = DotCC.EmitHelpers.StringByteValues(literal.Segments);
                int terminator = bytes.IndexOf(0);
                int length = terminator < 0 ? bytes.Count : terminator;
                return new LitInt(length.ToString(System.Globalization.CultureInfo.InvariantCulture), length)
                    { Type = CType.SizeT };
            }
            return new Call(name, args, [new CType.Pointer(CType.Char.WithQuals(TypeQual.Const))]) { Type = CType.SizeT };
        }
        if (name == "__builtin_strcmp")
        {
            RequireCount(2);
            if (Unparen(args[0]) is LitStr leftString && Unparen(args[1]) is LitStr rightString)
            {
                var leftBytes = DotCC.EmitHelpers.StringByteValues(leftString.Segments);
                var rightBytes = DotCC.EmitHelpers.StringByteValues(rightString.Segments);
                for (int index = 0; ; index++)
                {
                    int leftByte = index < leftBytes.Count ? leftBytes[index] : 0;
                    int rightByte = index < rightBytes.Count ? rightBytes[index] : 0;
                    if (leftByte == rightByte && leftByte != 0) continue;
                    int comparison = leftByte.CompareTo(rightByte);
                    return new LitInt(comparison.ToString(System.Globalization.CultureInfo.InvariantCulture), comparison)
                        { Type = CType.Int };
                }
            }
            var text = new CType.Pointer(CType.Char.WithQuals(TypeQual.Const));
            return new Call(name, args, [text, text]) { Type = CType.Int };
        }
        if (name == "__builtin_ffs")
        {
            RequireCount(1);
            if (!args[0].Type.IsInteger) throw Bad("requires an integer argument");
            return new Call(name, args, [CType.Int]) { Type = CType.Int };
        }
        if (name == "__builtin_extract_return_addr")
        {
            RequireCount(1);
            var returnPointer = new CType.Pointer(CType.Void);
            return new Cast(returnPointer, args[0]) { Type = returnPointer };
        }
        if (name == "__builtin_prefetch")
        {
            if (args.Count is < 1 or > 3 || args.Count > 1 && ConstEval(args[1]) is not (0 or 1)
                || args.Count == 3 && ConstEval(args[2]) is not (>= 0 and <= 3))
                throw Bad("requires a pointer and optional constant access and locality hints");
            return new Call(name, args, [new CType.Pointer(CType.Void), CType.Int, CType.Int]) { Type = CType.Void };
        }
        if (GnuOverflowOperation(name) is not null)
        {
            RequireCount(3);
            if (GnuOverflowInteger(args[0].Type) is not { } left || GnuOverflowInteger(args[1].Type) is not { } right
                || args[2].Type.Unqualified is not CType.Pointer { Pointee: { IsConst: false, IsAtomic: false } destination }
                || destination.Unqualified is not CType.Prim { Integer: true } outputInteger
                || outputInteger == CType.Bool || outputInteger.Bytes is not (1 or 2 or 4 or 8 or 16))
                throw Bad("requires two integers and a writable pointer to a non-boolean integer result");
            return new Call(name, args, [left, right, args[2].Type]) { Type = CType.Bool };
        }
        if (name is "__builtin_object_size" or "__builtin_dynamic_object_size")
        {
            RequireCount(2);
            if ((args[0].Type.Unqualified is not (CType.Pointer or CType.Array) && !IsNullPointerConstant(args[0]))
                || ConstEval(args[1]) is not { } mode || mode is < 0 or > 3)
                throw Bad("requires a pointer and an integer constant mode between 0 and 3");
            bool subobject = (mode & 1) != 0;
            long? size = Backends.CSharpBackend.IsPure(args[0]) ? GnuPointerExtent(args[0], subobject) : null;
            return SpliceInt(new CtInt(size is { } known ? known : (mode & 2) == 0 ? ulong.MaxValue : 0, CType.SizeT));
        }
        if (!name.StartsWith("__sync_", StringComparison.Ordinal)
            && !name.StartsWith("__atomic_", StringComparison.Ordinal)) return null;
        if (name == "__sync_synchronize")
        {
            RequireCount(0);
            return new Call(name, args) { Type = CType.Void };
        }
        if (name is "__atomic_thread_fence" or "__atomic_signal_fence")
        {
            RequireCount(1);
            CheckOrder(0, false, false);
            return new Call(name, args, [CType.Int]) { Type = CType.Void };
        }
        bool compare = name is "__sync_val_compare_and_swap" or "__sync_bool_compare_and_swap"
            or "__atomic_compare_exchange_n";
        bool load = name == "__atomic_load_n";
        bool store = name is "__atomic_store_n" or "__sync_lock_release";
        bool exchange = name is "__sync_lock_test_and_set" or "__atomic_exchange_n";
        string? operation = GnuAtomicOperation(name);
        if (!compare && !load && !store && !exchange && operation is null)
        {
            if (_symbols.Resolve(name) is not null) return null;
            throw Bad("unsupported GNU atomic builtin");
        }
        int count = name == "__atomic_compare_exchange_n" ? 6 : compare ? 3
            : name == "__sync_lock_release" ? 1 : load ? 2
            : name.StartsWith("__atomic_", StringComparison.Ordinal) ? 3 : 2;
        RequireCount(count);
        if (args[0].Type.Unqualified is not CType.Pointer pointer)
            throw Bad("first argument must point to an integer or pointer object");
        var element = pointer.Pointee.Unqualified;
        bool boolean = element == CType.Bool;
        if (!(element is CType.Prim { Integer: true, Bytes: 1 or 2 or 4 or 8 }
            || element.IsPointerLowered))
            throw Bad("requires a 1-, 2-, 4-, or 8-byte integer or pointer object");
        if (boolean && (name.StartsWith("__sync_", StringComparison.Ordinal) || operation is not null))
            throw Bad("does not accept _Bool arithmetic operands");
        if (!load && pointer.Pointee.IsConst) throw Bad("cannot modify a const object");
        if (name == "__atomic_compare_exchange_n")
        {
            if (args[1].Type.Unqualified is not CType.Pointer expected
                || expected.Pointee.Unqualified != element || expected.Pointee.IsConst)
                throw Bad("expected argument must point to a writable object of the same type");
            CheckOrder(4, false, false);
            CheckOrder(5, true, false);
            if (ConstEval(args[4]) is { } success && ConstEval(args[5]) is { } failure
                && !GnuFailureOrderAllowed(success, failure))
                throw Bad("failure memory order is stronger than success memory order");
        }
        else if (name.StartsWith("__atomic_", StringComparison.Ordinal))
            CheckOrder(args.Count - 1, load, store);
        var result = name is "__sync_bool_compare_and_swap" or "__atomic_compare_exchange_n"
            ? CType.Bool : store ? CType.Void : element;
        return new Call(name, args) { Type = result };

        IrUnsupportedException Bad(string message) => new(name + ": " + message);
        void RequireCount(int expected)
        {
            if (args.Count != expected) throw Bad("requires " + expected + " arguments");
        }
        void CheckOrder(int index, bool reading, bool writing)
        {
            if (!args[index].Type.IsInteger) throw Bad("memory order must be an integer");
            if (ConstEval(args[index]) is not { } order) return;
            if (order is < 0 or > 5 || reading && order is 3 or 4 || writing && order is 1 or 2 or 4)
                throw Bad("invalid memory order " + order);
        }
    }

    internal static int? GnuOverflowOperation(string name) => name switch
    {
        "__builtin_add_overflow" => 0,
        "__builtin_sub_overflow" => 1,
        "__builtin_mul_overflow" => 2,
        _ => null,
    };

    private static CType? GnuOverflowInteger(CType type) => type.Unqualified switch
    {
        CType.Enum value => GnuOverflowInteger(value.Underlying),
        CType.Prim { Name: "_Bool" } => CType.Int,
        CType.Prim { Integer: true, Bytes: 1 or 2 or 4 or 8 or 16 } integer => integer,
        _ => null,
    };

    internal static (string Operation, bool Wide)? GnuBitCount(string name) => name switch
    {
        "__builtin_clz" => ("LeadingZeroCount", false),
        "__builtin_clzl" or "__builtin_clzll" => ("LeadingZeroCount", true),
        "__builtin_ctz" => ("TrailingZeroCount", false),
        "__builtin_ctzl" or "__builtin_ctzll" => ("TrailingZeroCount", true),
        "__builtin_popcount" => ("PopCount", false),
        "__builtin_popcountl" or "__builtin_popcountll" => ("PopCount", true),
        _ => null,
    };

    private static bool GnuFailureOrderAllowed(long success, long failure) => failure switch
    {
        0 => true,
        1 => success is 1 or 2 or 4 or 5,
        2 => success is 2 or 4 or 5,
        5 => success == 5,
        _ => false,
    };

    internal static string? GnuAtomicOperation(string name) => name switch
    {
        "__sync_fetch_and_add" or "__atomic_fetch_add" => "FetchAdd",
        "__sync_add_and_fetch" or "__atomic_add_fetch" => "AddFetch",
        "__sync_fetch_and_sub" or "__atomic_fetch_sub" => "FetchSub",
        "__sync_sub_and_fetch" or "__atomic_sub_fetch" => "SubFetch",
        "__sync_fetch_and_and" or "__atomic_fetch_and" => "FetchAnd",
        "__sync_and_and_fetch" or "__atomic_and_fetch" => "AndFetch",
        "__sync_fetch_and_or" or "__atomic_fetch_or" => "FetchOr",
        "__sync_or_and_fetch" or "__atomic_or_fetch" => "OrFetch",
        "__sync_fetch_and_xor" or "__atomic_fetch_xor" => "FetchXor",
        "__sync_xor_and_fetch" or "__atomic_xor_fetch" => "XorFetch",
        _ => null,
    };
}
