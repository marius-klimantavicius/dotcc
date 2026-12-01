// Compiler layout evaluation and C# constant emission; no Roslyn or runtime dependencies.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace DotCC.Layout;

internal sealed class LayoutField
{
    public string Name = "";
    public string Type = "";
    public int? BitWidth;
    public int Alignment;
    public bool IsPacked;
}
internal sealed class LayoutAggregate
{
    public string Name = "";
    public string? ZigSourceIdentity;
    public string? ZigStorage;
    public string? ZigZeroOwner;
    public bool Union;
    public bool Packed;
    // C pragma-pack maximum member alignment. Distinct from Zig packed layout.
    public int Pack;
    public int Alignment;
    public readonly List<LayoutField> Fields = new List<LayoutField>();
}
internal sealed class LayoutInfo
{
    public readonly Dictionary<string, int> ZigBitOffsets = new(StringComparer.Ordinal);
    public int Size;
    public int Alignment;
    public readonly Dictionary<string, int> Offsets = new Dictionary<string, int>(StringComparer.Ordinal);
    // Each actual storage unit is identified by its first source field index.
    // Consecutive bit-fields can share one unit; zero-length tails have none.
    public readonly Dictionary<int, int> StorageOffsets = new Dictionary<int, int>();
    // Per source field: declared-width containing unit and LSB bit position.
    // The backend consumes this mapping instead of independently packing runs.
    public readonly Dictionary<int, (int Offset, int Bytes, int Bit)> BitFields = new();
    // Units that can be accessed as a scalar without touching ordinary members
    // or overlapping mixed-width units. Narrowing changes backing storage only,
    // never the native bit positions, aggregate size or alignment.
    public readonly Dictionary<(int Offset, int Bytes), (int Offset, int Bytes)> BitFieldScalars = new();
}
internal sealed class OffsetLayoutException : Exception
{
    public OffsetLayoutException(string message) : base(message) { }
}

