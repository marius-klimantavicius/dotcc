using System;
using System.IO;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

public sealed class GnuTypeofTests
{
    [Fact]
    public void Gnu11_accepts_typeof_and_typeof_unqual_removes_top_level_qualifiers()
    {
        var path = Path.Combine(Path.GetTempPath(), "dotcc-gnu-typeof-" + Guid.NewGuid().ToString("N") + ".c");
        File.WriteAllText(path, """
            int read(void) {
                volatile int value = 2;
                typeof(value) qualified = 3;
                __typeof_unqual__(value) plain = 4;
                return qualified + plain;
            }
            """);
        try
        {
            var emitted = Compiler.EmitObject(path, dialect: CDialect.Parse("gnu11"));
            emitted.ShouldContain("Volatile.Read(ref qualified)");
            emitted.ShouldNotContain("Volatile.Read(ref plain)");
        }
        finally { File.Delete(path); }
    }
}
