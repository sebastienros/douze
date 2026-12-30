using Douze.Cli;
using Douze.Workflow.Yaml;
using Xunit;

namespace Douze.Tests.Cli;

public class CommandLineTests
{
    [Fact]
    public void VarsKeepTheirOrder()
    {
        var commandLine = CommandLine.Parse(["--var", "og=false", "--env", "token=GITHUB_TOKEN", "--var", "title=a=b", "--var", "empty="]);

        Assert.Equal(
            [VarOverride.FromValue("og", "false"), VarOverride.FromVariable("token", "GITHUB_TOKEN"), VarOverride.FromValue("title", "a=b"), VarOverride.FromValue("empty", "")],
            commandLine.Vars);
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("docs.example.com")]
    [InlineData("192.168.1.20")]
    [InlineData("*")]
    public void Host(string host)
    {
        Assert.Equal(host, CommandLine.Parse(["serve", "--host", host]).Host);
    }

    [Theory]
    [InlineData("http://localhost")]
    [InlineData("localhost:3000")]
    [InlineData("a b")]
    [InlineData("::1")]
    [InlineData("[::1]")]
    public void InvalidHost(string host)
    {
        var error = Assert.Throws<CommandLineException>(() => CommandLine.Parse(["serve", "--host", host]));

        Assert.Equal($"option '--host' needs a host name, an IPv4 address or '*', not '{host}'", error.Message);
    }

    [Theory]
    [InlineData("--var", "og", "option '--var' needs <name>=<value>, not 'og'")]
    [InlineData("--var", "=1", "option '--var' needs <name>=<value>, not '=1'")]
    [InlineData("--env", "token=", "option '--env' needs <name>=<environment variable>, not 'token='")]
    public void InvalidVars(string option, string value, string message)
    {
        var error = Assert.Throws<CommandLineException>(() => CommandLine.Parse([option, value]));

        Assert.Equal(message, error.Message);
    }

    [Theory]
    [InlineData("build", false)]
    [InlineData("watch", false)]
    [InlineData("serve", true)]
    [InlineData("build --drafts", true)]
    [InlineData("serve --no-drafts", false)]
    public void Drafts(string arguments, bool expected) => Assert.Equal(expected, CommandLine.Parse(arguments.Split(' ')).Drafts);

    [Fact]
    public void DraftsAndNoDrafts()
    {
        Assert.Equal("'--drafts' and '--no-drafts' cannot be used together", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["--drafts", "--no-drafts"])).Message);
    }

    [Fact]
    public void Date()
    {
        Assert.Null(CommandLine.Parse([]).GetDate(TimeZoneInfo.Utc));
        Assert.Equal(new DateTimeOffset(2026, 1, 31, 0, 0, 0, TimeSpan.Zero), CommandLine.Parse(["--date", "2026-01-31"]).GetDate(TimeZoneInfo.Utc));
        Assert.Equal(new DateTimeOffset(2026, 1, 31, 0, 0, 0, TimeSpan.FromHours(9)), CommandLine.Parse(["--date", "2026-01-31"]).GetDate(TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo")));
        Assert.Equal(TimeSpan.Zero, CommandLine.Parse(["--date", "2026-01-31T00:00:00Z"]).GetDate(TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo"))!.Value.Offset);
        Assert.Equal("option '--date' needs a date such as 2026-01-31 or 2026-01-31T09:00:00Z, not 'soon'", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["--date", "soon"])).Message);
    }

    [Fact]
    public void TimeZone()
    {
        Assert.Null(CommandLine.Parse([]).TimeZone);
        Assert.Equal("Asia/Tokyo", CommandLine.Parse(["--timezone", "Asia/Tokyo"]).TimeZone!.Id);
        Assert.Same(TimeZoneInfo.Utc, CommandLine.Parse(["--timezone", "UTC"]).TimeZone);
        Assert.Equal(TimeZoneInfo.Local.BaseUtcOffset, CommandLine.Parse(["--timezone", "local"]).TimeZone!.BaseUtcOffset);
        Assert.Equal("option '--timezone' needs an IANA time zone such as Europe/Paris, or 'local', not 'Mars'", Assert.Throws<CommandLineException>(() => CommandLine.Parse(["--timezone", "Mars"])).Message);
    }
}