/// <summary>Versioned LP64 storage model. Bitfields describe dotcc's lowered
/// storage units, not a promise that every host C compiler uses that packing.</summary>
internal sealed class OffsetLayoutModel
{
    internal const string Abi = "lp64-le-dotcc-v1";
    private readonly Func<string, LayoutAggregate> resolve;
    private readonly Dictionary<string, LayoutInfo> cache = new Dictionary<string, LayoutInfo>(StringComparer.Ordinal);
    private readonly HashSet<string> active = new HashSet<string>(StringComparer.Ordinal);
    public OffsetLayoutModel(Func<string, LayoutAggregate> resolve) { this.resolve = resolve; }
    public LayoutInfo Type(string type)
    {
        if (type == "z:void") return new LayoutInfo { Size = 0, Alignment = 1 };
        if (type.StartsWith("p:", StringComparison.Ordinal))
        {
            var pieces = type.Split(':');
            if (pieces.Length != 3 || !int.TryParse(pieces[1], out var size) || !int.TryParse(pieces[2], out var align)
                || size <= 0 || align <= 0 || (align & (align - 1)) != 0)
                throw new OffsetLayoutException("Invalid scalar layout: " + type);
            return new LayoutInfo { Size = size, Alignment = align };
        }
        if (type.StartsWith("a:", StringComparison.Ordinal))
        {
            var end = type.IndexOf(':', 2);
            if (end < 0 || !int.TryParse(type.Substring(2, end - 2), out var count) || count < 0)
                throw new OffsetLayoutException("Invalid array layout: " + type);
            var element = Type(type.Substring(end + 1));
            return new LayoutInfo { Size = checked(count * element.Size), Alignment = element.Alignment };
        }
        if (type.StartsWith("n:", StringComparison.Ordinal)) return Aggregate(type.Substring(2));
        if (type.StartsWith("t:", StringComparison.Ordinal))
        {
            var elements = type[2..].Split(',');
            if (elements.Length != 2) throw new OffsetLayoutException("unsupported managed tuple storage: " + type);
            var first = Type(System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(elements[0])));
            var second = Type(System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(elements[1])));
            if (first.Size == 0 || second.Size == 0 || first.Alignment > 8 || second.Alignment > 8
                || first.Size % first.Alignment != 0 || second.Size % second.Alignment != 0)
                throw new OffsetLayoutException("unsupported managed tuple storage: " + type);
            // Two naturally sized, nonzero fields have the same total extent
            // in either alignment order. Keep ValueTuple's field projection;
            // this descriptor proves only its enclosing storage requirements.
            var alignment = Math.Max(first.Alignment, second.Alignment);
            var size = RoundUp(RoundUp(first.Size, second.Alignment) + second.Size, alignment);
            var sourceSize = RoundUp(RoundUp(second.Size, first.Alignment) + first.Size, alignment);
            if (size != sourceSize) throw new OffsetLayoutException("unproven managed tuple extent: " + type);
            return new LayoutInfo { Size = size, Alignment = alignment };
        }
        if (type.StartsWith("e:", StringComparison.Ordinal))
        {
            // Zero-sized, alignment-one payloads use ZigErrorUnionZero<T>,
            // which physically stores only the ushort code. Nonzero payloads
            // use ErrUnion<T>; internal member offsets are managed.
            var payload = Type(type.Substring(2));
            if (payload is { Size: 0, Alignment: 1 }) return new LayoutInfo { Size = 2, Alignment = 2 };
            if (payload.Size == 0 || payload.Alignment > 8 || payload.Size % payload.Alignment != 0)
                throw new OffsetLayoutException("unsupported managed error-union payload storage: " + type.Substring(2));
            var alignment = Math.Max(2, payload.Alignment);
            return new LayoutInfo { Size = checked(RoundUp(RoundUp(2, payload.Alignment) + payload.Size, alignment)), Alignment = alignment };
        }
        if (type.StartsWith("o:", StringComparison.Ordinal))
        {
            // Managed Nullable<T> stores a flag followed by the aligned payload.
            // Optional inline arrays store the flag after the payload; their
            // extent/alignment is identical for nonzero, naturally sized T.
            // Pointer optionals are niches and never reach this descriptor.
            var payload = Type(type.Substring(2));
            if (payload is { Size: 0, Alignment: 1 }) return new LayoutInfo { Size = 1, Alignment = 1 };
            if (payload.Size == 0 || payload.Alignment > 128 || payload.Size % payload.Alignment != 0)
                throw new OffsetLayoutException("unsupported managed optional payload storage: " + type.Substring(2)
                    + " (size " + payload.Size + ", alignment " + payload.Alignment + ")");
            return new LayoutInfo { Size = checked(RoundUp(1, payload.Alignment) + payload.Size), Alignment = payload.Alignment };
        }
        throw new OffsetLayoutException("Unsupported or incomplete layout: " + type);
    }
    public LayoutInfo Aggregate(string name)
    {
        if (cache.TryGetValue(name, out var cached)) return cached;
        if (!active.Add(name)) throw new OffsetLayoutException("Recursive aggregate storage: " + name);
        try
        {
            var aggregate = resolve(name);
            if (aggregate.ZigZeroOwner is not null)
            {
                var owner = ZigStorageLayoutModel.DescribeZeroOwner(aggregate);
                cache.Add(name, owner);
                return owner;
            }
            if (aggregate.ZigStorage is not null)
            {
                var zig = ZigStorageLayoutModel.Describe(aggregate);
                cache.Add(name, zig);
                return zig;
            }
            ValidateAlignment(aggregate.Alignment);
            if (aggregate.Pack is not (0 or 1 or 2 or 4 or 8 or 16))
                throw new OffsetLayoutException("Invalid pragma packing: " + aggregate.Pack);
            foreach (var field in aggregate.Fields) ValidateAlignment(field.Alignment);
            if (!aggregate.Packed && aggregate.Fields.Any(field => field.BitWidth is not null))
            {
                var bitLayout = aggregate.Pack == 0 ? UnpackedBitFields(aggregate) : CPackedBitFields(aggregate);
                cache.Add(name, bitLayout);
                return bitLayout;
            }
            var result = new LayoutInfo { Alignment = Math.Max(1, aggregate.Alignment) };
            var cursor = 0;
            var unitBytes = 0;
            var usedBits = 0;
            for (var fieldIndex = 0; fieldIndex < aggregate.Fields.Count; fieldIndex++)
            {
                var field = aggregate.Fields[fieldIndex];
                LayoutInfo layout;
                try { layout = Type(field.Type); }
                catch (OffsetLayoutException error) { throw new OffsetLayoutException("field '" + name + "." + field.Name + "': " + error.Message); }
                var alignment = MemberAlignment(aggregate, field, aggregate.Packed ? 1 : layout.Alignment);
                if (field.Type == "z:void")
                {
                    result.Alignment = Math.Max(result.Alignment, alignment);
                    result.Offsets.Add(field.Name, 0);
                    continue;
                }
                if (field.BitWidth is int width)
                {
                    if (width < 0 || width > checked(layout.Size * 8) || layout.Size > 8)
                        throw new OffsetLayoutException("Invalid bit-field width: " + name + "." + field.Name);
                    if (width == 0) { unitBytes = 0; usedBits = 0; continue; }
                    if (unitBytes == layout.Size && usedBits + width <= layout.Size * 8)
                    { usedBits += width; continue; }
                    unitBytes = layout.Size;
                    usedBits = width;
                }
                else
                {
                    unitBytes = 0; usedBits = 0;
                }
                result.Alignment = Math.Max(result.Alignment, alignment);
                var offset = aggregate.Union ? 0 : RoundUp(cursor, alignment);
                if (field.BitWidth is null) result.Offsets.Add(field.Name, offset);
                if (layout.Size != 0) result.StorageOffsets.Add(fieldIndex, offset);
                cursor = aggregate.Union ? Math.Max(cursor, layout.Size) : checked(offset + layout.Size);
            }
            result.Size = RoundUp(cursor, result.Alignment);
            cache.Add(name, result);
            return result;
        }
        finally { active.Remove(name); }
    }
    private LayoutInfo UnpackedBitFields(LayoutAggregate aggregate)
    {
        var result = new LayoutInfo { Alignment = Math.Max(1, aggregate.Alignment) };
        long bitCursor = 0;
        var ordinary = new List<(int Start, int End)>();
        for (var index = 0; index < aggregate.Fields.Count; index++)
        {
            var field = aggregate.Fields[index];
            var layout = Type(field.Type);
            var alignment = MemberAlignment(aggregate, field, layout.Alignment);
            if (field.BitWidth is int width)
            {
                var capacity = checked(layout.Size * 8);
                if (width < 0 || width > capacity || layout.Size > 8)
                    throw new OffsetLayoutException("Invalid bit-field width: " + aggregate.Name + "." + field.Name);
                if (width == 0)
                {
                    if (!aggregate.Union) bitCursor = RoundUpBits(bitCursor, checked(layout.Alignment * 8));
                    continue;
                }
                // Unnamed fields reserve bits, but do not impose their declared
                // type's alignment on the aggregate in this GNU LP64 profile.
                if (field.Name.Length != 0) result.Alignment = Math.Max(result.Alignment, alignment);
                var start = aggregate.Union ? 0 : bitCursor;
                if (start % capacity + width > capacity) start = RoundUpBits(start, checked(layout.Alignment * 8));
                var unit = checked((int)((start / capacity) * layout.Size));
                result.BitFields.Add(index, (unit, layout.Size, (int)(start % capacity)));
                result.StorageOffsets.Add(index, unit);
                bitCursor = aggregate.Union ? Math.Max(bitCursor, width) : checked(start + width);
            }
            else
            {
                result.Alignment = Math.Max(result.Alignment, alignment);
                var offset = aggregate.Union ? 0 : RoundUp(checked((int)((bitCursor + 7) / 8)), alignment);
                result.Offsets.Add(field.Name, offset);
                if (layout.Size != 0)
                {
                    result.StorageOffsets.Add(index, offset);
                }
                // A flexible tail has no header extent, but its independently
                // accessed bytes can still overlap a declared bitfield unit.
                ordinary.Add((offset, checked(offset + Math.Max(layout.Size, 1))));
                bitCursor = aggregate.Union ? Math.Max(bitCursor, (long)layout.Size * 8) : ((long)offset + layout.Size) * 8;
            }
        }
        result.Size = RoundUp(checked((int)((bitCursor + 7) / 8)), result.Alignment);
        var units = result.BitFields.Values.DistinctBy(field => (field.Offset, field.Bytes)).ToArray();
        if (!aggregate.Union)
        {
            foreach (var unit in units)
            {
                // Keep mixed-width overlaps on the segmented-storage path, even if
                // narrowing one of the units might make the overlap disappear.
                if (units.Any(other => other != unit &&
                    other.Offset < unit.Offset + unit.Bytes && other.Offset + other.Bytes > unit.Offset)) continue;
                var members = result.BitFields.Where(field =>
                    field.Value.Offset == unit.Offset && field.Value.Bytes == unit.Bytes).ToArray();
                // A zero-width boundary can split independent bitfield groups
                // inside the same declared-width word. Do not combine their accesses.
                if (members.Max(field => field.Key) - members.Min(field => field.Key) + 1 != members.Length) continue;
                var offset = unit.Offset;
                var bytes = unit.Bytes;
                if (ordinary.Any(field => field.Start < unit.Offset + bytes && field.End > unit.Offset))
                {
                    // Drop unused prefix bytes too, rebasing the accessor's
                    // shifts to the first byte containing this group's bits.
                    var firstByte = members.Min(field => field.Value.Bit) / 8;
                    offset += firstByte;
                    var occupiedBits = members.Max(field => field.Value.Bit + aggregate.Fields[field.Key].BitWidth!.Value) - firstByte * 8;
                    bytes = occupiedBits <= 8 ? 1 : occupiedBits <= 16 ? 2 : occupiedBits <= 32 ? 4 : 8;
                    // Rebased scalar storage must retain its natural alignment.
                    // Otherwise the backend splits the group into aligned integers.
                    if (offset % bytes != 0 || offset + bytes > unit.Offset + unit.Bytes ||
                        ordinary.Any(field => field.Start < offset + bytes && field.End > offset)) continue;
                }
                result.BitFieldScalars.Add((unit.Offset, unit.Bytes), (offset, bytes));
            }
        }
        return result;
    }

    private static int MemberAlignment(LayoutAggregate aggregate, LayoutField field, int natural)
    {
        int requested = Math.Max(field.Alignment, field.IsPacked ? 1 : natural);
        return aggregate.Pack == 0 ? requested : Math.Min(requested, aggregate.Pack);
    }

    private LayoutInfo CPackedBitFields(LayoutAggregate aggregate)
    {
        var result = new LayoutInfo { Alignment = Math.Max(1, aggregate.Alignment) };
        long bitCursor = 0;
        for (int index = 0; index < aggregate.Fields.Count; ++index)
        {
            var field = aggregate.Fields[index];
            var layout = Type(field.Type);
            int alignment = MemberAlignment(aggregate, field, layout.Alignment);
            if (field.BitWidth is { } width)
            {
                if (width < 0 || width > checked(layout.Size * 8) || layout.Size > 8)
                    throw new OffsetLayoutException("Invalid bit-field width: " + aggregate.Name + "." + field.Name);
                if (width == 0)
                {
                    // GNU zero-width fields retain the declared type's natural
                    // boundary even under pragma pack(1), without raising the
                    // aggregate's own alignment.
                    if (!aggregate.Union) bitCursor = RoundUpBits(bitCursor, checked(layout.Alignment * 8));
                    continue;
                }
                if (field.Name.Length != 0) result.Alignment = Math.Max(result.Alignment, alignment);
                long start = aggregate.Union ? 0 : bitCursor;
                int offset = checked((int)(start / 8));
                int bit = (int)(start % 8);
                // Each field describes only the bytes containing its bits.
                // Spans can overlap and a 64-bit field can occupy nine bytes;
                // the backend's segmented accessor preserves neighboring bits.
                result.BitFields.Add(index, (offset, (bit + width + 7) / 8, bit));
                result.StorageOffsets.Add(index, offset);
                bitCursor = aggregate.Union ? Math.Max(bitCursor, width) : checked(start + width);
            }
            else
            {
                result.Alignment = Math.Max(result.Alignment, alignment);
                int offset = aggregate.Union ? 0 : RoundUp(checked((int)((bitCursor + 7) / 8)), alignment);
                result.Offsets.Add(field.Name, offset);
                if (layout.Size != 0) result.StorageOffsets.Add(index, offset);
                bitCursor = aggregate.Union ? Math.Max(bitCursor, (long)layout.Size * 8) : ((long)offset + layout.Size) * 8;
            }
        }
        result.Size = RoundUp(checked((int)((bitCursor + 7) / 8)), result.Alignment);
        return result;
    }
    private static void ValidateAlignment(int alignment)
    {
        if (alignment < 0 || alignment > 65536 || (alignment != 0 && (alignment & (alignment - 1)) != 0))
            throw new OffsetLayoutException("Invalid requested alignment: " + alignment);
    }
    private static long RoundUpBits(long value, int alignment) => checked((value + alignment - 1) / alignment * alignment);
    public int Offset(string name, IReadOnlyList<string> path)
    {
        if (path.Count == 0) throw new OffsetLayoutException("Empty offsetof member designator");
        long totalBits = 0;
        var currentType = "n:" + name;
        foreach (var segment in path)
        {
            if (currentType.StartsWith("a:", StringComparison.Ordinal) && segment.StartsWith("[", StringComparison.Ordinal))
            {
                if (!segment.EndsWith("]", StringComparison.Ordinal)
                    || !int.TryParse(segment.Substring(1, segment.Length - 2), NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                    || !currentType.StartsWith("a:", StringComparison.Ordinal))
                    throw new OffsetLayoutException("Invalid indexed offsetof designator: " + segment);
                var end = currentType.IndexOf(':', 2);
                currentType = currentType.Substring(end + 1);
                totalBits = checked(totalBits + (long)index * Type(currentType).Size * 8);
                continue;
            }
            if (!currentType.StartsWith("n:", StringComparison.Ordinal))
                throw new OffsetLayoutException("Non-aggregate offsetof path component: " + segment);
            name = currentType.Substring(2);
            var aggregate = resolve(name);
            var field = aggregate.Fields.FirstOrDefault(f => f.Name == segment);
            if (field == null) throw new OffsetLayoutException("Unknown offsetof member: " + name + "." + segment);
            if (field.BitWidth != null && aggregate.ZigStorage is null) throw new OffsetLayoutException("offsetof cannot address bit-field: " + name + "." + field.Name);
            var layout = Aggregate(name);
            totalBits = checked(totalBits + (aggregate.ZigStorage is not null ? layout.ZigBitOffsets[field.Name] : (long)layout.Offsets[field.Name] * 8));
            currentType = field.Type;
        }
        return checked((int)(totalBits / 8));
    }
    private static int RoundUp(int value, int alignment) => checked((value + alignment - 1) / alignment * alignment);
}

