using DupLens.Roslyn;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace DupLens.Tests.Unit;

public sealed class PublicApiTests
{
    private const string Library = """
        public interface IShape { }
        public class Old { } public class New { }
        public class Part : Old
        {
            public const int Size = 1;
            public int Get(int count = 1) => count + 1;
            public int Width { get; set; }
            internal int Hidden() => 1;
            private int Own() => 1;
        }
        public class Box<T> where T : Old { }
        public enum Mode { A = 1, B = 2 }
        public delegate int Call(int x);
        public struct Point { }
        internal class Inner { public int Value() => 1; }
        """;

    private static string Hash(string source) => PublicApi.Hash(CSharpCompilation.Create("L", [CSharpSyntaxTree.ParseText(source)],
        TestRefs.Value, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)));

    private static string Edit(string before, string after) =>
        Library.Contains(before, StringComparison.Ordinal) ? Library.Replace(before, after, StringComparison.Ordinal) : throw new ArgumentException(before, nameof(before));

    [Test]
    [Arguments("public int Get", "public long Get")]
    [Arguments("public int Get", "public static int Get")]
    [Arguments("int count = 1", "int count = 2")]
    [Arguments("int count = 1", "int total = 1")]
    [Arguments("public int Width { get; set; }", "public int Width { get; }")]
    [Arguments("public int Width", "public string Width")]
    [Arguments("class Part : Old", "class Part : New")]
    [Arguments("class Part : Old", "class Part : Old, IShape")]
    [Arguments("class Part : Old", "sealed class Part : Old")]
    [Arguments("public class Part : Old", "internal class Part : Old")]
    [Arguments("where T : Old", "where T : New")]
    [Arguments("Size = 1", "Size = 2")]
    [Arguments("B = 2", "B = 3")]
    [Arguments("enum Mode", "enum Mode : long")]
    [Arguments("delegate int Call", "delegate long Call")]
    [Arguments("public int Get", "[System.Runtime.CompilerServices.OverloadResolutionPriority(1)] public int Get")]
    [Arguments("public int Get", "[System.Obsolete(\"old\", true)] public int Get")]
    [Arguments("(int count = 1)", "([System.Runtime.CompilerServices.CallerLineNumber] int count = 1)")]
    [Arguments("public class Box", "[System.Obsolete] public class Box")]
    [Arguments("public struct Point", "public readonly struct Point")]
    [Arguments("public struct Point", "public ref struct Point")]
    public async Task VisibleChange_ChangesTheHash(string before, string after) =>
        await Assert.That(Hash(Edit(before, after))).IsNotEqualTo(Hash(Library));

    /// <summary>Otherwise every edit of a library would rescan everything that depends on it.</summary>
    [Test]
    [Arguments("count + 1", "count + 2")]
    [Arguments("internal int Hidden", "internal long Hidden")]
    [Arguments("private int Own", "private long Own")]
    [Arguments("public int Value", "public long Value")]
    public async Task HiddenChange_KeepsTheHash(string before, string after) =>
        await Assert.That(Hash(Edit(before, after))).IsEqualTo(Hash(Library));

    [Test]
    [Arguments("internal int Hidden", "internal long Hidden")]
    [Arguments("public int Value", "public long Value")]
    public async Task InternalsOpenedToAFriend_Count(string before, string after)
    {
        const string friend = "[assembly: System.Runtime.CompilerServices.InternalsVisibleTo(\"F\")]\n";
        await Assert.That(Hash(friend + Edit(before, after))).IsNotEqualTo(Hash(friend + Library));
    }
}
