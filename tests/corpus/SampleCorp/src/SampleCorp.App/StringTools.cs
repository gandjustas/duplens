namespace SampleCorp.App;

/// <summary>T1: verbatim copy of ReportBuilder.BuildHeader (comments/formatting differ — trivia is ignored).</summary>
public sealed class StringTools
{
    public string BuildHeader(string title, DateTime now)
    {
        // copied from ReportBuilder
        var lines = new List<string>();
        lines.Add(title.ToUpperInvariant());
        lines.Add(now.ToString("yyyy-MM-dd"));
        lines.Add(new string('=', 40));
        string header = string.Join(Environment.NewLine, lines);
        return header;
    }
}