internal sealed class OffsetRequest
{
    public string Name = "";
    public string Aggregate = "";
    public string[] Path = Array.Empty<string>();
    public int Expected;
}

/// <summary>Line-oriented, culture-independent contract embedded in generated C#.
/// Base64 encodes free text. dotcc emits constants directly from this layout description.</summary>
internal sealed class OffsetDocument
{
    public const string Start = "/* dotcc-layout-v1\n";
    public const string End = "end-dotcc-layout */";
    public readonly Dictionary<string, LayoutAggregate> Aggregates = new Dictionary<string, LayoutAggregate>(StringComparer.Ordinal);
    public readonly List<OffsetRequest> Requests = new List<OffsetRequest>();
    private static bool NeedsPathCodec(string aggregate, IReadOnlyList<string> path) =>
        aggregate.Contains('.') || path.Any(component => component.Contains('.'));

    private static string EncodePathComponents(IEnumerable<string> components) => string.Concat(components.Select(component =>
        component.Length.ToString(CultureInfo.InvariantCulture) + ":" + component));

    private static string[] DecodePathComponents(string encoded)
    {
        var components = new List<string>();
        for (var at = 0; at < encoded.Length;)
        {
            var colon = encoded.IndexOf(':', at);
            if (colon < at || !int.TryParse(encoded.Substring(at, colon - at), NumberStyles.None,
                    CultureInfo.InvariantCulture, out var length) || length <= 0 || length > encoded.Length - colon - 1)
                throw new OffsetLayoutException("Invalid version-two offsetof path components");
            components.Add(encoded.Substring(colon + 1, length));
            at = colon + 1 + length;
        }
        if (components.Count == 0) throw new OffsetLayoutException("Empty version-two offsetof path components");
        return components.ToArray();
    }

