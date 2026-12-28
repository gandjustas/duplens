using System.Text;
using DupLens.Cli;
using DupLens.Core;

Language.Use(Language.FromArguments(args), Environment.GetEnvironmentVariable("DUPLENS_LANG"));
var encoding = Console.OutputEncoding;
try
{
    Console.OutputEncoding = new UTF8Encoding(false); // names of methods and Russian texts do not fit into the old code pages of Windows
}
catch (IOException)
{
    // no console
}
try
{
    return await CliApp.RunAsync(args);
}
finally
{
    if (!Console.IsOutputRedirected) Console.OutputEncoding = encoding;
}
