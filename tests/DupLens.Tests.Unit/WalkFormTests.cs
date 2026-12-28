using DupLens.Roslyn;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace DupLens.Tests.Unit;

/// <summary>Loops and LINQ chains that compute the same share a form; anything else must not.</summary>
public sealed class WalkFormTests
{
    private const string Types = """
        internal sealed class Order { public int Total { get; set; } public int Tax { get; set; } public bool Paid { get; set; } public double Rate { get; set; } public string Name { get; set; } = ""; public List<int> Lines { get; } = new(); }
        internal sealed record Row(int Total, int Tax) { public string Note { get; init; } = ""; public string Text { get; init; } = ""; }
        internal static class Services { public static T Get<T>() => default!; public static void Save<T>(T item) { } public static int Touch(Order o) => o.Total++; }
        """;

    private static readonly Lazy<List<MetadataReference>> Refs = new(() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)).Select(p => (MetadataReference)MetadataReference.CreateFromFile(p)).ToList());

    private static string? Form(string signature, string body)
    {
        var tree = CSharpSyntaxTree.ParseText("using System; using System.Linq; using System.Collections.Generic; " + Types + "internal static class C { internal static " + signature + " { " + body + " } }");
        var comp = CSharpCompilation.Create("W", [tree], Refs.Value, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var errors = comp.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        if (errors.Count != 0) throw new InvalidOperationException(string.Join(Environment.NewLine, errors));
        return BehaviorAnalyzer.WalkForm(tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Last(), comp.GetSemanticModel(tree));
    }

    private const string Numbers = "int M(List<int> data,List<int> other)";
    private const string Orders = "int M(List<Order> data)";
    private const string Queue = "int M(Queue<int> queue,List<int> data)";

    [Test]
    [Arguments(Numbers, "int s=0; for(int i=0;i<data.Count;i++){if(data[i]>2)s+=data[i];} return s;")]
    [Arguments(Numbers, "int s=0; int i=0; while(i<data.Count){if(data[i]>2)s+=data[i]; i++;} return s;")]
    [Arguments(Numbers, "int s=0; int i=0; while(i<data.Count){int x=data[i++]; if(x>2)s+=x;} return s;")]
    [Arguments(Numbers, "int s=0; foreach(int x in data.Where(v=>v>2)){s+=x;} return s;")]
    [Arguments(Numbers, "int s=0; foreach(int x in data){if(2<x)s+=x;} return s;")]
    [Arguments(Numbers, "return data.Where(v=>v>2).Sum();")]
    [Arguments(Numbers, "var big=data.Where(v=>v>2).ToList(); return big.Sum(v=>v);")]
    [Arguments(Numbers, "return (from v in data where v>2 select v).Sum();")]
    public async Task SameSum_HasTheSameForm(string signature, string body)
    {
        string? form = Form(signature, "int s=0; foreach(int x in data){if(!(x>2))continue; s+=x;} return s;");
        await Assert.That(form).IsNotNull();
        await Assert.That(Form(signature, body)).IsEqualTo(form);
    }

    [Test]
    [Arguments("for(int i=1;i<data.Count;i++){if(data[i]>2)s+=data[i];}")]
    [Arguments("for(int i=0;i<other.Count;i++){if(other[i]>2)s+=other[i];}")]
    [Arguments("for(int i=0;i<data.Count;i++){if(other[i]>2)s+=other[i];}")]
    [Arguments("for(int i=0;i<data.Count;i++){if(data[i]>2)s+=data[i]; i++;}")]
    [Arguments("for(int i=0;i<data.Count;i++){if(data[i]>2)s+=i;}")]
    [Arguments("int i=0; while(i<data.Count){i++; if(data[i]>2)s+=data[i];}")]
    [Arguments("int i=1; while(i<data.Count){if(data[i]>2)s+=data[i]; i++;}")]
    [Arguments("int i=0; while(i<data.Count){if(data[i]<=2)continue; s+=data[i]; i++;}")]
    [Arguments("foreach(int x in data){if(x>2)continue; s+=x;}")]
    [Arguments("foreach(int x in data){if(x>2)s+=(byte)x;}")]
    [Arguments("foreach(int x in data){if(x<=2)break; s+=x;}")]
    [Arguments("s=1; foreach(int x in data){if(x>2)s+=x;}")]
    public async Task AnotherSum_HasAnotherForm(string loop) =>
        await Assert.That(Form(Numbers, "int s=0; " + loop + " return s;"))
            .IsNotEqualTo(Form(Numbers, "int s=0; foreach(int x in data){if(!(x>2))continue; s+=x;} return s;"));

    [Test]
    [Arguments("IEnumerable<string> M(List<Order> data)", "foreach(var o in data){if(o.Paid)yield return o.Name;}", "return data.Where(o=>o.Paid).Select(o=>o.Name);")]
    [Arguments("List<Row> M(List<Order> data)", "var r=new List<Row>(); foreach(var o in data){r.Add(new Row(o.Total,o.Tax){Note=o.Name});} return r;", "return data.Select(o=>new Row(o.Total,o.Tax){Note=o.Name}).ToList();")]
    [Arguments("List<int> M(List<Order> data)", "var r=new List<int>(); foreach(var o in data){var t=Services.Touch(o); r.Add(t);} return r;", "return data.Select(Services.Touch).ToList();")]
    [Arguments("bool M(List<Order> data,int id)", "foreach(var o in data){if(o.Total==id)return true;} return false;", "return data.Select(o=>o.Total).Contains(id);")]
    [Arguments("Order? M(List<Order> data)", "Order? found=null; foreach(var o in data){if(o.Lines.Count>0){found=o; break;}} return found;", "return data.FirstOrDefault(o=>o.Lines.Count!=0);")]
    [Arguments("int M(List<Order> data)", "foreach(var o in data){if(o.Paid)return o.Total;} return 0;", "return data.Where(o=>o.Paid).Select(o=>o.Total).FirstOrDefault();")]
    // Found on a real solution: an interface filled from [], a generic call on the element, lists of literals.
    [Arguments("ICollection<int> M(List<Order> data)", "ICollection<int> r=[]; foreach(var o in data){r.Add(o.Tax);} return r;", "return data.Select(o=>o.Tax).ToList();")]
    [Arguments("ICollection<int> M(List<Order> data)", "ICollection<int> r=new HashSet<int>(); foreach(var o in data){r.Add(o.Tax);} return r;", "return data.Select(o=>o.Tax).ToHashSet();")]
    [Arguments("void M(List<int> data,List<string> names)", "foreach(var x in data){Services.Save(x);}", "for(int i=0;i<data.Count;i++){Services.Save(data[i]);}")]
    [Arguments("void M(List<string> to)", "var a=new List<string>{\"a\",\"b\"}; foreach(var x in a){to.Add(x);}", "var a=new List<string>{\"a\",\"b\",\"c\"}; foreach(var x in a){to.Add(x);}")]
    [Arguments("bool M(List<Order> data)", "bool ok=true; foreach(var o in data){if(o.Tax<1||o.Total<2){ok=false; break;}} return ok;", "return data.All(o=>o.Tax>=1&&o.Total>=2);")]
    [Arguments("int M(List<Order> data)", "int n=0; foreach(var o in data){foreach(int l in o.Lines){if(l>3)n++;}} return n;", "return data.Sum(o=>o.Lines.Count(l=>l>3));")]
    public async Task ChainAndLoop_HaveTheSameForm(string signature, string loop, string chain)
    {
        string? form = Form(signature, loop);
        await Assert.That(form).IsNotNull();
        await Assert.That(Form(signature, chain)).IsEqualTo(form);
    }

    /// <summary>Each pair differs in a result, although the pieces are the same.</summary>
    [Test]
    // Two equal lists are two objects.
    [Arguments(Numbers, "var a=data.ToList(); var b=data.ToList(); a.Sort(); return b[0]+a.Count;", "var a=data.ToList(); var b=data.ToList(); a.Sort(); return a[0]+a.Count;")]
    // The source changes between the query and its use.
    [Arguments(Numbers, "int n=data.Count(x=>x>1); data.Clear(); return n;", "data.Clear(); return data.Count(x=>x>1);")]
    [Arguments(Numbers, "int n=0; foreach(int x in data)n+=x; data.Clear(); return n;", "data.Clear(); return data.Sum();")]
    [Arguments(Numbers, "var q=data.Where(x=>x>1); data.Clear(); return q.Count();", "var q=data.Where(x=>x>1).ToList(); data.Clear(); return q.Count();")]
    // An accumulator created anew for every element.
    [Arguments(Orders, "int t=0; foreach(var o in data){t+=o.Tax; o.Total=t;} return data.Count;", "foreach(var o in data){int t=0; t+=o.Tax; o.Total=t;} return data.Count;")]
    // Effects in another order.
    [Arguments(Queue, "int a=queue.Dequeue(); int b=queue.Dequeue(); return a-b+data.Sum();", "int a=queue.Dequeue(); int b=queue.Dequeue(); return b-a+data.Sum();")]
    // !(NaN < 1) is true, NaN >= 1 is false.
    [Arguments(Orders, "return data.Count(o=>!(o.Rate<1));", "return data.Count(o=>o.Rate>=1);")]
    [Arguments("int M(int?[] data)", "return data.Count(x=>!(x<1));", "return data.Count(x=>x>=1);")]
    // Another member is written or filled in.
    [Arguments(Orders, "foreach(var o in data){if(o.Paid)o.Total=1;} return data.Count;", "foreach(var o in data){if(o.Paid)o.Tax=1;} return data.Count;")]
    [Arguments("List<Row> M(List<Order> data)", "return data.Select(o=>new Row(o.Total,o.Tax){Note=o.Name}).ToList();", "return data.Select(o=>new Row(o.Total,o.Tax){Text=o.Name}).ToList();")]
    [Arguments(Orders, "return Services.Get<List<int>>().Sum()+data.Count;", "return Services.Get<HashSet<int>>().Sum()+data.Count;")]
    [Arguments("bool M(List<Order> data)", "bool seen=false; foreach(var o in data){seen=o.Paid; o.Paid=true;} return seen;", "bool seen=false; foreach(var o in data){seen=o.Paid; o.Paid=false;} return seen;")]
    [Arguments("int? M(List<Order> data)", "foreach(var o in data){if(o.Paid)return o.Total;} return null;", "return data.Where(o=>o.Paid).Select(o=>o.Total).FirstOrDefault();")]
    [Arguments("int? M(List<Order> data)", "foreach(var o in data){if(o.Paid)return o.Total;} return null;", "foreach(var o in data){if(o.Paid)return o.Total;} return 0;")]
    [Arguments("List<int> M(List<Order> data)", "return data.Select(o=>o.Total).Distinct().Where(t=>t>1).ToList();", "return data.Select(o=>o.Total).Where(t=>t>1).ToList();")]
    [Arguments("List<int> M(List<Order> data)", "return data.Where(o=>o.Total>1).Select(o=>o.Tax).ToList();", "return data.Select(o=>o.Tax).Where(t=>t>1).ToList();")]
    // The last match, not the first.
    [Arguments("Order? M(List<Order> data)", "Order? found=null; foreach(var o in data){if(o.Paid)found=o;} return found;", "return data.FirstOrDefault(o=>o.Paid);")]
    // A nested query over the outer element and over its own.
    [Arguments(Numbers, "return data.Count(x=>other.Any(y=>y==x));", "return data.Count(x=>other.Any(y=>y==y));")]
    [Arguments("long M(int[] data)", "long s=0; foreach(int x in data)s+=x; return s;", "return data.Sum();")]
    public async Task CloseButDifferent_HaveDifferentForms(string signature, string first, string second)
    {
        string? form = Form(signature, first);
        await Assert.That(form is null || form != Form(signature, second)).IsTrue();
    }

    [Test]
    [Arguments(Numbers, "int b=data.Count*2; return b+other.Count;")]
    [Arguments(Numbers, "int s=0; foreach(int x in data){s+=x switch{1=>2,_=>3};} return s;")]
    [Arguments(Numbers, "int s=0; foreach(int x in data){lock(data){s+=x;}} return s;")]
    public async Task WithoutAWalkOrFullNotation_ThereIsNoForm(string signature, string body) =>
        await Assert.That(Form(signature, body)).IsNull();
}