    public static string RequestName(string aggregate, IReadOnlyList<string> path) =>
        NeedsPathCodec(aggregate, path)
            ? "__DotccOffset_v2_" + BitConverter.ToString(Encoding.UTF8.GetBytes(
                EncodePathComponents(new[] { aggregate }.Concat(path)))).Replace("-", "")
            : "__DotccOffset_" + BitConverter.ToString(Encoding.UTF8.GetBytes(aggregate + "." + string.Join(".", path))).Replace("-", "");
    public OffsetDocument ForRequest(OffsetRequest request)
    {
        var document = new OffsetDocument();
        void Include(string name)
        {
            if (document.Aggregates.ContainsKey(name)) return;
            if (!Aggregates.TryGetValue(name, out var aggregate)) throw new OffsetLayoutException("Unknown aggregate: " + name);
            document.Aggregates.Add(name, aggregate);
            foreach (var field in aggregate.Fields)
            {
                var type = field.Type;
                while (type.StartsWith("a:", StringComparison.Ordinal) || type.StartsWith("o:", StringComparison.Ordinal) || type.StartsWith("e:", StringComparison.Ordinal))
                    type = type.StartsWith("o:", StringComparison.Ordinal) || type.StartsWith("e:", StringComparison.Ordinal)
                        ? type.Substring(2) : type.Substring(type.IndexOf(':', 2) + 1);
                if (type.StartsWith("n:", StringComparison.Ordinal)) Include(type.Substring(2));
            }
        }
        Include(request.Aggregate);
        document.Requests.Add(request);
        return document;
    }
    public static string Encode(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
    private static string Decode(string value) => Encoding.UTF8.GetString(Convert.FromBase64String(value));
    public string Serialize()
    {
        var text = new StringBuilder(Start).Append("abi\t").Append(OffsetLayoutModel.Abi).Append('\n');
        foreach (var pair in Aggregates.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            var aggregate = pair.Value;
            text.Append("aggregate\t").Append(Encode(aggregate.Name)).Append('\t').Append(aggregate.Union ? '1' : '0').Append('\t').Append(aggregate.Packed ? '1' : '0').Append('\t').Append(aggregate.Alignment).Append('\t').Append(aggregate.Pack).Append('\n');
            if (aggregate.ZigZeroOwner is not null)
                text.Append("zig-zero-owner\t").Append(Encode(aggregate.ZigZeroOwner)).Append('\n');
            if (aggregate.ZigStorage is not null)
                text.Append("zig-storage\t").Append(Encode(aggregate.ZigStorage)).Append('\n');
            foreach (var field in aggregate.Fields)
            {
                text.Append("field\t").Append(Encode(field.Name)).Append('\t').Append(Encode(field.Type)).Append('\t')
                    .Append(field.BitWidth?.ToString(CultureInfo.InvariantCulture) ?? "-").Append('\t').Append(field.Alignment);
                if (field.IsPacked) text.Append("\tpacked");
                text.Append('\n');
            }
        }
        foreach (var request in Requests.OrderBy(r => r.Name, StringComparer.Ordinal))
            text.Append(NeedsPathCodec(request.Aggregate, request.Path) ? "request-path-v2\t" : "request\t")
                .Append(request.Name).Append('\t').Append(Encode(request.Aggregate)).Append('\t')
                .Append(Encode(NeedsPathCodec(request.Aggregate, request.Path) ? EncodePathComponents(request.Path)
                    : string.Join(".", request.Path))).Append('\t').Append(request.Expected.ToString(CultureInfo.InvariantCulture)).Append('\n');
        return text.Append(End).Append('\n').ToString();
    }
    public static IEnumerable<OffsetDocument> ReadSource(string source)
    {
        var cursor = 0;
        while ((cursor = source.IndexOf(Start, cursor, StringComparison.Ordinal)) >= 0)
        {
            cursor += Start.Length;
            var end = source.IndexOf(End, cursor, StringComparison.Ordinal);
            if (end < 0) throw new OffsetLayoutException("Unterminated dotcc layout metadata");
            var document = new OffsetDocument();
            LayoutAggregate? aggregate = null;
            var lines = source.Substring(cursor, end - cursor).Split('\n');
            if (lines.Length == 0 || lines[0] != "abi\t" + OffsetLayoutModel.Abi)
                throw new OffsetLayoutException("Unsupported dotcc offsetof ABI");
            foreach (var line in lines.Skip(1))
            {
                if (line.Length == 0) continue;
                var fields = line.Split('\t');
                switch (fields[0])
                {
                    case "aggregate" when fields.Length is 4 or 5 or 6:
                        aggregate = new LayoutAggregate { Name = Decode(fields[1]), Union = fields[2] == "1", Packed = fields[3] == "1", Alignment = fields.Length >= 5 ? int.Parse(fields[4], CultureInfo.InvariantCulture) : 0, Pack = fields.Length == 6 ? int.Parse(fields[5], CultureInfo.InvariantCulture) : 0 };
                        document.Aggregates.Add(aggregate.Name, aggregate); break;
                    case "zig-zero-owner" when fields.Length == 2 && aggregate != null && aggregate.ZigZeroOwner is null:
                        aggregate.ZigZeroOwner = Decode(fields[1]); aggregate.ZigSourceIdentity = ZigStorageObjectMetadata.ReadContract(aggregate.ZigZeroOwner).Identity; break;
                    case "zig-storage" when fields.Length == 2 && aggregate != null && aggregate.ZigStorage is null:
                        aggregate.ZigStorage = Decode(fields[1]); aggregate.ZigSourceIdentity = ZigStorageObjectMetadata.ReadContract(aggregate.ZigStorage).Identity; break;
                    case "field" when (fields.Length is 4 or 5 || fields.Length == 6 && fields[5] == "packed") && aggregate != null:
                        aggregate.Fields.Add(new LayoutField { Name = Decode(fields[1]), Type = Decode(fields[2]), BitWidth = fields[3] == "-" ? (int?)null : int.Parse(fields[3], CultureInfo.InvariantCulture),
                            Alignment = fields.Length >= 5 ? int.Parse(fields[4], CultureInfo.InvariantCulture) : 0, IsPacked = fields.Length == 6 }); break;
                    case "request" or "request-path-v2" when fields.Length == 5:
                        if (!fields[1].StartsWith("__DotccOffset_", StringComparison.Ordinal) || fields[1].Any(c => !char.IsLetterOrDigit(c) && c != '_'))
                            throw new OffsetLayoutException("Invalid offset declaration name");
                        document.Requests.Add(new OffsetRequest { Name = fields[1], Aggregate = Decode(fields[2]), Path = fields[0] == "request-path-v2" ? DecodePathComponents(Decode(fields[3])) : Decode(fields[3]).Split('.'), Expected = int.Parse(fields[4], CultureInfo.InvariantCulture) }); break;
                    default: throw new OffsetLayoutException("Invalid dotcc layout metadata record");
                }
            }
            yield return document;
            cursor = end + End.Length;
        }
    }
    public string Materialize()
    {
        var model = new OffsetLayoutModel(name => Aggregates.TryGetValue(name, out var aggregate) ? aggregate : throw new OffsetLayoutException("Unknown aggregate: " + name));
        var source = new StringBuilder();
        foreach (var request in Requests.OrderBy(r => r.Name, StringComparer.Ordinal))
        {
            var offset = model.Offset(request.Aggregate, request.Path);
            if (offset != request.Expected) throw new OffsetLayoutException("Constant evaluation/emission offsetof disagreement: " + request.Name);
            var layout = model.Aggregate(request.Aggregate);
            source.Append("internal static class ").Append(request.Name).Append("\n{\n    public const ulong Value = ")
                .Append(offset.ToString(CultureInfo.InvariantCulture)).Append("UL;\n    public const int Size = ").Append(layout.Size.ToString(CultureInfo.InvariantCulture))
                .Append(";\n    public const int Alignment = ").Append(layout.Alignment.ToString(CultureInfo.InvariantCulture)).Append(";\n}\n\n");
        }
        return source.ToString();
    }
}
