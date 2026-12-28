using System.Collections.Immutable;
using DupLens.Core;
using DupLens.Roslyn;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace DupLens.Tests.Unit;

/// <summary>0.7.0 behavior layer: the Quality-corpus transformations as unit cases.
/// Behavior-preserving edits (renames, literals, guards, intermediate variables, loop form,
/// dead calls, rethrow try-wraps) stay Equivalent/Extended; meaning changes diverge.</summary>
public sealed class BehaviorTests
{
    private const string Base =
        "internal static int M(int[] data) { int s = 0; foreach (var x in data) { if (!(x > 2)) continue; s += x; } return s; }";

    private static readonly Lazy<List<MetadataReference>> Refs = new(() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
            .ToList());

    private static ImmutableArray<string> BehaviorOf(string method)
    {
        var tree = CSharpSyntaxTree.ParseText("using System; using System.Linq; using System.Collections.Generic; internal static class C { " + method + " }");
        var comp = CSharpCompilation.Create("B", [tree], Refs.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var errors = comp.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        if (errors.Count != 0) throw new InvalidOperationException(string.Join(Environment.NewLine, errors));
        var model = comp.GetSemanticModel(tree);
        var node = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().First();
        var (behavior, _) = BehaviorAnalyzer.Analyze(node, model);
        if (behavior.IsDefaultOrEmpty) throw new InvalidOperationException("Missing behavior for " + method);
        return behavior;
    }

    /// <summary>Every pair of this corpus is compared both ways: the verdict must not depend on the order of files.</summary>
    private static BehaviorCompat Pair(string a, string b)
    {
        var (first, second) = (BehaviorOf(a), BehaviorOf(b));
        var verdict = BehaviorDiff.Classify(first, second);
        var reversed = BehaviorDiff.Classify(second, first);
        if (verdict != reversed) throw new InvalidOperationException($"{verdict}, but {reversed} when reversed: {a} / {b}");
        return verdict;
    }

    [Test]
    public async Task MovedDeclaration_IsExtendedInBothOrders() =>
        await Assert.That(Pair("static int M(int x) { int n = 1; x++; return x; }", "static int M(int x) { x++; int n = 1; return x; }"))
            .IsEqualTo(BehaviorCompat.Extended);

    [Test]
    public async Task Identical_AndRenamed_AndLiteralChanged_AreEquivalent()
    {
        await Assert.That(Pair(Base, Base)).IsEqualTo(BehaviorCompat.Equivalent);
        string renamed = System.Text.RegularExpressions.Regex.Replace(Base, @"\bdata\b", "values",
            System.Text.RegularExpressions.RegexOptions.NonBacktracking);
        renamed = System.Text.RegularExpressions.Regex.Replace(renamed, @"\bs\b", "acc",
            System.Text.RegularExpressions.RegexOptions.NonBacktracking);
        renamed = System.Text.RegularExpressions.Regex.Replace(renamed, @"\bx\b", "amount",
            System.Text.RegularExpressions.RegexOptions.NonBacktracking);
        renamed = renamed.Replace("M(", "Sum(");
        await Assert.That(Pair(Base, renamed)).IsEqualTo(BehaviorCompat.Equivalent);
        string literals = Base.Replace("x > 2", "x > 4").Replace("int s = 0", "int s = 5");
        await Assert.That(Pair(Base, literals)).IsEqualTo(BehaviorCompat.Equivalent);
    }

    [Test]
    public async Task GuardAddition_IsExtended()
    {
        string g = Base.Replace("foreach", "if (data.Length == 0) return s; foreach");
        await Assert.That(Pair(Base, g)).IsEqualTo(BehaviorCompat.Extended);
    }

    [Test]
    public async Task IntermediateVariables_AreExtended()
    {
        string h = Base.Replace("s += x;", "var value = x; s += value;");
        await Assert.That(Pair(Base, h)).IsNotEqualTo(BehaviorCompat.Different);
        string i = Base.Replace("return s;", "var result = s; return result;");
        await Assert.That(Pair(Base, i)).IsNotEqualTo(BehaviorCompat.Different);
    }

    [Test]
    public async Task OperationChange_IsDifferent()
    {
        await Assert.That(Pair(Base, Base.Replace("s += x;", "s *= x;"))).IsEqualTo(BehaviorCompat.Different);
        await Assert.That(Pair(Base, Base.Replace("s += x;", "s = System.Math.Max(s, x);"))).IsEqualTo(BehaviorCompat.Different);
        string max = Base.Replace("s += x;", "s = System.Math.Max(s, x);");
        string min = Base.Replace("s += x;", "s = System.Math.Min(s, x);");
        await Assert.That(Pair(max, min)).IsEqualTo(BehaviorCompat.Different);
    }

    [Test]
    public async Task ConditionInversion_IsDifferent()
    {
        await Assert.That(Pair(Base, Base.Replace("if (!(x > 2))", "if ((x > 2))"))).IsEqualTo(BehaviorCompat.Different);
    }

    [Test]
    public async Task ResultSign_IsDifferent()
    {
        await Assert.That(Pair(Base, Base.Replace("return s;", "return -s;"))).IsEqualTo(BehaviorCompat.Different);
    }

    [Test]
    public async Task InputMutation_IsDifferent()
    {
        await Assert.That(Pair(Base, Base.Replace("return s;", "System.Array.Clear(data); return s;"))).IsEqualTo(BehaviorCompat.Different);
    }

    [Test]
    public async Task BreakInsteadOfContinue_IsDifferent()
    {
        await Assert.That(Pair(Base, Base.Replace("continue;", "break;"))).IsEqualTo(BehaviorCompat.Different);
    }

    [Test]
    public async Task LoopFormChanges_AreCompatible()
    {
        string forLoop = Base.Replace(
            "foreach (var x in data) { if (!(x > 2)) continue; s += x; }",
            "for (int j = 0; j < data.Length; j++) { var x = data[j]; if (!(x > 2)) continue; s += x; }");
        await Assert.That(Pair(Base, forLoop)).IsNotEqualTo(BehaviorCompat.Different);

        string whileLoop = Base.Replace(
            "foreach (var x in data) { if (!(x > 2)) continue; s += x; }",
            "int j = 0; while (j < data.Length) { var x = data[j++]; if (x > 2) { s += x; } }");
        await Assert.That(Pair(Base, whileLoop)).IsNotEqualTo(BehaviorCompat.Different);

        string where = Base.Replace(
            "foreach (var x in data) { if (!(x > 2)) continue; s += x; }",
            "foreach (var x in data.Where(item => item > 2)) { s += x; }");
        await Assert.That(Pair(Base, where)).IsNotEqualTo(BehaviorCompat.Different);
    }

    [Test]
    public async Task WhereFilter_WithSimpleAssignmentUpdate_IsCompatible()
    {
        // review: the accumulator update (s = Math.Min(s, x)) must not be eaten as "loop machinery"
        string a = "internal static int A(int[] data) { int s = 1000; foreach (var x in data) { if (!(x != 5)) continue; s = System.Math.Min(s, x); } return s; }";
        string q = "internal static int Q(int[] data) { int s = 1000; foreach(var x in data.Where(item => item != 5)) { s = System.Math.Min(s, x); } return s; }";
        await Assert.That(Pair(a, q)).IsEqualTo(BehaviorCompat.Equivalent);
    }

    [Test]
    public async Task DeadCallInsertion_IsExtended()
    {
        string dead = Base.Replace("int s = 0;", "int s = 0; System.GC.KeepAlive(null); System.GC.KeepAlive(null);");
        await Assert.That(Pair(Base, dead)).IsEqualTo(BehaviorCompat.Extended);
    }

    [Test]
    public async Task RethrowTryWrap_IsEquivalent()
    {
        string wrapped = "internal static int M(int[] data) { try { int s = 0; foreach (var x in data) { if (!(x > 2)) continue; s += x; } return s; } catch (System.Exception) { throw; } }";
        await Assert.That(Pair(Base, wrapped)).IsEqualTo(BehaviorCompat.Equivalent);
    }

    // review-2c88d12: four extra negative pairs the first behavior layer missed.
    private const string ForBase =
        "internal static int A(int[] data){int s=0; for(int i=0;i<data.Length;i++){var x=data[i]; if(x==0) continue; s+=100/x; if(s>10000) break;} return s;}";

    [Test]
    public async Task OperandOrder_NonCommutative_IsDifferent()
    {
        await Assert.That(Pair(ForBase, ForBase.Replace("s+=100/x;", "s+=x/100;"))).IsEqualTo(BehaviorCompat.Different);
        // commutative swap stays compatible
        await Assert.That(Pair(ForBase.Replace("s+=100/x;", "s+=100+x;"), ForBase.Replace("s+=100/x;", "s+=x+100;"))).IsNotEqualTo(BehaviorCompat.Different);
    }

    [Test]
    public async Task LoopStep_Changed_IsDifferent()
    {
        await Assert.That(Pair(ForBase, ForBase.Replace("i++", "i+=2"))).IsEqualTo(BehaviorCompat.Different);
    }

    [Test]
    public async Task EmptyCatch_Swallows_IsDifferent()
    {
        string wrapped = "internal static int B(int[] data){int s=0; try { for(int i=0;i<data.Length;i++){var x=data[i]; if(x==0) continue; s+=100/x; if(s>10000) break;} } catch {} return s;}";
        await Assert.That(Pair(ForBase, wrapped)).IsEqualTo(BehaviorCompat.Different);
    }

    [Test]
    public async Task Guard_ReturningFreshConstant_IsDifferent()
    {
        string guarded = ForBase.Replace("int s=0;", "int s=0; if(data.Length>0) return -1;");
        await Assert.That(Pair(ForBase, guarded)).IsEqualTo(BehaviorCompat.Different);
    }

    [Test]
    public async Task CanonicalFor_MatchesForeach_AndNeutralGuard()
    {
        string foreachBase = "internal static int A(int[] data){int s=0; foreach(var x in data){ if(x==0) continue; s+=100/x; if(s>10000) break;} return s;}";
        await Assert.That(Pair(ForBase, foreachBase)).IsNotEqualTo(BehaviorCompat.Different);
        string neutralGuard = ForBase.Replace("int s=0;", "int s=0; if(data.Length==0) return s;");
        await Assert.That(Pair(ForBase, neutralGuard)).IsNotEqualTo(BehaviorCompat.Different);
    }

    [Test]
    public async Task Guard_ReturningAccumulatorOnNonEmpty_IsDifferent()
    {
        // review-aa50321: returning the accumulator when data EXISTS skips the computation.
        string guarded = ForBase.Replace("int s=0;", "int s=0; if(data.Length>0) return s;");
        await Assert.That(Pair(ForBase, guarded)).IsEqualTo(BehaviorCompat.Different);
        string nullGuard = ForBase.Replace("int s=0;", "int s=0; if(data==null) throw new System.ArgumentNullException();");
        await Assert.That(Pair(ForBase, nullGuard)).IsNotEqualTo(BehaviorCompat.Different);
    }

    [Test]
    public async Task Guard_OnUnrelatedCollection_IsDifferent()
    {
        // review-6da5e2d: emptiness check must be on the ITERATED collection, not another one.
        string twoParam = "internal static int M(int[] data, int[] other){int s=0; for(int i=0;i<data.Length;i++){var x=data[i]; if(x==0) continue; s+=100/x; if(s>10000) break;} return s;}";
        string guardOther = twoParam.Replace("int s=0;", "int s=0; if(other.Length==0) return s;");
        await Assert.That(Pair(twoParam, guardOther)).IsEqualTo(BehaviorCompat.Different);
        string guardData = twoParam.Replace("int s=0;", "int s=0; if(data.Length==0) return s;");
        await Assert.That(Pair(twoParam, guardData)).IsNotEqualTo(BehaviorCompat.Different);
    }

    [Test]
    public async Task EmptyBehavior_IsUnknown()
    {
        await Assert.That(BehaviorDiff.Classify([], BehaviorOf(Base))).IsEqualTo(BehaviorCompat.Unknown);
        await Assert.That(BehaviorDiff.Classify(default, BehaviorOf(Base))).IsEqualTo(BehaviorCompat.Unknown);
    }

    [Test]
    public async Task Different_CarriesDiffDescription()
    {
        var compat = BehaviorDiff.Classify(BehaviorOf(Base), BehaviorOf(Base.Replace("s += x;", "s *= x;")), out string diff);
        await Assert.That(compat).IsEqualTo(BehaviorCompat.Different);
        await Assert.That(diff).Contains("Add");
        await Assert.That(diff).Contains("Mul");
    }

    // review-6da5e2d independent corpus: eight Default false positives — value provenance,
    // operation types and symbol identity must diverge.
    [Test]
    public async Task Independent_Negatives_Diverge()
    {
        await Assert.That(Pair(
            "internal static string M(string left,string right){var a=left.Trim(); var b=right.Trim(); if(a.Length==0)return b; return string.Concat(a,\"/\",b);}",
            "internal static string M(string left,string right){var a=left.Trim(); var b=right.Trim(); if(a.Length==0)return b; return string.Concat(b,\"/\",a);}"))
            .IsEqualTo(BehaviorCompat.Different); // Routing: call argument swap
        await Assert.That(Pair(
            "internal static int M(int? first,int? second){var a=first; var b=second; int value=a??b??0; return Math.Max(0,value);}",
            "internal static int M(int? first,int? second){var a=first; var b=second; int value=b??a??0; return Math.Max(0,value);}"))
            .IsEqualTo(BehaviorCompat.Different); // Priority: ?? order
        await Assert.That(Pair(
            "internal static decimal M(decimal credit,decimal debit){var a=decimal.Round(credit,2); var b=decimal.Round(debit,2); var balance=a-b; return balance;}",
            "internal static decimal M(decimal credit,decimal debit){var a=decimal.Round(credit,2); var b=decimal.Round(debit,2); var balance=b-a; return balance;}"))
            .IsEqualTo(BehaviorCompat.Different); // Account: subtraction operands
        await Assert.That(Pair(
            "internal static bool M(int flags,int required){if(required==0)return true; int overlap=flags&required; return overlap==required;}",
            "internal static bool M(int flags,int required){if(required==0)return true; int overlap=flags&required; return overlap==flags;}"))
            .IsEqualTo(BehaviorCompat.Different); // Mask: compared variable
        await Assert.That(Pair(
            "internal static double M(int part,int whole){if(whole==0)return 0; double fraction=(double)part/whole; return Math.Round(fraction,3);}",
            "internal static double M(int part,int whole){if(whole==0)return 0; double fraction=part/whole; return Math.Round(fraction,3);}"))
            .IsEqualTo(BehaviorCompat.Different); // Fraction: integer vs real division
        await Assert.That(Pair(
            "internal static int M(string input){int value=0; try{value=int.Parse(input,System.Globalization.CultureInfo.InvariantCulture);}catch(FormatException){value=input.Length;} return value;}",
            "internal static int M(string input){int value=0; try{value=int.Parse(input,System.Globalization.CultureInfo.InvariantCulture);}catch(FormatException){value=-input.Length;} return value;}"))
            .IsEqualTo(BehaviorCompat.Different); // Fallback: catch behavior
        await Assert.That(Pair(
            "internal static int M(DateTime stamp){var day=stamp.Date; int year=day.Year; int code=year*100+day.Month; return code;}",
            "internal static int M(DateTime stamp){var day=stamp.Date; int year=day.Year; int code=year*100+day.Day; return code;}"))
            .IsEqualTo(BehaviorCompat.Different); // Timestamp: Month vs Day
        await Assert.That(Pair(
            "internal static bool M(bool admin,bool enabled,bool guest){if(guest)return false; bool permitted=admin&&enabled; return permitted;}",
            "internal static bool M(bool admin,bool enabled,bool guest){if(guest)return false; bool permitted=admin||enabled; return permitted;}"))
            .IsEqualTo(BehaviorCompat.Different); // Access: && vs ||
    }

    [Test]
    public async Task Independent_RenamedPositives_StayCompatible()
    {
        await Assert.That(Pair(
            "internal static decimal M(decimal price,decimal rate){var cut=price*rate; var net=price-cut; if(net<0m)net=0m; return decimal.Round(net,2);}",
            "internal static decimal M(decimal price,decimal rate){decimal saving=price*rate; decimal due=price-saving; if(due<0m)due=0m; return decimal.Round(due,2);}"))
            .IsNotEqualTo(BehaviorCompat.Different); // Discount: renamed locals
        await Assert.That(Pair(
            "internal static int M(int[,] grid){int sum=0; int n=Math.Min(grid.GetLength(0),grid.GetLength(1)); for(int i=0;i<n;i++)sum+=grid[i,i]; return sum;}",
            "internal static int M(int[,] grid){int total=0; int length=Math.Min(grid.GetLength(0),grid.GetLength(1)); for(int row=0;row<length;row++)total+=grid[row,row]; return total;}"))
            .IsNotEqualTo(BehaviorCompat.Different); // Matrix: renamed locals
    }

    // review-dc7378b: the value SOURCE (receiver/owner/array) must be part of the role.
    [Test]
    public async Task ValueSource_IndexerPropertyCall_Diverges()
    {
        await Assert.That(Pair(
            "internal static int M(int[] left,int[] right,int i){int value=left[i]; if(value<0)return 0; int total=value*3; return total+1;}",
            "internal static int M(int[] left,int[] right,int i){int value=right[i]; if(value<0)return 0; int total=value*3; return total+1;}"))
            .IsEqualTo(BehaviorCompat.Different); // left[i] vs right[i]
        await Assert.That(Pair(
            "internal static int M(string left,string right){int n=left.Length; if(n==0)return 0; int size=n*2; return size+1;}",
            "internal static int M(string left,string right){int n=right.Length; if(n==0)return 0; int size=n*2; return size+1;}"))
            .IsEqualTo(BehaviorCompat.Different); // left.Length vs right.Length
        await Assert.That(Pair(
            "internal static string M(string left,string right){var key=left.Trim(); if(key.Length==0)return string.Empty; var normalized=key.ToUpperInvariant(); return normalized;}",
            "internal static string M(string left,string right){var key=right.Trim(); if(key.Length==0)return string.Empty; var normalized=key.ToUpperInvariant(); return normalized;}"))
            .IsEqualTo(BehaviorCompat.Different); // left.Trim() vs right.Trim()
    }

    [Test]
    public async Task ValueSource_RenameStaysCompatible()
    {
        string a = "internal static int M(int[] left,int[] right,int i){int value=left[i]; if(value<0)return 0; int total=value*3; return total+1;}";
        string renamed = a.Replace("left", "src");
        await Assert.That(Pair(a, renamed)).IsNotEqualTo(BehaviorCompat.Different);
    }

    // review-769eef7: indexer arguments and the iteration-index link must not be lost.
    [Test]
    public async Task Indexer_PropertyArguments_AndNonIterationIndex_Diverge()
    {
        await Assert.That(Pair(
            "internal static int M(List<int> data,int i,int j){int value=data[i]; if(value<0)return 0; int total=value*3; return total+1;}",
            "internal static int M(List<int> data,int i,int j){int value=data[j]; if(value<0)return 0; int total=value*3; return total+1;}"))
            .IsEqualTo(BehaviorCompat.Different); // List indexer data[i] vs data[j]
        await Assert.That(Pair(
            "internal static int M(int[] data,int j){int total=0; for(int i=0;i<data.Length;i++){var x=data[i]; if(x>0)total+=x;} return total;}",
            "internal static int M(int[] data,int j){int total=0; for(int i=0;i<data.Length;i++){var x=data[j]; if(x>0)total+=x;} return total;}"))
            .IsEqualTo(BehaviorCompat.Different); // loop binding data[i] vs data[j] (j not the index)
    }

    [Test]
    public async Task Indexer_LoopElementBinding_StillMatchesForeach()
    {
        string forLoop = "internal static int M(int[] data){int total=0; for(int i=0;i<data.Length;i++){var x=data[i]; if(x>0)total+=x;} return total;}";
        string foreachLoop = "internal static int M(int[] data){int total=0; foreach(var x in data){if(x>0)total+=x;} return total;}";
        await Assert.That(Pair(forLoop, foreachLoop)).IsNotEqualTo(BehaviorCompat.Different);
    }

    /// <summary>Found on a real solution: two walks that differ only in the collection they return.</summary>
    [Test]
    public async Task SpreadElements_ArePartOfTheComputation()
    {
        string Method(string query) => "internal static List<int> M(List<int[]> data){foreach(var x in data){if(x.Length==0)continue; return [.. " + query + "];} return [];}";
        await Assert.That(Pair(Method("x.Where(v=>v>1)"), Method("x.Select(v=>v+1)"))).IsEqualTo(BehaviorCompat.Different);
        await Assert.That(Pair(Method("x.Where(v=>v>1)"), Method("x.Where(v=>v>5)"))).IsEqualTo(BehaviorCompat.Equivalent);
    }

    [Test]
    [Arguments("internal static void M(List<int> data)", "data.Add(1);")]
    [Arguments("internal static async System.Threading.Tasks.Task M(System.Threading.Tasks.Task t)", "await t;")]
    public async Task ArrowBodyOfAVoidMember_EqualsTheBlockBody(string signature, string statement) =>
        await Assert.That(Pair(signature + " => " + statement, signature + " { " + statement + " }")).IsEqualTo(BehaviorCompat.Equivalent);

    [Test]
    public async Task ArrowBodyWithAValue_EqualsReturn() =>
        await Assert.That(Pair("internal static int M(int a) => a + 1;", "internal static int M(int a) { return a + 1; }")).IsEqualTo(BehaviorCompat.Equivalent);
}
