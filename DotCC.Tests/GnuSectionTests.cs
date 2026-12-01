using System;
using System.IO;
using System.Text;
using Shouldly;
using Xunit;

namespace DotCC.Tests;

public sealed class GnuSectionTests
{
    [Fact]
    public void Anonymous_members_promote_zero_extent_fields_without_a_CLR_byref()
    {
        var directory = Directory.CreateTempSubdirectory("dotcc-empty-promotion-");
        try
        {
            var source = Path.Combine(directory.FullName, "locks.c");
            File.WriteAllText(source, """
                struct empty { };
                struct owner {
                    union { struct { struct empty alias; const struct empty readonly_alias; }; };
                    unsigned char next;
                };
                int write_lock(struct owner *holder) { holder->alias = (struct empty){}; return holder->next; }
                """);
            string obj = Compiler.EmitObject(source, outputOptions: new(EmitRamData: true));
            obj.ShouldContain(" alias { get => default; set { } }");
            obj.ShouldContain(" readonly_alias { get => default; }");
            obj.ShouldNotContain(" alias => ref ");
            obj.ShouldNotContain(" readonly_alias => ref ");
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void Ram_records_reserve_initialized_flexible_tails()
    {
        var directory = Directory.CreateTempSubdirectory("dotcc-flexible-size-");
        try
        {
            var source = Path.Combine(directory.FullName, "tails.c");
            File.WriteAllText(source, """
                struct record { long count; char bytes[]; };
                struct record first = { 1, { 3 } };
                __attribute__((section(".records"))) struct record second = { 2, { 4, 5 } };
                """);
            var obj = Compiler.EmitObject(source, outputOptions: new(EmitRamData: true));
            obj.ShouldContain("c-data:data definition first LmRhdGE= 9 8");
            obj.ShouldContain("c-section:data definition second LnJlY29yZHM= 10 8");
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void Object_records_declarations_and_definitions_with_their_sections()
    {
        var directory = Directory.CreateTempSubdirectory("dotcc-section-");
        try
        {
            var source = Path.Combine(directory.FullName, "sections.c");
            File.WriteAllText(source, """
                extern __attribute__((section(".data" "..shared"))) __typeof__(unsigned long) state;
                unsigned long state = 7;
                extern __attribute__((section(".init.data"))) int elsewhere;
                int initialize(void) __attribute__((section(".init.text")));
                int initialize(void) { return 1; }
                void (*__attribute__((section(".init.data"))) late)(void);
                typedef int (*initcall_t)(void);
                static initcall_t handler __attribute__((used)) __attribute__((section(".initcall1.init"))) = initialize;
                static const char option_name[] __attribute__((section(".init.rodata"))) __attribute__((aligned(1))) = "root";
                static struct option { const char *name; initcall_t init; } option_decl
                    __attribute__((used)) __attribute__((section(".init.setup"))) = { option_name, initialize };
                int ordinary;
                """);
            var fragment = Compiler.EmitObject(source);
            var lines = fragment.Split('\n');
            lines.ShouldContain(Record("data definition state", ".data..shared") + " 8 8");
            lines.ShouldContain(Record("data declaration elsewhere", ".init.data"));
            lines.ShouldContain(Record("function definition initialize", ".init.text"));
            lines.ShouldContain(Record("data definition late", ".init.data") + " 8 8");
            lines.ShouldContain(line => line.StartsWith("//!!dotcc-obj c-section:data definition handler__", StringComparison.Ordinal)
                && line.EndsWith(" LmluaXRjYWxsMS5pbml0 8 8", StringComparison.Ordinal));
            lines.ShouldContain(line => line.StartsWith("//!!dotcc-obj c-section:data definition option_name__", StringComparison.Ordinal)
                && line.EndsWith(" LmluaXQucm9kYXRh 5 1", StringComparison.Ordinal));
            lines.ShouldContain(line => line.StartsWith("//!!dotcc-obj c-section:data definition option_decl__", StringComparison.Ordinal)
                && line.EndsWith(" LmluaXQuc2V0dXA= 16 8", StringComparison.Ordinal));
            lines.ShouldNotContain(line => line.StartsWith("//!!dotcc-obj c-section:", StringComparison.Ordinal)
                && line.Contains(" ordinary ", StringComparison.Ordinal));

            var obj = Path.Combine(directory.FullName, "sections.cs");
            File.WriteAllText(obj, fragment);
            Should.Throw<CompileException>(() => Compiler.LinkObjects([obj]))
                .Message.ShouldContain("handles GNU section placement");
        }
        finally { directory.Delete(recursive: true); }
    }

    private static string Record(string symbol, string section)
        => "//!!dotcc-obj c-section:" + symbol + " " + Convert.ToBase64String(Encoding.UTF8.GetBytes(section));

    [Fact]
    public void Ram_layout_places_initialized_flexible_members_with_their_header()
    {
        var directory = Directory.CreateTempSubdirectory("dotcc-flexible-ram-");
        try
        {
            var source = Path.Combine(directory.FullName, "data.c");
            var fragment = Path.ChangeExtension(source, ".cs");
            var layout = Path.Combine(directory.FullName, "layout.json");
            File.WriteAllText(source, "struct values { int count; int tail[]; }; "
                + "struct values initial = { 2, { 4, 7 } }; int read_tail(void) { return initial.tail[1]; }");
            File.WriteAllText(fragment, Compiler.EmitObject(source, outputOptions: new(EmitRamData: true)));
            File.WriteAllText(layout, """{"_end":4096,"initial":1024}""");
            var linked = Compiler.LinkObjects([fragment], emit: EmitMode.ManagedLib, outputOptions: new(SectionLayout: layout));
            linked.ShouldContain("__dotccSectionBase + 1024UL");
            linked.ShouldContain("tail[1] = 7;");
            linked.ShouldNotContain("__dotcc_flexible_initial");
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void Ram_link_preserves_addresses_of_void_linker_labels()
    {
        var directory = Directory.CreateTempSubdirectory("dotcc-void-linker-labels-");
        try
        {
            var source = Path.Combine(directory.FullName, "notes.c");
            var fragment = Path.ChangeExtension(source, ".cs");
            var layout = Path.Combine(directory.FullName, "layout.json");
            File.WriteAllText(source, """
                extern const void notes_start, notes_end;
                long notes_size(void) { return &notes_end - &notes_start; }
                """);
            File.WriteAllText(fragment, Compiler.EmitObject(source, outputOptions: new(EmitRamData: true)));
            File.WriteAllText(layout, """{"_end":4096,"notes_start":128,"notes_end":160}""");
            var linked = Compiler.LinkObjects([fragment], emit: EmitMode.ManagedLib, outputOptions: new(SectionLayout: layout));
            linked.ShouldContain("ref byte notes_start");
            linked.ShouldContain("ref byte notes_end");
            linked.ShouldNotContain("ref void notes_start");
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void Ram_layout_omits_discarded_data_and_rejects_retained_references()
    {
        var directory = Directory.CreateTempSubdirectory("dotcc-discarded-data-");
        try
        {
            var source = Path.Combine(directory.FullName, "data.c");
            var fragment = Path.ChangeExtension(source, ".cs");
            var layout = Path.Combine(directory.FullName, "layout.json");
            File.WriteAllText(layout, """{"_end":4096,"metadata":null}""");
            string Link(string function)
            {
                File.WriteAllText(source, "int metadata __attribute__((section(\".discard\"))) = 42;\n" + function);
                File.WriteAllText(fragment, Compiler.EmitObject(source, outputOptions: new(EmitRamData: true)));
                return Compiler.LinkObjects([fragment], emit: EmitMode.ManagedLib,
                    outputOptions: new(SectionLayout: layout));
            }
            Link("int read_value(void) { return 0; }").ShouldNotContain("int metadata");
            Should.Throw<CompileException>(() => Link("int read_value(void) { return metadata; }"))
                .Message.ShouldContain("references discarded data 'metadata'");
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void Ram_link_uses_the_selected_weak_data_definition()
    {
        var directory = Directory.CreateTempSubdirectory("dotcc-weak-data-");
        try
        {
            string Compile(string name, string body)
            {
                var source = Path.Combine(directory.FullName, name + ".c");
                File.WriteAllText(source, body);
                var fragment = Path.ChangeExtension(source, ".cs");
                File.WriteAllText(fragment, Compiler.EmitObject(source, outputOptions: new(EmitRamData: true)));
                return fragment;
            }
            var weak = Compile("weak", "int choice __attribute__((weak)) = 221;\nint read_choice(void) { return choice; }");
            var strong = Compile("strong", "int choice = 114;");
            var layout = Path.Combine(directory.FullName, "layout.json");
            File.WriteAllText(layout, """{"_end":4096,"choice":128}""");
            var options = new CSharpOutputOptions(SectionLayout: layout);
            var fallback = Compiler.LinkObjects([weak], emit: EmitMode.ManagedLib, outputOptions: options);
            fallback.ShouldContain(" = 221;");
            var resolved = Compiler.LinkObjects([weak, strong], emit: EmitMode.ManagedLib, outputOptions: options);
            resolved.ShouldContain(" = 114;");
            resolved.ShouldNotContain(" = 221;");
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void External_prototypes_keep_the_identity_of_an_enum_defined_later()
    {
        var directory = Directory.CreateTempSubdirectory("dotcc-forward-enum-");
        try
        {
            const string definition = "enum phase { ready, running };";
            string Compile(string name, string text)
            {
                var source = Path.Combine(directory.FullName, name + ".c");
                File.WriteAllText(source, text);
                var fragment = Path.ChangeExtension(source, ".cs");
                File.WriteAllText(fragment, Compiler.EmitObject(source, outputOptions: new(EmitRamData: true)));
                return fragment;
            }
            var caller = Compile("caller", "enum phase; extern int select_value(enum phase phase);\n"
                + definition + "\nint run(void) { return select_value(running); }");
            var callee = Compile("callee", definition + "\nint select_value(enum phase phase) { return phase; }");
            var layout = Path.Combine(directory.FullName, "layout.json");
            File.WriteAllText(layout, """{"_end":4096}""");
            Compiler.LinkObjects([caller, callee], emit: EmitMode.ManagedLib, outputOptions: new(SectionLayout: layout))
                .ShouldContain("select_value(");
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void Ordinary_link_checks_section_declarations_when_it_provides_the_symbol()
    {
        var directory = Directory.CreateTempSubdirectory("dotcc-section-declarations-");
        try
        {
            var source = Path.Combine(directory.FullName, "main.c");
            File.WriteAllText(source, """
                extern int missing __attribute__((section(".init.data")));
                int main(void) { return 0; }
                """);
            var main = Path.ChangeExtension(source, ".cs");
            File.WriteAllText(main, Compiler.EmitObject(source));
            Compiler.LinkObjects([main]).ShouldContain("main(");

            var definitionSource = Path.Combine(directory.FullName, "definition.c");
            File.WriteAllText(definitionSource, "int missing = 7;");
            var definition = Path.ChangeExtension(definitionSource, ".cs");
            File.WriteAllText(definition, Compiler.EmitObject(definitionSource));
            Should.Throw<CompileException>(() => Compiler.LinkObjects([main, definition]))
                .Message.ShouldContain("handles GNU section placement");
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void Call_to_function_with_error_attribute_diagnoses_live_code()
    {
        var directory = Directory.CreateTempSubdirectory("dotcc-error-attribute-");
        try
        {
            var source = Path.Combine(directory.FullName, "error.c");
            File.WriteAllText(source, """
                int example(int x) {
                    extern void reject(void) __attribute__((__error__("bad value")));
                    if (x) reject();
                    return 0;
                }
                """);
            Should.Throw<CompileException>(() => Compiler.EmitObject(source))
                .Message.ShouldContain("bad value");
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void Ram_objects_diagnose_GNU_error_calls_after_pruning_unused_inline_bodies()
    {
        var directory = Directory.CreateTempSubdirectory("dotcc-ram-error-attribute-");
        try
        {
            var source = Path.Combine(directory.FullName, "error.c");
            var fragment = Path.ChangeExtension(source, ".cs");
            var layout = Path.Combine(directory.FullName, "layout.json");
            File.WriteAllText(layout, """{"_end":4096}""");
            const string header = """
                static inline void guard(int x) {
                    extern void reject(void) __attribute__((__error__("bad value")));
                    if (x) reject();
                }
                """;
            void Compile(string body)
            {
                File.WriteAllText(source, header + "\n" + body);
                File.WriteAllText(fragment, Compiler.EmitObject(source, outputOptions: new(EmitRamData: true)));
            }
            var options = new CSharpOutputOptions(SectionLayout: layout, PruneUnusedInline: true);
            Compile("int main(void) { return 0; }");
            var data = Path.Combine(directory.FullName, "data.c");
            File.WriteAllText(data, "int value;");
            var dataFragment = Path.ChangeExtension(data, ".cs");
            File.WriteAllText(dataFragment, Compiler.EmitObject(data, outputOptions: new(EmitRamData: true)));
            File.WriteAllText(layout, """{"_end":4096,"value":1024}""");
            Compiler.LinkObjects([fragment, dataFragment], emit: EmitMode.ManagedLib, outputOptions: options)
                .ShouldNotContain("reject()");
            Compile("int main(int argc, char **argv) { guard(argc); return 0; }");
            Should.Throw<CompileException>(() => Compiler.LinkObjects([fragment], emit: EmitMode.ManagedLib, outputOptions: options))
                .Message.ShouldContain("bad value");
            Compile("void (*hook)(int) = guard;");
            File.WriteAllText(layout, """{"_end":4096,"hook":1040}""");
            Should.Throw<CompileException>(() => Compiler.LinkObjects([fragment], emit: EmitMode.ManagedLib, outputOptions: options))
                .Message.ShouldContain("bad value");
            var trapped = Compiler.LinkObjects([fragment], emit: EmitMode.ManagedLib,
                outputOptions: options with { RuntimeGnuGuards = true });
            var message = Convert.ToBase64String(Encoding.UTF8.GetBytes("call to 'reject' declared with GNU error attribute: bad value"));
            trapped.ShouldContain("global::System.Convert.FromBase64String(\"" + message + "\")");
            trapped.ShouldNotContain("reject();");
            Compile("extern void reject_number(int) __attribute__((error(\"bad number\"))); "
                + "void check_number(int x) { reject_number(x++); }");
            Should.Throw<CompileException>(() => Compiler.LinkObjects([fragment], emit: EmitMode.ManagedLib,
                outputOptions: options with { RuntimeGnuGuards = true })).Message.ShouldContain("bad number");
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void Closed_image_keeps_only_live_or_requested_external_callback_addresses()
    {
        var directory = Directory.CreateTempSubdirectory("dotcc-image-pointers-");
        try
        {
            var source = Path.Combine(directory.FullName, "image.c");
            var obj = Path.ChangeExtension(source, ".cs");
            var layout = Path.Combine(directory.FullName, "layout.json");
            File.WriteAllText(layout, """{"_end":4096,"hook":1024}""");
            File.WriteAllText(source, """
                extern int unused_external(int);
                extern int live_external(int);
                extern int host_external(int);
                static void unused_helper(void) { int (*p)(int) = unused_external; p(2); }
                int (*hook)(int) = live_external;
                """);
            var preprocess = new CPreprocessingOptions([], stableFunctionPointers: ["host_external"]);
            File.WriteAllText(obj, Compiler.EmitObject(source, preprocessing: preprocess, outputOptions: new(EmitRamData: true)));
            var linked = Compiler.LinkObjects([obj], emit: EmitMode.ManagedLib,
                outputOptions: new(SectionLayout: layout, PruneUnusedStatic: true));
            linked.ShouldNotContain("unused_external");
            linked.ShouldContain("live_external");
            linked.ShouldContain("host_external");
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void Ram_objects_share_transitive_declaration_sets_and_keep_compatibility_checks()
    {
        var directory = Directory.CreateTempSubdirectory("dotcc-ram-declaration-sets-");
        try
        {
            const string header = """
                struct left { int value; };
                struct right { int value; };
                struct parent { struct left *left; struct right *right; };
                extern int shared(struct parent *root);
                """;
            string Emit(string stem, string sourceText, bool compact)
            {
                var source = Path.Combine(directory.FullName, stem + ".c");
                File.WriteAllText(source, sourceText);
                var fragment = Path.ChangeExtension(source, ".cs");
                File.WriteAllText(fragment, Compiler.EmitObject(source, outputOptions: new(EmitRamData: compact)));
                return fragment;
            }
            var compact = Emit("compact", header + "\nint main(void) { return 0; }", true);
            File.ReadAllText(compact).ShouldContain("aggregate-declaration-set:");
            var legacy = Emit("legacy", header, false);
            Compiler.LinkObjects([compact, legacy]).ShouldContain("main(");
            var incompatible = Emit("incompatible", header.Replace("right { int", "right { long"), true);
            Should.Throw<CompileException>(() => Compiler.LinkObjects([compact, incompatible]));
        }
        finally { directory.Delete(recursive: true); }
    }
}
