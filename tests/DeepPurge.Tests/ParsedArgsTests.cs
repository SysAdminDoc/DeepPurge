using DeepPurge.Core.App;
using Xunit;

namespace DeepPurge.Tests;

public class ParsedArgsTests
{
    [Fact]
    public void Known_options_parse_and_anything_else_is_an_error()
    {
        var ok = ParsedArgs.From(new[]
        {
            @"C:\Users\you", "--delete", "--reference-folder", @"C:\Users\you\Documents\Keep", "--dry-run", "--min-age=5",
        });
        Assert.Empty(ok.Errors);
        Assert.Equal(new[] { @"C:\Users\you" }, ok.Positional);
        Assert.True(ok.HasFlag("delete") && ok.HasFlag("dry-run"));
        Assert.Equal(@"C:\Users\you\Documents\Keep", ok.GetOption("reference-folder"));
        Assert.Equal("5", ok.GetOption("min-age"));

        Assert.Contains("Unknown option --dryrun.", ParsedArgs.From(new[] { "junk", "--dryrun" }).Errors);
        Assert.Contains("--json doesn't take a value.", ParsedArgs.From(new[] { "--json=yes" }).Errors);
        Assert.Single(ParsedArgs.From(new[] { "--timeout" }).Errors);
        Assert.Single(ParsedArgs.From(new[] { "--timeout", "--silent" }).Errors);
    }
}
