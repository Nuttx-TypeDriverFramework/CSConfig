"""Host-only compiler regression: binding, mapped lines and live three-state conditions."""
from pathlib import Path
import subprocess
import tempfile


HERE = Path(__file__).resolve().parent
API_DIR = HERE.parent / "Config"
API_FILES = [
    "Menu.cs", "Symbol.cs", "Modules.cs", "Authoring.cs", "RuleValue.cs", "SidecarModel.cs",
    "Item.cs", "SessionScope.cs", "HostedMenu.cs", "ItemState.cs", "MenuGraph.cs", "MenuSession.cs", "RuleCells.cs",
]


def run(*args, fail=False):
    result = subprocess.run(args, encoding="utf-8", errors="replace", capture_output=True)
    if (result.returncode != 0) != fail:
        raise AssertionError(result.stdout + result.stderr)
    return result.stdout + result.stderr


def main():
    with tempfile.TemporaryDirectory() as folder:
        tmp = Path(folder)
        run("dotnet", "build", str(HERE / "CSConfig.AuthorCompiler.csproj"), "--artifacts-path", str(tmp / "compiler"), "-v:q")
        compiler = tmp / "compiler/bin/CSConfig.AuthorCompiler/debug/CSConfig.AuthorCompiler.dll"
        a = tmp / "a/CSConfig.cs"
        b = tmp / "b/CSConfig.cs"
        a.parent.mkdir()
        b.parent.mkdir()
        a.write_text("""using CSConfig.Runtime;
internal static class Example
{
    public static void Define(IMenu menu, Func<RuleValue> live)
    {
        if (live())
            Add(menu);
        else if (false)
            menu.Config<bool>("UNREACHABLE");
        else
            menu.Config<bool>("ELSE");
        if (live()) { menu.Menu("Submenu", group => {
            if (live()) group.Config<bool>("INNER");
        }); }
        if (Business(1)) Fake.Config();
        if (global::CSConfig.Runtime.Symbols.Probe.Value) { }
    }
    public static void Effects(IMenu menu) {
        if (Symbols.Probe.Value) {
            int supplied = Fake.Level();
            if (supplied == 7) Fake.Enable();
        }
        menu.Menu("Local", nested => {
            if (Symbols.Gate.Raw) Symbols.Output.Raw = "y";
        });
    }
    static void Add(IMenu current) => current.Config<bool>("YES");
    static bool Business(int x) { if (x < 1) return false; return true; }
}
enum Platform { Arm, Sim }
internal static class Processor {
    public static void Define(IMenu menu) {
        var architecture = menu.Choice<Platform>(choice => {
            choice.Option(Platform.Arm, "ARCH_ARM", "Arm");
            choice.Option(Platform.Sim, "ARCH_SIM", "Simulator");
        });
        if (architecture.Value == Platform.Arm) menu.Comment("Arm details");
        if (Platform.Sim == architecture.Value) menu.Comment("Simulator details");
        if (architecture.Value != Platform.Arm) menu.Comment("Other");
        if (architecture.Is(Platform.Sim) || Symbols.Probe.Value) menu.Comment("Shared");
    }
}
""", encoding="utf-8")
        b.write_text("""using CSConfig.Runtime;
internal static class Fake {
    public static void Config() {}
    public static int Level() => 7;
    public static void Enable() => Symbols.Output.Value = Tristate.Yes;
}""", encoding="utf-8")
        symbols = tmp / "Symbols.g.cs"
        symbols.write_text("namespace CSConfig.Runtime; public static class Symbols { public static readonly Symbol<bool> Probe = new(\"PROBE\"); public static readonly Symbol<Tristate> Output = new(\"OUTPUT\"); public static readonly Symbol<Tristate> Gate = new(\"GATE\"); }", encoding="utf-8")
        paths = tmp / "paths.txt"
        paths.write_text(f"{a}\n{b}\n{symbols}\n", encoding="utf-8")
        output = tmp / "generated"
        run("dotnet", str(compiler), str(paths), str(output))
        generated = sorted(output.glob("*.g.cs"))
        assert len(generated) == 2
        source = generated[0].read_text(encoding="utf-8-sig")
        assert source.count("global::CSConfig.Runtime.AuthorBranches.If(") == 9
        assert source.count("optionOwner: () => architecture.SymbolFor(") == 2
        assert "if (Business(1)) Fake.Config();" in source and "if (x < 1) return false;" in source

        host = tmp / "host"
        host.mkdir()
        includes = [symbols, *generated, *(API_DIR / name for name in API_FILES)]
        items = "".join(f'<Compile Include="{p}"/>' for p in includes)
        project = host / "Host.csproj"
        project.write_text(f"""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>
<TargetFramework>net10.0</TargetFramework><AssemblyName>CSConfig.Runtime</AssemblyName><ImplicitUsings>enable</ImplicitUsings>
<Nullable>enable</Nullable><OutputType>Exe</OutputType></PropertyGroup><ItemGroup>
{items}</ItemGroup></Project>""", encoding="utf-8")
        (host / "Program.cs").write_text("""
using CSConfig.Runtime;
var menu = new SidecarBuilder();
string live = "n";
Example.Define(menu, () => RuleValue.From(live));
var rows = menu.Statements.ToArray();
var first = rows.First(x => x.Keyword == "if");
if (first.Line != 6 || rows.Single(x => x.Text == "YES").Line != 27)
    throw new Exception("CallerLineNumber no longer identifies the author source.");
RuleValue module = RuleValue.From("m");
if ((module || RuleValue.From("y")).ToString() != "y" || (module && RuleValue.From("n")).ToString() != "n")
    throw new Exception("Module-valued logical operands must evaluate their right operand.");
var negative = rows.Where(x => x.Keyword == "if").Skip(1).First();
var context = new RuleContext();
foreach (var (value, inverse) in new[]{("n","y"),("m","m"),("y","n")}) {
    live = value;
    if (first.Condition!(context) != value || negative.Condition!(context) != inverse)
        throw new Exception("Captured three-state condition or its else branch changed.");
}
var effects = new SidecarBuilder();
Example.Effects(effects);
var actions = effects.Statements.Where(x => x.Effect != null).ToArray();
if (actions.Length != 2) throw new Exception("Expected two executable C# rules.");
RuleContext.Active = context;
try {
    foreach (var (probe, gate, expected) in new[]{("n","m",1),("y","m",2),("n","n",0)}) {
        context.Resolve = name => name switch { "PROBE" => probe, "GATE" => gate, _ => name };
        context.Writes = new();
        context.WriteLimit = 2;
        foreach (var action in actions) action.Effect!();
        if (context.Writes.GetValueOrDefault("OUTPUT") != expected)
            throw new Exception("Cross-module effects or module rank changed.");
    }
} finally { RuleContext.Active = null; }
""", encoding="utf-8")
        run("dotnet", "run", "--project", str(project))

        a.write_text("""using CSConfig.Runtime;
class Bad { void Define(IMenu a, IMenu b) {
    if (true) { a.Comment("one"); b.Comment("two"); }
} }
""", encoding="utf-8")
        diagnosis = run("dotnet", str(compiler), str(paths), str(output), fail=True)
        assert f"{a}(3,5)" in diagnosis and "one existing" in diagnosis, diagnosis
    print("Author compiler host checks passed")


if __name__ == "__main__":
    main()
