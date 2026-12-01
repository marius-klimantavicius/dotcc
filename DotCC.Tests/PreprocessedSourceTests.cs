using System;
using System.IO;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

public sealed class PreprocessedSourceTests
{
    [Fact]
    public void Separate_objects_share_anonymous_members_from_the_same_header()
    {
        var directory = Directory.CreateTempSubdirectory("dotcc-preprocessed-");
        try
        {
            string Emit(string name, string text)
            {
                var source = Path.Combine(directory.FullName, name + ".c");
                var obj = Path.Combine(directory.FullName, name + ".cs");
                File.WriteAllText(source, text);
                File.WriteAllText(obj, Compiler.EmitObject(source));
                return obj;
            }

            var first = Emit("first", """
                # 1 "first.c"
                # 8 "shared.h" 1
                struct outer { union { int number; unsigned bits; }; };
                # 4 "first.c" 2
                int get(struct outer *value) { return value->number; }
                """);
            var second = Emit("second", """
                # 1 "second.c"
                static const int fallback = 9;
                # 8 "shared.h" 1
                struct outer { union { int number; unsigned bits; }; };
                # 16 "second.c" 2
                int get(struct outer *value);
                int main(void) { struct outer value = { .number = fallback }; return get(&value) - 9; }
                """);
            Should.NotThrow(() => Compiler.LinkObjects([first, second]));
        }
        finally { directory.Delete(recursive: true); }
    }
}
