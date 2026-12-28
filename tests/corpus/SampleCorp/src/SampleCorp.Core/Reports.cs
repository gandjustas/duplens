namespace SampleCorp.Core;

public sealed class ReportBuilder
{
    public string BuildHeader(string title, DateTime now)
    {
        var lines = new List<string>();
        lines.Add(title.ToUpperInvariant());
        lines.Add(now.ToString("yyyy-MM-dd"));
        lines.Add(new string('=', 40));
        string header = string.Join(Environment.NewLine, lines);
        return header;
    }
}
