using System.Diagnostics;
using Douze.Scripting;
using Xunit;

namespace Douze.Tests.Markdown;

/// <summary>
/// The limits of a call. Not in parallel with the other tests: the time limit is shared.
/// </summary>
[Collection(nameof(ScriptLibraryTests))]
[CollectionDefinition(nameof(ScriptLibraryTests), DisableParallelization = true)]
public class ScriptLibraryTests
{
    private readonly ScriptLibrary _library = new("katex", """
        globalThis.render = (what) => {
          if (what === 'loop') { try { for (;;) { } } catch { return 'caught'; } }
          if (what === 'memory') { const all = []; for (;;) { all.push(new Array(1000).fill(all.length)); all.length = 1; } }
          return new Date(2024, 0, 1).toISOString() + (1234.5).toLocaleString();
        };
        """);

    [Fact]
    public void AnEndlessLoopIsAnErrorAndTheLibraryStillWorks()
    {
        var timeout = ScriptLibrary.Timeout;
        ScriptLibrary.Timeout = TimeSpan.FromSeconds(1);

        try
        {
            var watch = Stopwatch.StartNew();
            Assert.Equal("rendering it takes more than 1 seconds", Assert.Throws<DouzeException>(() => _library.Render("loop")).Message);
            Assert.InRange(watch.Elapsed.TotalSeconds, 0.9, 30);

            // The engine of the failed call is not used again.
            Assert.Equal(0, _library.Pooled);
            _library.Render("");
            Assert.Equal(1, _library.Pooled);
        }
        finally
        {
            ScriptLibrary.Timeout = timeout;
        }
    }

    [Fact]
    public void ACallThatFillsTheMemoryIsAnError()
    {
        Assert.Equal("rendering it allocates more than 4 GB", Assert.Throws<DouzeException>(() => _library.Render("memory")).Message);
    }

    [Fact]
    public void NothingOfTheMachineChangesTheResult()
    {
        Assert.StartsWith("2024-01-01T00:00:00.000Z", _library.Render(""));
    }
}
